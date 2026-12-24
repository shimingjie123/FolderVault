using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：从容器重建索引、目录加固
#if FOLDERVAULT_TESTHOOK
    public static Action<string>? RebuildDirectoryHook = null;
    public static Action<int>? RebuildScannedHook = null;
    /// <summary>Q16：模拟目录/卷状态探测（true=存在，false=确认不存在，null=暂不可判定）。</summary>
    public static Func<string, VaultDirPresence?>? VaultDirProbeHook = null;
#endif

    /// <summary>Q16：已知保险箱目录的三态，用于区分"真的没有"与"暂时无法确认"。</summary>
    internal enum VaultDirPresence { Present, ConfirmedAbsent, Indeterminate }

    private static VaultDirPresence ProbeVaultDirectory(string path, out string reason)
    {
        reason = "";
#if FOLDERVAULT_TESTHOOK
        if (VaultDirProbeHook != null)
        {
            var simulated = VaultDirProbeHook(path);
            if (simulated.HasValue)
            {
                if (simulated.Value == VaultDirPresence.Indeterminate) reason = "模拟目录状态暂不可判定";
                return simulated.Value;
            }
        }
#endif
        try
        {
            if (VaultDirProbeRaw(path, out reason)) return VaultDirPresence.Present;
            if (reason.Length > 0) return VaultDirPresence.Indeterminate;
            return VaultDirPresence.ConfirmedAbsent;
        }
        catch (Exception ex)
        {
            reason = "检查目录失败：" + ex.Message;
            return VaultDirPresence.Indeterminate;
        }
    }

    /// <summary>返回 true=确认存在；false 时 reason 非空=不可判定，reason 空=确认不存在。</summary>
    private static bool VaultDirProbeRaw(string path, out string reason)
    {
        reason = "";
        if (Directory.Exists(path)) return true;
        string root = Path.GetPathRoot(path) ?? "";
        if (root.Length == 0) { reason = "无法识别所在卷"; return false; }
        try
        {
            if (!new DriveInfo(root).IsReady)
            {
                reason = "所在磁盘当前不可用（" + root + "）";
                return false;
            }
        }
        catch (Exception ex)
        {
            reason = "无法查询卷状态（" + root + "）：" + ex.Message;
            return false;
        }
        try
        {
            File.GetAttributes(path); // 不存在时抛 FileNotFound / DirectoryNotFound；权限等异常属于不可判定
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception ex)
        {
            reason = "无法确认目录状态：" + ex.Message;
            return false;
        }
    }

    private static bool IsTransientReadFailure(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is IOException && ex is not FileNotFoundException && ex is not DirectoryNotFoundException);

    /// <summary>已知的保险箱根位置：当前/历史自定义根、配置记录过的根与卷。</summary>
    private static List<string> CollectKnownVaultRoots(VaultConfig? cfg)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? r)
        {
            if (string.IsNullOrWhiteSpace(r)) return;
            string full;
            try { full = Path.GetFullPath(r); } catch { return; }
            if (seen.Add(full)) roots.Add(full);
        }
        Add(AppPaths.CustomRoot);
        foreach (var h in AppPaths.RootHistory) Add(h);
        Add(cfg?.VaultRoot);
        if (cfg?.VaultRoots != null) foreach (var h in cfg.VaultRoots) Add(h);
        if (cfg?.KnownVolumes != null) foreach (var v in cfg.KnownVolumes) Add(v);
#if FOLDERVAULT_TESTHOOK
        // V02：测试构建禁止枚举真实驱动器；只把显式批准且位于隔离根内的合成目录当作"卷根"。
        // 未配置隔离根时 TestIsolation 会直接抛异常停止，不会回退到生产默认位置。
        foreach (var r in TestIsolation.ApprovedVolumeRoots()) Add(r);
#else
        // 所有就绪的本地卷（与枚举范围一致）：未使用的空卷目录不存在属于“确认不存在”，不会误报
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (d.DriveType is DriveType.Network or DriveType.NoRootDirectory) continue;
                    Add(d.RootDirectory.FullName);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
