using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：从容器重建索引、目录加固
    // ---------- 重建 ----------

    /// <summary>索引丢失时的兜底：扫描各固定磁盘的保险箱目录，从容器头重建记录。</summary>
    public RebuildResult RebuildFromContainers(IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        RebuildResult? result = null;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var r = new RebuildResult();
            var cfg = LoadConfigWithLedger();
            bool cfgChanged = false;

            try
            {
                foreach (var scope in EnumerateVaultDirScopes(true))
                {
                    ct.ThrowIfCancellationRequested();

                    List<string> files;
                    try
                    {
                        files = Directory.EnumerateFiles(scope.Path, "*.fv")
                            .Where(IsContainerFile).ToList();
                    }
                    catch (Exception) { continue; }

                    foreach (var f in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        // A-04：旧共用目录里属于其他账户的容器不是“损坏”，直接跳过
                        if (!BelongsToCurrentUser(scope, f))
                        {
                            r.Foreign++;
                            continue;
                        }

                        r.Scanned++;
                        if (r.Scanned % 10 == 0) progress?.Report("已扫描 " + r.Scanned + " 个容器…");

                        ContainerReadResult read;
                        try { read = ContainerMeta.ReadBest(f, EncKey, MacKey, ct); }
                        catch (Exception)
                        {
                            r.Corrupt++;
                            Audit.Log("rebuild", "corrupt-container");
                            continue;
                        }

                        var meta = read.Meta;
                        if (!IsValidContainerMeta(meta, f))
                        {
                            // 能解开但 OwnerKey 不属于当前账户：同样按“别人的容器”处理
                            if (meta != null && !string.IsNullOrEmpty(meta.OwnerKey))
                            {
                                r.Foreign++;
                                continue;
                            }
                            r.Corrupt++;
                            Audit.Log("rebuild", "corrupt-container");
                            continue;
                        }

                        if (Items.Any(x => string.Equals(x.Id, meta!.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            r.Skipped++;
                            continue;
                        }

                        AddItem(new VaultItem
                        {
                            Id = meta!.Id,
                            Name = meta.Name,
                            OriginalPath = meta.OriginalPath,
                            IsDirectory = meta.IsDirectory,
                            Size = meta.Size,
                            HiddenAt = meta.HiddenAt,
                            ContainerPath = f,
                            Sha256 = Convert.ToBase64String(read.FullHash),
                            PayloadSha256 = read.PayloadHash.Length == 32
                                ? Convert.ToBase64String(read.PayloadHash)
                                : "",
                            ManifestHash = meta.ManifestHash,
                            PendingPath = ""
                        });
                        r.Added++;
                    }
                }

                // 索引丢失后 .fvlock 不在 .fvaulthide 里；靠配置台账把它们补回来。
                if (cfg?.ProtectedContainers != null)
                {
                    foreach (var entry in cfg.ProtectedContainers.ToList())
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!File.Exists(entry.Path))
                        {
                            r.MissingProtected++;
                            continue;
                        }

                        r.Scanned++;
                        ContainerReadResult read;
                        try { read = ContainerMeta.ReadBest(entry.Path, EncKey, MacKey, ct); }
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
                            // 台账条目过期（例如文件被换成了另一个 .fvlock）：以容器头为准修正台账。
                            EnsureLedger(cfg!);
                            cfg!.ProtectedContainers.RemoveAll(x =>
                                string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(x.Path, entry.Path, StringComparison.OrdinalIgnoreCase));
                            ConfigLedgerAdd(cfg, meta.Id, entry.Path);
                            cfgChanged = true;
                        }

                        if (Items.Any(x => string.Equals(x.Id, meta.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            r.Skipped++;
                            continue;
                        }

                        AddItem(new VaultItem
                        {
                            Id = meta.Id,
                            Name = meta.Name,
                            OriginalPath = meta.OriginalPath,
                            IsDirectory = meta.IsDirectory,
                            Size = meta.Size,
                            HiddenAt = meta.HiddenAt,
                            ContainerPath = entry.Path,
                            Sha256 = Convert.ToBase64String(read.FullHash),
                            PayloadSha256 = read.PayloadHash.Length == 32
                                ? Convert.ToBase64String(read.PayloadHash)
                                : "",
                            ManifestHash = meta.ManifestHash,
                            Protected = true,
                            PendingPath = ""
                        });
                        r.Added++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消时把已经扫描出的有效记录安全落盘，避免 UI 显示未提交的“幽灵记录”
                if (r.Added > 0)
                {
                    try { Persist(allowCreateMissing: true); }
                    catch (Exception) { r.Persisted = false; }
                }
                result = r;
                throw;
            }

            if (cfgChanged && cfg != null)
            {
                try { SaveConfigSealed(cfg); }
                catch (Exception) { Audit.Log("protected", "ledger-save-fail"); }
            }

            // 一个容器都没恢复出来，但还有离线卷/找不到的 .fvlock：不能写空索引把“缺失”状态抹掉。
            bool offlineNow = HasOfflineKnownVolumes(cfg, out var offline);
            if (IndexMissing && r.Added == 0 && (r.MissingProtected > 0 || offlineNow))
            {
                r.Persisted = false;
                result = r;
                string extra = offlineNow
                    ? "以下曾用过的磁盘当前离线：" + string.Join("、", offline)
                    : "台账中有 " + r.MissingProtected + " 个 .fvlock 当前找不到。";
                throw new InvalidOperationException(
                    "没有从容器恢复出任何记录。" + extra +
                    "\n索引保持缺失状态，请接回磁盘/找回文件后再重建，以免旧记录被空索引覆盖。");
            }

            if (r.Added > 0 || IndexMissing)
            {
                try { Persist(allowCreateMissing: true); }
                catch (Exception)
                {
                    r.Persisted = false;
                    result = r;
                    throw;
                }
            }

            result = r;
            Audit.Log("rebuild", "scanned=" + r.Scanned + "|added=" + r.Added +
                                 "|corrupt=" + r.Corrupt + "|foreign=" + r.Foreign +
                                 "|missing-protected=" + r.MissingProtected);
        });
        return result!;
    }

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
            foreach (var dir in AppPaths.VaultDirsFor(meta.OriginalPath))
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
