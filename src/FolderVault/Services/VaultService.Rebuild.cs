using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：从容器重建索引、目录加固
#if FOLDERVAULT_TESTHOOK
    public static Action<string>? RebuildDirectoryHook = null;
    public static Action<int>? RebuildScannedHook = null;
#endif
    // ---------- 重建 ----------

    /// <summary>索引丢失时的兜底：扫描各固定磁盘的保险箱目录，从容器头重建记录。</summary>
    public RebuildResult RebuildFromContainers(IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        RebuildResult? result = null;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            if (IndexUnreadable)
                throw new InvalidOperationException("索引当前因权限或占用不可读，请先关闭占用程序并刷新重试，暂不执行覆盖重建。");

            var r = new RebuildResult();
            var cfg = LoadConfigWithLedger();
            bool cfgChanged = false;

            if (!IndexMissing && !IndexDamaged) MergeDiskIndexForRewrite();
            // O(1) 查重字典（F03）与按 ID 分组的扫描结果
            var byId = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in Items) byId[it.Id] = it;
            var foundById = new Dictionary<string, List<(string Path, ContainerReadResult Read, bool Protected)>>(StringComparer.OrdinalIgnoreCase);

            void CollectFound(string path, ContainerReadResult read, bool protectedItem)
            {
                string id = read.Meta!.Id;
                if (!foundById.TryGetValue(id, out var list))
                {
                    list = new List<(string, ContainerReadResult, bool)>();
                    foundById[id] = list;
                }
                // 同一路径去重，不同目录副本分别保留供唯一性判断
                if (!list.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
                    list.Add((path, read, protectedItem));
            }

            foreach (var scope in EnumerateVaultDirScopes(true))
            {
                ct.ThrowIfCancellationRequested();
                if (!Directory.Exists(scope.Path)) continue;

                IEnumerator<string>? enumerator = null;
                try
                {
#if FOLDERVAULT_TESTHOOK
                    RebuildDirectoryHook?.Invoke(scope.Path);
#endif
                    enumerator = Directory.EnumerateFiles(scope.Path, "*.fv").GetEnumerator();
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    r.UnreadableDirectories++;
                    Audit.Log("rebuild", "dir-unreadable");
                    continue;
                }

                using (enumerator)
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested(); // 逐项检查取消，末项也不会漏检
                        bool hasNext;
                        try { hasNext = enumerator.MoveNext(); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            r.UnreadableDirectories++;
                            Audit.Log("rebuild", "dir-enum-fail");
                            break;
                        }
                        if (!hasNext) break;

                        string f = enumerator.Current;
                        if (!string.Equals(Path.GetExtension(f), ".fv", StringComparison.OrdinalIgnoreCase) ||
                            !IsContainerFile(f)) continue;

                        if (!BelongsToCurrentUser(scope, f))
                        {
                            r.Foreign++;
                            continue;
                        }

                        r.Scanned++;
#if FOLDERVAULT_TESTHOOK
                        RebuildScannedHook?.Invoke(r.Scanned);
#endif
                        if (r.Scanned % 10 == 0) progress?.Report("已扫描 " + r.Scanned + " 个容器…");

                        ContainerReadResult read;
                        try { read = ContainerMeta.ReadBest(f, EncKey, MacKey, ct); }
                        catch (OperationCanceledException) { throw; } // I05：取消绝不能计为损坏
                        catch (Exception)
                        {
                            r.Corrupt++;
                            Audit.Log("rebuild", "corrupt-container");
                            continue;
                        }

                        var meta = read.Meta;
                        if (!IsValidContainerMeta(meta, f))
                        {
                            if (meta != null && !string.IsNullOrEmpty(meta.OwnerKey)) r.Foreign++;
                            else
                            {
                                r.Corrupt++;
                                Audit.Log("rebuild", "corrupt-container");
                            }
                            continue;
                        }
                        CollectFound(f, read, false);
                    }
                }
            }

            // 索引丢失后 .fvlock 不在保险箱目录里；靠配置台账把它们补回来。
            if (cfg?.ProtectedContainers != null)
            {
                foreach (var entry in cfg.ProtectedContainers.ToList())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(entry.Path)) { r.MissingProtected++; continue; }

                    r.Scanned++;
                    if (r.Scanned % 10 == 0) progress?.Report("已扫描 " + r.Scanned + " 个容器…");
                    ContainerReadResult read;
                    try { read = ContainerMeta.ReadBest(entry.Path, EncKey, MacKey, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception)
                    {
                        r.Corrupt++;
                        Audit.Log("rebuild", "corrupt-protected");
                        continue;
                    }

                    var meta = read.Meta;
                    if (meta == null || !Guid.TryParseExact(meta.Id, "N", out _) ||
                        string.IsNullOrWhiteSpace(meta.Name) ||
                        string.IsNullOrWhiteSpace(meta.OriginalPath) ||
                        !Path.IsPathFullyQualified(meta.OriginalPath) || meta.Size < 0)
                    {
                        r.Corrupt++;
                        Audit.Log("rebuild", "corrupt-protected");
                        continue;
                    }

                    if (!string.Equals(meta.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        EnsureLedger(cfg!);
                        cfg!.ProtectedContainers.RemoveAll(x =>
                            string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(x.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
                        ConfigLedgerAdd(cfg, meta.Id, entry.Path);
                        cfgChanged = true;
                    }
                    CollectFound(entry.Path, read, true);
                }
            }

            // I04：只要有目录未能完整枚举，本次扫描结果就不是全量——绝不落盘，也保留 IndexMissing。
            if (r.UnreadableDirectories > 0)
            {
                r.Persisted = false;
                result = r;
                throw new InvalidOperationException(
                    "有 " + r.UnreadableDirectories + " 个保险箱目录因权限、占用或磁盘 I/O 错误无法读取，扫描结果不完整。" +
                    "已保留原索引状态（未清空缺失标记、未写入部分结果）。请检查目录权限或接回磁盘后重试。");
            }

            // 在副本列表上合并结果：全部确认无误后一次原子提交，取消/失败不会在会话里留幽灵记录。
            var working = new List<VaultItem>();
            var workById = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in Items)
            {
                var clone = CloneItem(it);
                working.Add(clone);
                workById[clone.Id] = clone;
            }

            foreach (var kv in foundById)
            {
                ct.ThrowIfCancellationRequested();
                var candidates = kv.Value;
                if (!workById.TryGetValue(kv.Key, out var existing))
                {
                    var first = candidates[0];
                    var item = new VaultItem
                    {
                        Id = first.Read.Meta!.Id,
                        Name = first.Read.Meta.Name,
                        OriginalPath = first.Read.Meta.OriginalPath,
                        IsDirectory = first.Read.Meta.IsDirectory,
                        Size = first.Read.Meta.Size,
                        HiddenAt = first.Read.Meta.HiddenAt,
                        ContainerPath = first.Path,
                        Sha256 = Convert.ToBase64String(first.Read.FullHash),
                        PayloadSha256 = first.Read.PayloadHash.Length == 32 ? Convert.ToBase64String(first.Read.PayloadHash) : "",
                        ManifestHash = first.Read.Meta.ManifestHash,
                        Protected = first.Protected || first.Path.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase),
                        PendingPath = ""
                    };
                    working.Add(item);
                    workById[item.Id] = item;
                    r.Added++;
                    if (candidates.Count > 1) r.Skipped += candidates.Count - 1;
                }
                else if (!File.Exists(existing.ContainerPath) && !string.IsNullOrEmpty(existing.ContainerPath))
                {
                    // I06：已存在 ID 的旧路径失效，只在唯一新位置已核实时修正路径；备注原样保留。
                    if (candidates.Count == 1)
                    {
                        existing.ContainerPath = candidates[0].Path;
                        r.PathCorrected++;
                    }
                    else
                    {
                        r.AmbiguousPaths++;
                        r.Skipped += candidates.Count;
                    }
                }
                else
                {
                    r.Skipped += candidates.Count;
                }
            }

            if (cfgChanged && cfg != null)
            {
                try { SaveConfigSealed(cfg); }
                catch (Exception) { Audit.Log("protected", "ledger-save-fail"); }
            }

            bool offlineNow = HasOfflineKnownVolumes(cfg, out var offline);
            if (IndexMissing && r.Added == 0 && r.PathCorrected == 0 && (r.MissingProtected > 0 || offlineNow || r.AmbiguousPaths > 0))
            {
                r.Persisted = false;
                result = r;
                string extra = offlineNow
                    ? "以下曾用过的磁盘当前离线：" + string.Join("、", offline)
                    : r.AmbiguousPaths > 0 ? "存在同 ID 多个候选位置的记录需人工选择。"
                    : "台账中有 " + r.MissingProtected + " 个 .fvlock 当前找不到。";
                throw new InvalidOperationException(
                    "没有足够依据完成全量重建。" + extra +
                    "\n索引保持缺失状态，请接回磁盘/找回文件或确认多副本后重试，以免旧记录被不完整索引覆盖。");
            }

            if (r.Added > 0 || r.PathCorrected > 0 || IndexMissing || IndexDamaged || _forceIndexRewrite)
            {
                Store.WithIndexLock(() => Store.SaveIndexSnapshot(working, EncKey, MacKey));
                Items.Clear();
                Items.AddRange(working);
                _dirty.Clear();
                _removed.Clear();
                _forceIndexRewrite = false;
                IndexMissing = false;
                IndexDamaged = false;
                IndexUnreadable = false;
            }

            result = r;
            Audit.Log("rebuild", "scanned=" + r.Scanned + "|added=" + r.Added +
                                 "|corrected=" + r.PathCorrected + "|corrupt=" + r.Corrupt + "|foreign=" + r.Foreign +
                                 "|missing-protected=" + r.MissingProtected);
        });
        return result!;
    }

    private static VaultItem CloneItem(VaultItem x) => new()
    {
        Id = x.Id, Name = x.Name, OriginalPath = x.OriginalPath, IsDirectory = x.IsDirectory,
        Size = x.Size, HiddenAt = x.HiddenAt, ContainerPath = x.ContainerPath, Sha256 = x.Sha256,
        PayloadSha256 = x.PayloadSha256, ManifestHash = x.ManifestHash, Protected = x.Protected,
        PendingPath = x.PendingPath, Note = x.Note
    };

    public int RebuildFromContainers(out int scanned)
    {
        var r = RebuildFromContainers();
        scanned = r.Scanned;
        return r.Added;
    }

    private static bool IsValidContainerMeta(ContainerMeta? meta, string containerPath)
    {
        if (meta == null) return false;
        if (!Guid.TryParseExact(meta.Id, "N", out _)) return false;
        if (string.IsNullOrWhiteSpace(meta.Name)) return false;
        if (string.IsNullOrWhiteSpace(meta.OriginalPath) || !Path.IsPathFullyQualified(meta.OriginalPath)) return false;
        if (meta.Size < 0) return false;
        if (!string.Equals(Path.GetFileName(containerPath), meta.Id + ".fv", StringComparison.OrdinalIgnoreCase))
            return false;

        // A-04：新容器在“当前账户专用目录”，2.5.0 的旧容器在共用目录；两者都接受
        bool inOwnDir = false;
        try
        {
            string containerDir = Path.GetFullPath(Path.GetDirectoryName(containerPath)!);
            foreach (var dir in AppPaths.VaultDirsFor(meta.OriginalPath)
                         .Concat(AppPaths.RootHistory.Select(r => Path.Combine(r, AppPaths.UserVaultDirName)))
                         .Concat(AppPaths.RootHistory.Select(r => Path.Combine(r, AppPaths.VaultDirName))))
            {
                if (string.Equals(containerDir, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
                {
                    inOwnDir = true;
                    break;
                }
            }
        }
        catch (Exception) { return false; }

        return inOwnDir && IsOwnedContainer(containerPath, meta);
    }

    /// <summary>
    /// A-04：容器是否属于当前 Windows 账户。新容器自带 OwnerKey；2.5.0 的旧容器没有，
    /// 退回按文件所有者的 SID 判断（见 <see cref="SecurityUtil.FileOwnedByCurrentUser"/>）。
    /// </summary>
    private static bool IsOwnedContainer(string containerPath, ContainerMeta? meta)
    {
        if (!string.IsNullOrEmpty(meta?.OwnerKey))
            return string.Equals(meta.OwnerKey, SecurityUtil.CurrentUserKey, StringComparison.OrdinalIgnoreCase);
        return SecurityUtil.FileOwnedByCurrentUser(containerPath);
    }

    /// <summary>只看目录里的容器文件本身（Windows 的 *.fv 通配会误匹配 .fvlock，这里按扩展名精确过滤）。</summary>
    private static bool IsContainerFile(string path) =>
        string.Equals(Path.GetExtension(path), ".fv", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Q-01：把本机所有保险箱目录与已有容器收紧为"仅当前用户 + SYSTEM"。
    /// 不需要解锁、不抛异常：失败只进 Failed 列表（例如目录属于其他账户，或被安全软件拦截）。
    /// A-04：旧共用目录里若混有其他账户的容器，只收紧自己的容器，不接管整个目录。
    /// </summary>
    public static HardenReport HardenVaultDirectories()
    {
        var report = new HardenReport();
        try
        {
            foreach (var scope in EnumerateVaultDirScopes(true))
            {
                try
                {
                    string dir = scope.Path;
                    List<string> all;
                    try
                    {
                        // Windows 的 *.fv 通配会通过 8.3 短名误匹配 .fvlock，这里再按扩展名精确过滤一次
                        all = Directory.EnumerateFiles(dir, "*.fv").Where(IsContainerFile).ToList();
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    var own = new List<string>();
                    foreach (var f in all)
                        if (BelongsToCurrentUser(scope, f)) own.Add(f);
                    bool foreignPresent = own.Count < all.Count;

                    // 空目录不需要加固：旧共用目录为空时不碰（避免每次启动都报告“已加固”），
                    // 自己的目录仍然收紧一次，之后即为私有。
                    if (all.Count == 0 && scope.Legacy) continue;

                    bool dirWasPrivate = SecurityUtil.IsPrivateVaultAcl(dir, true);
                    bool dirHardenedNow = false;

                    // 旧共用目录里有别人的容器：不能把这个目录收成我的，只能逐个收紧自己的文件
                    if (!(scope.Legacy && foreignPresent) && !dirWasPrivate)
                    {
                        if (!SecurityUtil.SecureVaultDirectory(dir))
                        {
                            report.Failed.Add("未能收紧保险箱目录权限：" + dir +
                                              "（可能属于其他账户，或被安全软件拦截）。");
                            continue;
                        }
                        dirHardenedNow = true;
                    }

                    int fixedFiles = 0;
                    int failedFiles = 0;
                    foreach (var f in own)
                    {
                        if (SecurityUtil.IsPrivateVaultAcl(f, false)) continue;
                        if (SecurityUtil.SecureVaultFile(f)) fixedFiles++;
                        else failedFiles++;
                    }

                    if (dirHardenedNow)
                    {
                        report.Hardened.Add("已把保险箱目录收紧为仅当前账户可访问：" + dir +
                                            (fixedFiles > 0 ? $"（含 {fixedFiles} 个已有容器）" : "") + "。");
                    }
                    else if (fixedFiles > 0)
                    {
                        report.Hardened.Add($"已收紧 {fixedFiles} 个容器的访问权限：" + dir + "。");
                    }

                    if (failedFiles > 0)
                        report.Failed.Add($"有 {failedFiles} 个容器未能收紧权限：" + dir + "。");

                    if (scope.Legacy && foreignPresent)
                        Audit.Log("harden", "legacy-shared|foreign=" + (all.Count - own.Count) + "|" + dir);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
        return report;
    }

    /// <summary>读文件长度；读不到时返回 0（调用方据此跳过空间预检，避免误拒）。</summary>
    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// A-04：一个保险箱目录及其来源。Legacy = 2.5.0 及更早的共用目录，
    /// 里面可能混有其他 Windows 账户的容器，扫描时必须按所有者过滤。
    /// </summary>
    private readonly record struct VaultDirScope(string Path, bool Legacy);

    /// <summary>
    /// A-11：扫描作用域＝自定义根（当前 + 历史）+ 各固定卷的默认布局。
    /// 重建、目录加固、part 清理、初始化防覆盖、改密收集容器全部走这一个入口。
    /// </summary>
    private static IEnumerable<VaultDirScope> EnumerateVaultDirScopes(bool includeRemovable)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1) 自定义根：当前根优先，其次历史上用过的根（迁移后旧位置可能还有孤儿容器）
        var roots = new List<string>();
        if (AppPaths.CustomRoot.Length > 0) roots.Add(AppPaths.CustomRoot);
        roots.AddRange(AppPaths.RootHistory);
        foreach (var root in roots)
        {
            foreach (var scope in ScopesUnderRoot(root))
            {
                bool exists;
                try { exists = Directory.Exists(scope.Path); }
                catch (Exception) { exists = false; }
                if (exists && seen.Add(scope.Path)) yield return scope;
            }
        }

#if FOLDERVAULT_TESTHOOK
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            string baseDir = Path.Combine(testRoot!, "vault");
            string userDir = Path.Combine(baseDir, AppPaths.UserVaultDirName);
            if (Directory.Exists(userDir) && seen.Add(userDir)) yield return new VaultDirScope(userDir, false);
            if (Directory.Exists(baseDir) && seen.Add(baseDir)) yield return new VaultDirScope(baseDir, true);
            yield break;
        }
#endif

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception) { yield break; }

        foreach (var drive in drives)
        {
            DriveType type;
            bool ready;
            string root;
            try
            {
                type = drive.DriveType;
                ready = drive.IsReady;
                root = drive.RootDirectory.FullName;
            }
            catch (Exception) { continue; }

            if (!ready) continue;
            if (includeRemovable)
            {
                if (type is DriveType.Network or DriveType.NoRootDirectory) continue;
            }
            else if (type != DriveType.Fixed) continue;

            foreach (var scope in new[]
                     {
                         new VaultDirScope(Path.Combine(root, AppPaths.UserVaultDirName), false),
                         new VaultDirScope(Path.Combine(root, AppPaths.VaultDirName), true)
                     })
            {
                bool exists;
                try { exists = Directory.Exists(scope.Path); }
                catch (Exception) { exists = false; }
                if (exists && seen.Add(scope.Path)) yield return scope;
            }
        }
    }

    /// <summary>某个根目录下属于本工具的两种目录：按账户隔离的新布局与 2.5.0 的旧共用布局。</summary>
    private static IEnumerable<VaultDirScope> ScopesUnderRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) yield break;
        yield return new VaultDirScope(Path.Combine(root, AppPaths.UserVaultDirName), false);
        yield return new VaultDirScope(Path.Combine(root, AppPaths.VaultDirName), true);
    }

    /// <summary>初始化防误覆盖需要看所有已就绪磁盘（含可移动盘上的旧容器）。</summary>
    private static IEnumerable<string> EnumerateAllVaultDirsForInit() =>
        EnumerateVaultDirScopes(true).Select(s => s.Path);

    /// <summary>
    /// A-04：旧共用目录里的文件是否属于当前账户。新布局目录本身只有当前账户能进，不需要逐个判断。
    /// </summary>
    private static bool BelongsToCurrentUser(VaultDirScope scope, string path, ContainerMeta? meta = null)
    {
        if (!scope.Legacy) return true;
        if (meta != null) return IsOwnedContainer(path, meta);
        return SecurityUtil.FileOwnedByCurrentUser(path);
    }

    /// <summary>
    /// Q-08：只清理"属主进程已经退出"的 part 文件；旧格式没有属主信息，
    /// 必须超过 1 小时才动，避免把另一台机器/另一个账户正在写的容器删掉。
    /// </summary>
    private static void CleanupContainerParts()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var scope in EnumerateVaultDirScopes(true))
            {
                IEnumerable<string> parts;
                try { parts = Directory.EnumerateFiles(scope.Path, "*.fv.part.*").ToList(); }
                catch (Exception) { continue; }

                foreach (var f in parts)
                {
                    try
                    {
                        // A-04：旧共用目录里别家的 part 文件不要碰
                        if (!BelongsToCurrentUser(scope, f)) continue;

                        string name = Path.GetFileName(f);
                        if (Store.TryParsePartOwner(name, out int pid, out long ticks))
                        {
                            // 属主仍在运行：可能是本机另一个实例正在写入，跳过
                            if (pid == Environment.ProcessId || Store.IsProcessAlive(pid, ticks)) continue;
                            File.Delete(f);
                            Audit.Log("container", "part-cleaned|" + Path.GetFileName(scope.Path) + "|owner-dead");
                            continue;
                        }

                        // 旧格式：没有属主信息，只能按时间兜底
                        if (File.GetLastWriteTimeUtc(f) < cutoff)
                        {
                            File.Delete(f);
                            Audit.Log("container", "part-cleaned|" + Path.GetFileName(scope.Path) + "|legacy-timeout");
                        }
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    private static void DeleteContainerParts(string container)
    {
        try
        {
            string dir = Path.GetDirectoryName(container) ?? "";
            if (dir.Length == 0) return;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(container) + ".part.*"))
                TryDeleteFile(f);
        }
        catch (Exception) { }
    }

    private static bool HasJournalFiles()
    {
        try
        {
            if (File.Exists(Path.Combine(AppPaths.Root, "journal.json"))) return true;
            return Directory.Exists(AppPaths.JournalDir) &&
                   Directory.EnumerateFiles(AppPaths.JournalDir, "*.bin").Any();
        }
        catch (Exception)
        {
            return true;
        }
    }

}