#endif
        return roots;
    }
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

            // Q07：旧实例解锁时缓存的“缺失/损坏”标志可能已过期。全局锁内重新检查盘上索引：
            // 若另一实例已完成重建/修复，直接采用最新磁盘状态作为基线，绝不用旧快照整份覆盖。
            if (IndexMissing || IndexDamaged)
            {
                bool filesNow = File.Exists(AppPaths.IndexFile) || File.Exists(AppPaths.IndexBackup);
                if (filesNow)
                {
                    try
                    {
                        var diskNow = Store.LoadIndex(EncKey, MacKey);
                        ApplyItemsInPlace(diskNow);
                        IndexMissing = false;
                        IndexDamaged = false;
                        _forceIndexRewrite = false;
                        Audit.Log("rebuild", "adopt-disk-index");
                    }
                    catch (Exception) { /* 仍不可读：保持缺失/损坏状态，按完整重建处理 */ }
                }
            }
            if (!IndexMissing && !IndexDamaged) MergeDiskIndexForRewrite();

            // Q07：记录提交前基线（磁盘冷读快照）。提交时再次核对，不一致说明其他实例已修改，必须中止而非覆盖。
            string baselineSignature;
            bool baselineReadable;
            try
            {
                var diskBaseline = Store.LoadIndex(EncKey, MacKey);
                baselineSignature = IndexSignature(diskBaseline);
                baselineReadable = true;
            }
            catch (Exception)
            {
                baselineSignature = "";
                baselineReadable = false;
            }

            // Q16：已知目录/卷先三态探测：无法判定就视为不完整，绝不当作“不存在”静默跳过
            var indeterminate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in CollectKnownVaultRoots(cfg))
            {
                foreach (var scope in ScopesUnderRoot(root))
                {
                    if (indeterminate.Contains(scope.Path)) continue;
                    if (ProbeVaultDirectory(scope.Path, out string reason) == VaultDirPresence.Indeterminate)
                    {
                        indeterminate.Add(scope.Path);
                        r.UnreadableDirectories++;
                        Audit.Log("rebuild", "known-dir-indeterminate");
                        progress?.Report("无法确认保险箱目录状态：" + scope.Path + "（" + reason + "）");
                    }
                }
            }

            // 按 ID 分组的扫描结果（F03；P-D：只保存候选所需字段，不再额外持有 byId 大字典）
            var foundById = new Dictionary<string, List<RebuildCandidate>>(StringComparer.OrdinalIgnoreCase);

            void CollectFound(string path, ContainerReadResult read, bool protectedItem)
            {
                string id = read.Meta!.Id;
                if (!foundById.TryGetValue(id, out var list))
                {
                    list = new List<RebuildCandidate>();
                    foundById[id] = list;
                }
                // 同一路径去重，不同目录副本分别保留供唯一性判断
                if (!list.Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new RebuildCandidate(path, read, protectedItem));
            }

            foreach (var scope in EnumerateVaultDirScopes(true))
            {
                ct.ThrowIfCancellationRequested();
                if (indeterminate.Contains(scope.Path)) continue; // 上面已计入不完整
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
                        catch (FileNotFoundException) { r.OfflineKnownItems++; Audit.Log("rebuild", "container-vanished"); continue; }
                        catch (DirectoryNotFoundException) { r.OfflineKnownItems++; Audit.Log("rebuild", "container-vanished"); continue; }
                        catch (Exception ex) when (IsTransientReadFailure(ex))
                        {
                            // Q05：占用/权限等暂时读不到 ≠ 确认损坏；扫描不完整，仅可预览
                            r.TemporarilyUnavailable++;
                            Audit.Log("rebuild", "container-busy");
                            continue;
                        }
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
                    catch (Exception ex) when (IsTransientReadFailure(ex))
                    {
                        r.TemporarilyUnavailable++;
                        Audit.Log("rebuild", "protected-busy");
                        continue;
                    }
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

            bool offlineNow = HasOfflineKnownVolumes(cfg, out var offline);
            int knownMissing = Items.Count(it => !string.IsNullOrWhiteSpace(it.ContainerPath) &&
                                                 !File.Exists(it.ContainerPath) && !foundById.ContainsKey(it.Id));
            if (knownMissing > r.OfflineKnownItems) r.OfflineKnownItems = knownMissing;

            // I04 + Q05：任何目录/容器未能完整读取或已知文件离线缺失 → 结果不完整，绝不落盘、绝不清除缺失标记。
            bool incomplete = r.UnreadableDirectories > 0 || r.TemporarilyUnavailable > 0 || r.OfflineKnownItems > 0 ||
                              r.MissingProtected > 0 || offlineNow;
            if (incomplete)
            {
                r.Incomplete = true;
                r.Persisted = false;
                r.Outcome = RebuildOutcome.Preview;
                result = r;
                var reasons = new List<string>();
                if (r.UnreadableDirectories > 0) reasons.Add(r.UnreadableDirectories + " 个保险箱目录无法读取");
                if (r.TemporarilyUnavailable > 0) reasons.Add(r.TemporarilyUnavailable + " 个容器被占用或暂时无权限（不等于损坏）");
                if (r.OfflineKnownItems > 0) reasons.Add(r.OfflineKnownItems + " 个已登记容器当前找不到");
                if (r.MissingProtected > 0) reasons.Add(r.MissingProtected + " 个 .fvlock 找不到");
                if (offlineNow) reasons.Add("曾用磁盘当前离线：" + string.Join("、", offline));
                string detail = string.Join("；", reasons);
                if (IndexMissing || IndexDamaged)
                {
                    throw new InvalidOperationException(
                        "本次扫描不完整（" + detail + "），没有足够依据完成全量重建。\n" +
                        "已保留原索引状态（未清空缺失标记、未写入部分结果）。请解除占用、接回磁盘或恢复访问后重试；" +
                        "如确有文件永久丢失，请先确认其内容后再决定如何处理对应登记。");
                }
                Audit.Log("rebuild", "incomplete-preview");
                return; // 只产生预览计数，不改索引、不清缺失标志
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
                candidates.Sort((a, b) =>
                {
                    int pa = RebuildPathPriority(a.Path), pb = RebuildPathPriority(b.Path);
                    return pa != pb ? pa.CompareTo(pb) : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
                });
                bool identical = AllCandidatesIdentical(candidates);
                var chosen = candidates[0];

                if (!workById.TryGetValue(kv.Key, out var existing))
                {
                    if (candidates.Count > 1 && !identical)
                    {
                        // Q06：索引缺失时同 ID 多位置副本内容不一致 → 不擅自选址，全部保留并报告待人工选择
                        r.AmbiguousPaths++;
                        r.AmbiguousIds.Add(kv.Key);
                        r.Skipped += candidates.Count;
                        continue;
                    }
                    var meta = chosen.Read.Meta!;
                    var item = new VaultItem
                    {
                        Id = meta.Id,
                        Name = meta.Name,
                        OriginalPath = meta.OriginalPath,
                        IsDirectory = meta.IsDirectory,
                        Size = meta.Size,
                        HiddenAt = meta.HiddenAt,
                        ContainerPath = chosen.Path,
                        Sha256 = Convert.ToBase64String(chosen.Read.FullHash),
                        PayloadSha256 = chosen.Read.PayloadHash.Length == 32 ? Convert.ToBase64String(chosen.Read.PayloadHash) : "",
                        ManifestHash = meta.ManifestHash,
                        Protected = chosen.Protected || chosen.Path.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase),
                        PendingPath = ""
                    };
                    working.Add(item);
                    workById[item.Id] = item;
                    r.Added++;
                    if (candidates.Count > 1)
                    {
                        r.Skipped += candidates.Count - 1;
                        r.ConfirmedDuplicates += candidates.Count - 1; // 内容完全一致，按确定优先级选址并报告
                    }
                }
                else if (!File.Exists(existing.ContainerPath) && !string.IsNullOrEmpty(existing.ContainerPath))
                {
                    // I06：已存在 ID 的旧路径失效，只在唯一新位置已核实时修正路径；多候选一律交人工（保持既有保守规则）
                    if (candidates.Count == 1)
                    {
                        existing.ContainerPath = chosen.Path;
                        r.PathCorrected++;
                    }
                    else
                    {
                        r.AmbiguousPaths++;
                        r.AmbiguousIds.Add(kv.Key);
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

            // Q06：存在待人工选择的冲突时不得宣告完整重建/落盘覆盖
            if (r.AmbiguousPaths > 0 && (IndexMissing || IndexDamaged))
            {
                r.Persisted = false;
                r.Outcome = RebuildOutcome.Conflict;
                result = r;
                throw new InvalidOperationException(
                    "有 " + r.AmbiguousPaths + " 条记录存在内容不一致的多个同 ID 副本，保留全部文件待人工选择。" +
                    "\n索引保持缺失状态，请核对文件后移除重复副本或逐条确认归属再重试。");
            }

            // Q07：提交前核对磁盘索引基线，若其他实例已更新（例如保存了备注或完成修复）则中止，绝不整份覆盖
            if (baselineReadable)
            {
                List<VaultItem> freshDisk;
                try { freshDisk = Store.LoadIndex(EncKey, MacKey); }
                catch (Exception ex)
                {
                    r.Persisted = false;
                    r.Outcome = RebuildOutcome.Conflict;
                    result = r;
                    throw new InvalidOperationException("提交前无法重新读取磁盘索引，已中止重建并保留原样，请刷新后重试：" + ex.Message, ex);
                }
                if (!string.Equals(IndexSignature(freshDisk), baselineSignature, StringComparison.Ordinal))
                {
                    r.Persisted = false;
                    r.Outcome = RebuildOutcome.Conflict;
                    result = r;
                    throw new InvalidOperationException(
                        "重建期间索引已被其他 FolderVault 窗口更新（例如保存了备注或完成修复）。已中止本次提交以免覆盖新数据，请刷新列表后重新执行重建。");
                }
            }

            if (r.Added > 0 || r.PathCorrected > 0 || IndexMissing || IndexDamaged || _forceIndexRewrite)
            {
                try
                {
                    Store.WithIndexLock(() => Store.SaveIndexSnapshot(working, EncKey, MacKey));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // U1：扫描、合并都已完成但写盘失败：明确返回“写入失败”，不抛成通用错误，也不改内存/磁盘状态
                    r.Persisted = false;
                    r.Outcome = RebuildOutcome.WriteFailed;
                    result = r;
                    Audit.Log("rebuild", "write-failed|" + ex.GetType().Name);
                    return;
                }
                Items.Clear();
                Items.AddRange(working);
                _dirty.Clear();
                _removed.Clear();
                _forceIndexRewrite = false;
                IndexMissing = false;
                IndexDamaged = false;
                IndexUnreadable = false;
                _mutationSeq++; // S3：重建落盘也是一次本地写入，旧刷新快照随即失效
                try
                {
                    _appliedIndexGeneration = Math.Max(_appliedIndexGeneration,
                        Store.ReadEffectiveIndexGeneration(EncKey, MacKey));
                }
                catch (Exception) { }
            }

            // U1：落盘成功即为 Committed；“部分完成”（有容器被跳过/损坏/冲突/他人容器未纳入）由统一格式化
            // 依据计数判定并明确告知，绝不笼统说成“重建完成/已修复”。
            r.Outcome = RebuildOutcome.Committed;
            result = r;
            Audit.Log("rebuild", "scanned=" + r.Scanned + "|added=" + r.Added +
                                 "|corrected=" + r.PathCorrected + "|corrupt=" + r.Corrupt + "|foreign=" + r.Foreign +
                                 "|missing-protected=" + r.MissingProtected + "|ambiguous=" + r.AmbiguousPaths +
                                 "|duplicates=" + r.ConfirmedDuplicates);
        });
        return result!;
    }

    /// <summary>U1：供健康修复与主界面共用的状态判定与格式化，四类入口口径一致。</summary>
    internal static bool IsRebuildFixSucceeded(RebuildResult r) =>
        r.Persisted && !r.Incomplete && r.Outcome == RebuildOutcome.Committed;

    internal static bool IsRebuildPartial(RebuildResult r) =>
        r.Persisted && r.Outcome == RebuildOutcome.Committed &&
        (r.Corrupt > 0 || r.AmbiguousPaths > 0 || r.ConfirmedDuplicates > 0 ||
         r.TemporarilyUnavailable > 0 || r.OfflineKnownItems > 0 || r.UnreadableDirectories > 0 ||
         r.MissingProtected > 0);

    /// <summary>U1：一句话状态标题（预览 / 冲突 / 写入失败 / 部分完成 / 确已提交）。</summary>
    internal static string RebuildOutcomeTitle(RebuildResult r)
    {
        if (r.Incomplete || r.Outcome == RebuildOutcome.Preview) return "仅预览（扫描不完整，未写入索引）";
        switch (r.Outcome)
        {
            case RebuildOutcome.Conflict: return "存在冲突（未写入索引，原状态保留）";
            case RebuildOutcome.WriteFailed: return "写入失败（索引未更新）";
        }
        if (!r.Persisted) return "未写入索引";
        if (IsRebuildPartial(r)) return "部分完成（已写入已确认的部分，其余需处理）";
        if (r.Added == 0 && r.PathCorrected == 0) return "已核对（索引已是最新，无需改动）";
        return "已提交（索引已更新）";
    }

    /// <summary>U1：完整结果文本。健康修复返回值/异常信息与主界面提示都来自这里。</summary>
    internal static string FormatRebuildResult(RebuildResult r)
    {
        var sb = new StringBuilder();
        sb.Append("重建结果：").Append(RebuildOutcomeTitle(r)).Append("。\n");
        sb.Append("扫描 ").Append(r.Scanned).Append(" 个容器：补回 ").Append(r.Added).Append(" 条，修正路径 ")
          .Append(r.PathCorrected).Append(" 条，跳过 ").Append(r.Skipped).Append(" 个。");
        if (r.ConfirmedDuplicates > 0)
            sb.Append("\n内容完全一致并按确定优先级选址的重复副本：").Append(r.ConfirmedDuplicates).Append(" 个（保留全部文件，仅选址一条）。");
        if (r.AmbiguousPaths > 0)
            sb.Append("\n需要人工选择的冲突：").Append(r.AmbiguousPaths).Append(" 组（同 ID 副本内容不一致或旧记录对应多处，全部文件已保留）。");
        if (r.TemporarilyUnavailable > 0) sb.Append("\n暂时被占用/无权限读取（不等于损坏）：").Append(r.TemporarilyUnavailable).Append(" 个。");
        if (r.OfflineKnownItems > 0) sb.Append("\n当前找不到的已登记容器：").Append(r.OfflineKnownItems).Append(" 个。");
        if (r.UnreadableDirectories > 0) sb.Append("\n无法读取的目录：").Append(r.UnreadableDirectories).Append(" 个。");
        if (r.Corrupt > 0) sb.Append("\n损坏或元数据非法、已跳过：").Append(r.Corrupt).Append(" 个。");
        if (r.MissingProtected > 0) sb.Append("\n台账中有 ").Append(r.MissingProtected).Append(" 个 .fvlock 当前找不到，未加入列表。");
        if (r.Foreign > 0) sb.Append("\n属于本机其他 Windows 账户的容器：").Append(r.Foreign).Append(" 个（已跳过，不会被计入损坏）。");

        if (r.Incomplete || r.Outcome == RebuildOutcome.Preview)
            sb.Append("\n\n本次只是预览：没有写入索引，也没有清除“索引缺失/损坏”标记。请解除占用、接回磁盘或恢复访问后重新执行。");
        else if (r.Outcome == RebuildOutcome.Conflict)
            sb.Append("\n\n本次没有写入索引。请先处理上述冲突（移除内容不一致的重复副本或逐条确认归属），刷新后重新执行。");
        else if (r.Outcome == RebuildOutcome.WriteFailed)
            sb.Append("\n\n扫描与合并已完成，但索引写盘失败，磁盘索引保持原样。请检查磁盘空间与权限后重试。");
        else if (IsRebuildPartial(r))
            sb.Append("\n\n已写入可确认的部分；上面列出的跳过/冲突/损坏项尚未纳入索引，请处理后重新核对。");
        return sb.ToString();
    }

    private sealed class RebuildCandidate
    {
        public string Path { get; }
        public ContainerReadResult Read { get; }
        public bool Protected { get; }
        public RebuildCandidate(string path, ContainerReadResult read, bool protectedItem)
        {
            Path = path;
            Read = read;
            Protected = protectedItem;
        }
    }

    /// <summary>Q06：同 ID 多处副本的确定选址优先级（与枚举顺序无关）：优先当前账户专用目录，其次按路径排序。</summary>
    private static int RebuildPathPriority(string path)
    {
        try
        {
            string parent = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            return string.Equals(parent, AppPaths.UserVaultDirName, StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        }
        catch (Exception) { return 2; }
    }

    private static bool AllCandidatesIdentical(List<RebuildCandidate> candidates)
    {
        var first = candidates[0];
        for (int i = 1; i < candidates.Count; i++)
        {
            var c = candidates[i];
            if (!c.Read.FullHash.AsSpan().SequenceEqual(first.Read.FullHash)) return false;
            if (!c.Read.PayloadHash.AsSpan().SequenceEqual(first.Read.PayloadHash)) return false;
        }
        return true;
    }

    private static string IndexSignature(IEnumerable<VaultItem> items)
    {
        var sb = new StringBuilder();
        foreach (var it in items.OrderBy(x => x.Id, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(it.Id).Append('|').Append(it.ContainerPath).Append('|').Append(it.Note).Append('|')
              .Append(it.OriginalPath).Append('|').Append(it.Name).Append('|').Append(it.Size).Append('|')
              .Append(it.PendingPath).Append('|').Append(it.HiddenAt.Ticks).Append('\n');
        }
        return sb.ToString();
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
        // V02：测试构建只扫描已批准的合成保险箱目录（FOLDERVAULT_VAULTROOT），绝不枚举真实驱动器；
        // 未配置隔离根时 TestIsolation 直接抛异常停止。
        foreach (var (scopePath, legacy) in TestIsolation.VaultDirScopes())
        {
            bool exists;
            try { exists = Directory.Exists(scopePath); }
            catch (Exception) { exists = false; }
            if (exists && seen.Add(scopePath)) yield return new VaultDirScope(scopePath, legacy);
        }
        yield break;
#else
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
#endif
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
