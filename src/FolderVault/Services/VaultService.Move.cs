using System.Buffers;
using System.Security.Cryptography;

namespace FolderVault;

internal sealed class VaultRootStatus
{
    public string Root { get; init; } = "";
    public bool IsDefault => Root.Length == 0;
    public int Containers { get; set; }
    public int Orphans { get; set; }
    public long Bytes { get; set; }
    public List<string> Directories { get; } = new();

    public string Describe()
    {
        if (IsDefault && Directories.Count == 0) return "尚未存放任何容器（默认：各磁盘根目录）";
        string where = IsDefault ? "默认位置（每个磁盘各一个）" : Root;
        return where + " · " + Containers + " 个容器 · " + ProgressInfo.FormatBytes(Bytes) +
               (Orphans > 0 ? " · 另有 " + Orphans + " 个未入索引的容器" : "");
    }
}

internal sealed class MovePreview
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public string OldRoot { get; init; } = "";
    public string NewRoot { get; init; } = "";
    public bool ToDefault { get; init; }
    public int Containers { get; init; }
    public int Orphans { get; set; }
    public int SkippedOrphans { get; init; }
    /// <summary>兼容旧字段：跨卷需要实际复制的字节数（= CopyBytes）。</summary>
    public long Bytes { get; init; }
    /// <summary>M2：本次要搬的全部容器数据量（同卷改名 + 跨卷复制，均计入）。</summary>
    public long TotalBytes { get; init; }
    /// <summary>M2：其中需要读取并复制一遍的跨卷字节数（同卷改名不计）。</summary>
    public long CopyBytes { get; init; }
    /// <summary>M2：分卷余量说明（目标卷、需用空间含临时余量、当前剩余）。</summary>
    public IReadOnlyList<string> VolumeHeadroom { get; init; } = Array.Empty<string>();
    public long FreeBytes { get; init; }
    public bool SameVolume { get; init; }
    public bool SameAsCurrent { get; init; }
    public string NewRootSerial { get; init; } = "";
    public List<string> Blockers { get; init; } = new();
    public bool CanProceed => Ok && Blockers.Count == 0;
    public bool NothingToDo => CanProceed && Containers == 0 && Orphans == 0 && SameAsCurrent;
    /// <summary>M2：空箱（没有任何容器/孤儿）——只更新位置设置，不复制也不改名文件。</summary>
    public bool EmptyVault => Ok && Containers == 0 && Orphans == 0;

    public string Describe()
    {
        if (!Ok) return Error;
        if (NothingToDo)
            return ToDefault
                ? "当前就在默认位置（每个磁盘各一个），没有需要搬迁的容器。"
                : "当前就放在这个位置，没有需要搬迁的容器。";
        string where = ToDefault ? "默认位置（每个磁盘各一个）" : NewRoot;
        if (EmptyVault)
            return "把数据位置改为 " + where + "：当前没有需要搬迁的容器，只更新位置设置，不复制或移动任何文件。";

        // M2：总量与复制量分开说明；同卷改名不读取源文件内容，跨卷/混合才按复制量计算耗时与空间
        string text = "搬到 " + where + "：容器 " + Containers + " 个（总数据约 " + ProgressInfo.FormatBytes(TotalBytes);
        if (CopyBytes > 0 && CopyBytes < TotalBytes)
            text += "，其中约 " + ProgressInfo.FormatBytes(CopyBytes) + " 需要跨盘复制";
        text += "）";
        if (Orphans > 0) text += "，另有 " + Orphans + " 个未入索引的容器一起搬";
        if (SkippedOrphans > 0) text += "；" + SkippedOrphans + " 个没有原路径的未入索引容器会留在原处";
        if (SameVolume || CopyBytes == 0)
            text += "\n同一块磁盘，改名即可，不复制文件内容，通常几秒完成。";
        else if (CopyBytes < TotalBytes)
            text += "\n部分容器需要跨磁盘复制（约 " + ProgressInfo.FormatBytes(CopyBytes) + "），其余同盘改名，请留出时间。";
        else
            text += "\n跨磁盘搬运，约 " + ProgressInfo.FormatBytes(CopyBytes) + " 需要完整读取并复制一遍，请留出时间。";
        if (FreeBytes > 0 || VolumeHeadroom.Count > 0)
        {
            if (FreeBytes > 0) text += "\n目标盘剩余空间：" + ProgressInfo.FormatBytes(FreeBytes);
            foreach (string line in VolumeHeadroom) text += "\n· " + line;
            if (CopyBytes >= 1024 * 1024)
                text += "\n跨盘复制需预留约 " + ProgressInfo.FormatBytes(CopyBytes + CopyBytes / 50 + SpaceGuard.OverheadBytes) +
                        "（含临时文件余量）";
            text += "。";
        }
        if (Blockers.Count > 0) text += "\n注意：" + string.Join("；", Blockers);
        return text;
    }
}

internal sealed class MoveResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public int Moved { get; init; }
    public int Orphans { get; init; }
    public long Bytes { get; init; }
    public bool OldDirectoriesRemoved { get; init; }
    public List<string> Warnings { get; } = new();
    public bool Cancelled { get; init; }
    /// <summary>索引与根配置是否已经在磁盘上提交到新位置（供界面给出准确状态说明）。</summary>
    public bool Committed { get; init; }
    /// <summary>U3：以冲突/现场保留结束（未提交且回退未完全确认，或已提交但收尾发现归属不明/目标未核实）。</summary>
    public bool Conflict { get; init; }
    /// <summary>U3：未提交但已确认回退完成——所有源容器核对在原位、本次产生的副本/改名均已清理，可安全重试。</summary>
    public bool SafeToRetry { get; init; }
}

internal enum MoveCommitState
{
    NotCommitted,
    Committed,
    MixedOrUnknown
}

#if FOLDERVAULT_TESTHOOK
internal sealed class MoveSimulatedCrashException : Exception
{
    public MoveSimulatedCrashException(string point) : base("模拟断电/硬中断：" + point) { }
}
#endif

internal sealed partial class VaultService
{
    // 职责：A-11 更换保险箱数据根目录
#if FOLDERVAULT_TESTHOOK
    /// <summary>测试故障注入点：参数为边界名称与当前条目（阶段边界条目可为 null）。抛异常即模拟该点中断。</summary>
    public static Action<string, MoveEntry?>? MoveFaultHook = null;
    /// <summary>测试钩子：强制把条目按跨卷复制路径处理（无需第二块物理盘）。</summary>
    public static bool MoveForceCrossVolume = false;
    public static bool MoveCorruptNextCopy = false;
    public static Func<string, long?>? MoveFreeSpaceOverride = null;
    /// <summary>M1 测试钩子：按路径模拟目标卷在线/离线（null=真实探测）。</summary>
    public static Func<string, bool>? MoveVolumeOnlineOverride = null;
    public static int MoveEntryCollectionCount;
    private static void InvokeMoveFault(string point, MoveEntry? entry = null) => MoveFaultHook?.Invoke(point, entry);
#else
    private static void InvokeMoveFault(string point, MoveEntry? entry) { }
#endif

    public VaultRootStatus CurrentRootStatus()
    {
        var status = new VaultRootStatus
        {
            Root = AppPaths.CustomRoot,
            Containers = Items.Count(x => !x.Protected && !string.IsNullOrEmpty(x.ContainerPath)),
            Bytes = Items.Where(x => !x.Protected).Sum(x => x.Size)
        };

        try
        {
            var known = new HashSet<string>(Items.Where(x => !string.IsNullOrEmpty(x.ContainerPath))
                .Select(x => x.ContainerPath), StringComparer.OrdinalIgnoreCase);
            foreach (var dir in EnumerateVaultDirScopes(true))
            {
                status.Directories.Add(dir.Path);
                status.Orphans += OrphanContainers(dir, known).Count;
            }
        }
        catch (Exception) { }

        return status;
    }

    /// <summary>迁移预览：先做纯路径校验，路径无效时 0 次磁盘清点。</summary>
    public MovePreview PreviewMove(string newRoot)
    {
        string normalized = "";
        bool toDefault = string.IsNullOrWhiteSpace(newRoot);
        if (!toDefault)
        {
            var (ok, error) = VaultRootPolicy.Validate(newRoot, forMigration: true);
            if (!ok)
                return new MovePreview { Ok = false, Error = error, ToDefault = false, OldRoot = AppPaths.CustomRoot };
            normalized = VaultRootPolicy.Normalize(newRoot);
        }

        List<VaultItem> sourceItems;
        try { sourceItems = ReadDiskIndexForMove(); }
        catch (Exception) { sourceItems = new List<VaultItem>(Items); }
        return EvaluateMove(toDefault ? "" : normalized, sourceItems, AppPaths.CustomRoot).Preview;
    }

    private (MovePreview Preview, List<MoveEntry> Entries) EvaluateMove(
        string normalized, List<VaultItem> sourceItems, string currentRoot)
    {
        bool toDefault = normalized.Length == 0;
        var blockers = new List<string>();
        if (MoveJournal.Exists) blockers.Add("上一次数据迁移没有收尾（journal/move.plan 仍在），请先完成或处理它。");
        if (IndexUnreadable || IndexMissing || IndexDamaged)
            blockers.Add("索引当前不可用于迁移（缺失、损坏或正在读取失败），请先从容器重建索引。");

        List<MoveEntry> entries;
        int missing, skippedOrphans;
        try
        {
            entries = CollectMoveEntries(normalized, sourceItems, out missing, out skippedOrphans);
            if (missing > 0)
                blockers.Add("有 " + missing + " 个已登记容器找不到。请确认对应磁盘已接回，或用「移除失效记录」「从容器重建索引」处理。");
        }
        catch (Exception ex)
        {
            return (new MovePreview { Ok = false, Error = "清点容器失败：" + ex.Message, Blockers = blockers }, new List<MoveEntry>());
        }

        // 提交前检查目标重名：只报告，不动任何已有目标文件
        foreach (var e in entries)
        {
            if (File.Exists(e.To))
                blockers.Add("目标位置已存在同名文件（不会覆盖）：" + e.To);
        }

        // 按真实卷分组：只累计跨卷复制的字节，逐卷检查可用空间（包含可用为 0 的情况）
        var copyBytesByVolume = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var freeByVolume = new Dictionary<string, long?>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            string vol = VolumeKeyOf(e.To);
            if (!copyBytesByVolume.ContainsKey(vol))
            {
                long? free = null;
                try
                {
#if FOLDERVAULT_TESTHOOK
                    if (MoveFreeSpaceOverride != null) free = MoveFreeSpaceOverride(Path.GetPathRoot(e.To)!);
                    else
#endif
                    {
                        var drive = new DriveInfo(Path.GetPathRoot(e.To)!);
                        if (drive.IsReady) free = drive.AvailableFreeSpace;
                    }
                }
                catch (Exception) { free = null; }
                freeByVolume[vol] = free;
                copyBytesByVolume[vol] = 0;
            }
            bool cross = !SameVolumeForMove(e.From, e.To);
#if FOLDERVAULT_TESTHOOK
            cross |= MoveForceCrossVolume;
#endif
            if (cross) copyBytesByVolume[vol] += e.Size;
        }

        long copyBytesTotal = copyBytesByVolume.Values.Sum();
        long freeDisplay = freeByVolume.Values.Where(v => v.HasValue).Select(v => v!.Value).DefaultIfEmpty(0L).Min();
        // M2：分卷余量说明（每个目标卷一行：需用空间含临时余量 / 当前剩余）
        var volumeHeadroom = new List<string>();
        foreach (var kv in copyBytesByVolume)
        {
            long need = kv.Value > 0
                ? kv.Value + kv.Value / 50 + SpaceGuard.OverheadBytes
                : 1L << 20; // 同卷改名不占目标数据空间，仅保留少量目录项余量
            if (freeByVolume[kv.Key].HasValue)
            {
                long headroomFree = freeByVolume[kv.Key]!.Value;
                volumeHeadroom.Add("卷 " + kv.Key + "：" + (kv.Value > 0
                    ? "需复制约 " + ProgressInfo.FormatBytes(kv.Value) + "，预留约 " + ProgressInfo.FormatBytes(need)
                    : "仅同盘改名，不复制数据，预留少量目录项空间") +
                    "，当前剩余 " + ProgressInfo.FormatBytes(headroomFree));
            }
            if (!freeByVolume[kv.Key].HasValue)
            {
                blockers.Add("无法确认目标磁盘剩余空间（卷：" + kv.Key + "），为避免写满磁盘已暂缓迁移。");
                continue;
            }
            long free = freeByVolume[kv.Key]!.Value;
            if (free < need)
                blockers.Add("目标盘空间不足（卷 " + kv.Key + "）：需要约 " + ProgressInfo.FormatBytes(need) +
                             "，当前只剩 " + ProgressInfo.FormatBytes(free) + "。");
        }
        volumeHeadroom.Sort(StringComparer.OrdinalIgnoreCase);

        // M2：同卷判定以“确实没有任何字节需要复制”为准（含测试强制的跨卷路径：有复制量就不能说只是改名）
        bool sameVolume = entries.Count > 0 && entries.All(e => SameVolumeForMove(e.From, e.To)) && copyBytesTotal == 0;
        bool sameAsCurrent = toDefault
            ? currentRoot.Length == 0
            : string.Equals(normalized, currentRoot, StringComparison.OrdinalIgnoreCase);

        // 位置没变：不搬任何文件（已入索引但落在其它目录的孤儿副本除外）
        if (sameAsCurrent && entries.Count == 0 && !toDefault)
        {
            // 已在该自定义根：NothingToDo 由属性给出，不在这里报错阻断（保持 MoveVaultRoot 幂等）
        }

        var preview = new MovePreview
        {
            Ok = true,
            OldRoot = currentRoot,
            NewRoot = normalized,
            ToDefault = toDefault,
            Containers = entries.Count(e => !e.Orphan),
            Orphans = entries.Count(e => e.Orphan),
            SkippedOrphans = skippedOrphans,
            // M2：Bytes 仅为跨卷复制量；总待搬数据量见 TotalBytes，预览与确认框统一按 TotalBytes/CopyBytes 说明
            Bytes = entries.Where(e => !SameVolumeForMove(e.From, e.To)).Sum(e => e.Size),
            CopyBytes = copyBytesTotal,
            TotalBytes = entries.Sum(e => e.Size),
            VolumeHeadroom = volumeHeadroom,
            FreeBytes = freeDisplay,
            SameVolume = sameVolume,
            SameAsCurrent = sameAsCurrent,
            NewRootSerial = toDefault ? "" : PathSafety.VolumeSerialOf(normalized),
            Blockers = blockers
        };
        return (preview, entries);
    }

    public MoveResult MoveVaultRoot(string newRoot, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        MoveResult? result = null;
        Store.WithGlobalLock(() => result = MoveCore(newRoot, progress, ct));
        return result!;
    }

    private MoveResult MoveCore(string newRoot, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();
        EnsureNoRotationInProgressForMove();

        bool toDefault = string.IsNullOrWhiteSpace(newRoot);
        string normalized = "";
        if (!toDefault)
        {
            var (ok, error) = VaultRootPolicy.Validate(newRoot, forMigration: true);
            if (!ok) return new MoveResult { Ok = false, Message = error, SafeToRetry = true };
            normalized = VaultRootPolicy.Normalize(newRoot);
        }

        // 在全局锁内读取配置与最新索引，不能拿预览时或解锁时的旧快照（M07）
        var baseCfg = LoadConfigWithLedger();
        string currentRoot = baseCfg.VaultRoot ?? "";
        SyncSessionToConfigRoot(baseCfg, currentRoot);
        MergeDiskIndexForRewrite();

        var (planInfo, entries) = EvaluateMove(toDefault ? "" : normalized, Items, currentRoot);
        if (!planInfo.Ok)
            return new MoveResult { Ok = false, Message = planInfo.Error, SafeToRetry = true };
        if (planInfo.Blockers.Count > 0)
            return new MoveResult { Ok = false, Message = string.Join("\n", planInfo.Blockers), SafeToRetry = true };
        // F1：尚未做任何准备（未建目录、未写计划、未读任何容器）就收到取消：立即返回，不扫描不清点不读文件
        if (ct.IsCancellationRequested)
        {
            return new MoveResult
            {
                Ok = false,
                Cancelled = true,
                SafeToRetry = true,
                Message = "已取消搬迁：尚未开始任何文件操作，所有容器仍在原位置。"
            };
        }

        var warnings = new List<string>();
        if (entries.Count == 0 && string.Equals(currentRoot, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return new MoveResult
            {
                Ok = true,
                Committed = true,
                Message = "位置没有变化，也没有需要搬迁的容器。"
            };
        }

        try
        {
            foreach (var dir in entries.Select(e => Path.GetDirectoryName(e.To) ?? "")
                         .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(dir);
                Store.HideFolderAttributes(dir);
                if (!SecurityUtil.IsPrivateVaultAcl(dir, true) && !SecurityUtil.SecureVaultDirectory(dir))
                    warnings.Add("未能把新目录收紧为仅当前账户可访问，请检查权限或安全软件。");
            }
        }
        catch (Exception ex)
        {
            return new MoveResult { Ok = false, Message = "无法创建目标目录，尚未移动任何文件：" + ex.Message, SafeToRetry = true };
        }

        var journal = new MovePlan
        {
            Version = 2,
            BatchId = Guid.NewGuid().ToString("N"),
            Phase = MoveJournal.PhasePlanned,
            OldRoot = currentRoot,
            NewRoot = normalized,
            NewRootSerial = planInfo.NewRootSerial,
            Items = entries
        };

        try
        {
            ct.ThrowIfCancellationRequested();
            // 二次确认所有目标仍不存在；先落完整意图计划，之后每次动作先写单项意图
            foreach (var e in journal.Items)
            {
                if (File.Exists(e.To))
                    throw new IOException("目标位置已有同名文件，已取消且未改动任何文件：" + e.To);
                e.TargetAbsentAtPlan = true;
            }
            // F01：静态不可变计划只在阶段边界写一次全量；先直接以 copying 阶段落基线，不重复写两次
            foreach (var e in journal.Items)
            {
                bool cross = !SameVolumeForMove(e.From, e.To);
#if FOLDERVAULT_TESTHOOK
                cross |= MoveForceCrossVolume;
#endif
                e.Operation = cross ? "copy" : "rename";
                e.Staging = Path.Combine(Path.GetDirectoryName(e.To)!,
                    ".fvmove-" + journal.BatchId[..12] + "-" + Path.GetFileName(e.To) + ".part");
            }
            journal.Phase = MoveJournal.PhaseCopying;
            MoveJournal.Save(journal, EncKey, MacKey);

            long totalBytes = Math.Max(1, journal.Items.Sum(e => e.Size));
            long doneBytes = 0;
            int total = journal.Items.Count;
            var itemById = journal.Items.Where(e => !e.Orphan)
                .ToDictionary(e => e.Id, e => e, StringComparer.OrdinalIgnoreCase);
            var serviceItemById = Items.Where(i => !string.IsNullOrEmpty(i.Id))
                .GroupBy(i => i.Id, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var e = journal.Items[i];
                if (File.Exists(e.To)) throw new IOException("目标文件在处理前被创建，已停止（不会覆盖）：" + e.To);

                bool cross = string.Equals(e.Operation, "copy", StringComparison.Ordinal);
                // P-A：先声明阶段再读取/校验源文件，大文件核对期间可见进度并可取消
                progress?.Report(new ProgressInfo(doneBytes, totalBytes, "核对源文件", Path.GetFileName(e.From), i + 1, total));
                e.CipherSha256 = ComputeFileSha256(e.From, ct, (read, len) =>
                {
                    if (progress == null) return;
                    progress.Report(new ProgressInfo(Math.Min(doneBytes + read, totalBytes), totalBytes,
                        "核对源文件", Path.GetFileName(e.From), i + 1, total));
                });
                ct.ThrowIfCancellationRequested();
                e.State = "intent";
                MoveJournal.AppendEvent(i, "intent", e.CipherSha256, EncKey, MacKey, journal.BatchId); // 只追加小帧，先持久化意图

                InvokeMoveFault("after-intent", e);
                string name = Path.GetFileName(e.From);
                if (!cross)
                {
                    progress?.Report(new ProgressInfo(doneBytes, totalBytes, "搬迁", name, i + 1, total));
                    Store.MoveFileWithRetry(e.From, e.To);
                    InvokeMoveFault("after-rename-before-save", e);
                    e.Renamed = true;
                    e.Done = true;
                    e.State = "ready";
                    doneBytes += e.Size;
                    progress?.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "搬迁",
                        name, i + 1, total));
                }
                else
                {
                    progress?.Report(new ProgressInfo(doneBytes, totalBytes, "复制", name, i + 1, total));
                    CopyWithProgress(e.From, e.Staging, totalBytes, ref doneBytes, progress, i + 1, total, ct);
#if FOLDERVAULT_TESTHOOK
                    if (MoveCorruptNextCopy)
                    {
                        MoveCorruptNextCopy = false;
                        using var corruptFs = new FileStream(e.Staging, FileMode.Open, FileAccess.ReadWrite);
                        corruptFs.Position = Math.Min(64, corruptFs.Length - 1);
                        int b = corruptFs.ReadByte();
                        corruptFs.Position = corruptFs.Position - 1;
                        corruptFs.WriteByte((byte)(b ^ 0xFF));
                        corruptFs.Flush(true);
                    }
#endif
                    progress?.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "校验",
                        name, i + 1, total));
                    VerifyCrossVolumeCopy(e, e.Staging, serviceItemById, ct);
                    ct.ThrowIfCancellationRequested();
                    // 独占暂存原子发布为 To：File.Move 不覆盖已存在目标
                    File.Move(e.Staging, e.To);
                    e.Done = true;
                    e.Renamed = false;
                    e.State = "ready";
                }
                MoveJournal.AppendEvent(i, "ready", e.CipherSha256, EncKey, MacKey, journal.BatchId);
                InvokeMoveFault("after-item-save", e);
            }

            // 最后一次取消检查放在提交之前；进入提交段后不再响应取消（M05）
            ct.ThrowIfCancellationRequested();
            journal.Phase = MoveJournal.PhaseCopied; // 仅表示文件就绪，提交与否由磁盘索引判定
            SaveMoveCheckpoint(journal);
            InvokeMoveFault("before-commit", null);
            ct.ThrowIfCancellationRequested(); // 取消信号在提交点最后一关检查（F05/M05）

            // ---------- 提交点 1：索引 ----------
            int reindexed = 0;
            foreach (var item in Items)
            {
                if (!itemById.TryGetValue(item.Id, out var e)) continue;
                item.ContainerPath = e.To;
                item.PendingPath = "";
                TouchItem(item);
                reindexed++;
            }
            if (reindexed > 0 || journal.Items.Count > 0) Persist();
            InvokeMoveFault("after-index-save", null);

            journal.Phase = MoveJournal.PhaseReindexed;
            SaveMoveCheckpoint(journal);
            InvokeMoveFault("after-index-journal-save", null);

            // ---------- 提交点 2：根配置（先于删旧与清计划） ----------
            SaveMoveRootConfig(journal);
            AppPaths.SetCustomRoot(journal.NewRoot, LoadConfigWithLedger().VaultRoots);
            _sessionVaultRoot = journal.NewRoot;
            journal.Phase = MoveJournal.PhaseConfigCommitted;
            SaveMoveCheckpoint(journal);
            InvokeMoveFault("after-config-save", null);

            // P-A：提交段开始后不可再响应取消，进度文案明确告知用户原因
            progress?.Report(new ProgressInfo(totalBytes, totalBytes, "提交索引与配置", "正在写入，此阶段不可取消", total, total));
            // M1：清计划前逐条核实新位置的唯一落点（真实存在且与计划记录的身份一致）；
            // 目标暂时离线/缺失/读取失败/内容不符时保留计划并报告待处理，绝不把未完成的搬迁报告为成功。
            var targetsNow = VerifyCommittedTargets(journal);
            if (!targetsNow.AllVerified)
                return PendingUnverifiedTargets(journal, targetsNow, warnings);

            // ---------- 阶段 3：清理旧文件（向前收尾，不可取消） ----------
            progress?.Report(new ProgressInfo(totalBytes, totalBytes, "清理旧文件", "正在核对并清理旧副本，此阶段不可取消", total, total));
            var cleanup = CleanupCommittedMoveSources(journal, progress);
            if (cleanup.PendingRetry > 0 || cleanup.Conflict > 0)
            {
                journal.Phase = cleanup.Conflict > 0 ? MoveJournal.PhaseConflict : MoveJournal.PhaseDeletePending;
                TrySaveMoveCheckpoint(journal, warnings);
                if (cleanup.PendingRetry > 0)
                    warnings.Add("有 " + cleanup.PendingRetry + " 个旧容器暂时删不掉（可能被占用或目标待核验），新位置副本已校验，下次启动会继续重试清理。");
            }
            warnings.AddRange(cleanup.Warnings);

            bool removedAny = RemoveEmptyVaultDirs(journal.Items.Select(e => Path.GetDirectoryName(e.From) ?? "")
                .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            bool cleared = cleanup.Failed == 0 && MoveJournal.Clear();
            if (!cleared && cleanup.Failed == 0)
                warnings.Add("迁移已完成，但迁移日志暂时删不掉；下次启动会确认已完成后自动清除，请勿手工删改容器。");

            if (CountKeptOldDirs(journal) > 0)
                warnings.Add("有 " + CountKeptOldDirs(journal) + " 个旧目录里还有其它内容，已保留未删除。");

            Audit.Log("move", "ok|" + journal.Items.Count + "|" + (planInfo.ToDefault ? "default" : planInfo.NewRoot) +
                              (cleanup.Conflict > 0 ? "|conflict=" + cleanup.Conflict : ""));
            var success = new MoveResult
            {
                Ok = true,
                Committed = true,
                Message = (cleanup.Conflict > 0 ? "数据位置已切换，但清理旧位置时发现归属不明的文件，已保留现场：" :
                        "已完成数据位置切换：") + (planInfo.ToDefault ? "默认位置（每个磁盘各一个）" : planInfo.NewRoot),
                Moved = reindexed,
                Orphans = journal.Items.Count(e => e.Orphan),
                Bytes = journal.Items.Sum(e => e.Size),
                OldDirectoriesRemoved = removedAny
            };
            success.Warnings.AddRange(warnings.Distinct());
            return success;
        }
#if FOLDERVAULT_TESTHOOK
        catch (MoveSimulatedCrashException)
        {
            throw; // 模拟真实断电：不走回退，现场原样留给 RecoverAll
        }
#endif
        catch (OperationCanceledException)
        {
            return HandleMoveAbort(journal, progress, canceled: true, null, warnings);
        }
        catch (Exception ex)
        {
            return HandleMoveAbort(journal, progress, canceled: false, ex, warnings);
        }
    }

    private static int CountKeptOldDirs(MovePlan plan) =>
        plan.Items.Select(e => Path.GetDirectoryName(e.From) ?? "").Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count(Directory.Exists);

    private MoveResult HandleMoveAbort(MovePlan journal, IProgress<ProgressInfo>? progress,
        bool canceled, Exception? error, List<string> warnings)
    {
        var state = GetMoveCommitState(journal);
        if (state == MoveCommitState.MixedOrUnknown)
        {
            journal.Phase = MoveJournal.PhaseConflict;
            TrySaveMoveCheckpoint(journal, warnings);
            var mixed = new MoveResult
            {
                Ok = false,
                Cancelled = canceled,
                Conflict = true,
                Message = "迁移提交状态不一致：部分索引或配置可能已指向新位置。已保留全部新旧文件与迁移日志，请使用「健康检查」核对，不要删除任何容器。"
            };
            mixed.Warnings.AddRange(warnings.Distinct());
            return mixed;
        }

        if (state == MoveCommitState.Committed)
        {
            // 索引已提交：只能向前收尾（补配置、清理已核实副本），绝不把文件回滚成索引指向旧路径
            return FinishCommittedMove(journal, warnings,
                canceled ? "迁移已提交后才收到取消请求：数据已在新位置生效，收尾已继续完成。" :
                           "迁移索引已提交，后续收尾遇到异常已自动继续处理：" + (error?.Message ?? ""));
        }

        // F1：没有任何项写入过“动作意图”事件（计划仍为初始阶段，或 copying 阶段但尚未追加任何意图）时，
        // 不可能动过任何源/目标文件：直接清计划返回，不再逐项整文件读哈希“确认未动过”。
        // 意图帧在每次触碰源文件之前落盘（见 MoveCore 的 AppendEvent("intent")），因此这里不会漏掉已开始的项。
        bool noItemTouched = journal.Phase == MoveJournal.PhasePlanned ||
                             (journal.Phase == MoveJournal.PhaseCopying && !File.Exists(MoveJournal.EventsPath));
        if (noItemTouched && MoveJournal.Clear())
        {
            Audit.Log("move", canceled ? "canceled-untouched" : "fail-untouched");
            return new MoveResult
            {
                Ok = false,
                Cancelled = canceled,
                SafeToRetry = true,
                Message = canceled
                    ? "已取消搬迁：尚未开始任何文件操作（未触碰源容器，也未复制数据），所有容器仍在原位置。"
                    : "迁移尚未开始任何文件操作即中止，所有容器仍在原位置。原因：" + error?.Message
            };
        }

        bool rolledBack = TryRollbackMove(journal, warnings);
        if (rolledBack && MoveJournal.Clear())
        {
            ReloadSessionAfterMoveAbort(journal);
            Audit.Log("move", canceled ? "canceled" : "fail-rolled-back");
            return new MoveResult
            {
                Ok = false,
                Cancelled = canceled,
                SafeToRetry = true,
                Message = (canceled ? "已取消搬迁：所有源容器均已核对在原位置，本次产生的副本/改名已回退。" :
                    "迁移没有完成：所有源容器均已核对在原位置，本次产生的副本/改名已回退。原因：" + error?.Message)
            };
        }

        journal.Phase = MoveJournal.PhaseConflict;
        TrySaveMoveCheckpoint(journal, warnings);
        Audit.Log("move", "conflict-preserved");
        var conflict = new MoveResult
        {
            Ok = false,
            Cancelled = canceled,
            Conflict = true,
            Message = rolledBack
                ? "操作未完成，源容器已回到原位，但迁移日志暂时删不掉；已保留待办记录，下次启动会继续收尾。" + (error != null ? "\n原因：" + error.Message : "")
                : "操作未完成，且部分现场无法自动确认归属。已保留全部文件、暂存与迁移日志（journal/move.plan），请勿手工删除新旧目录中的容器，请在「健康检查」或重启报告中查看冲突明细。"
        };
        conflict.Warnings.AddRange(warnings.Distinct());
        return conflict;
    }

    private MoveResult FinishCommittedMove(MovePlan journal, List<string> warnings, string message)
    {
        // 若配置尚未保存或不是目标根，先补齐根配置
        var cfg = Store.LoadConfig(out _);
        if (cfg != null && !string.Equals(cfg.VaultRoot, journal.NewRoot, StringComparison.OrdinalIgnoreCase))
            SaveMoveRootConfig(journal);
        AppPaths.SetCustomRoot(journal.NewRoot, LoadConfigWithLedger().VaultRoots);
        _sessionVaultRoot = journal.NewRoot;

        var fresh = Store.LoadIndex(EncKey, MacKey);
        ApplyItemsInPlace(fresh);

        // M1：源路径不在不代表搬迁一定成功。清计划/删旧副本之前，必须逐条确认目标真实存在且符合预期：
        // 目标盘暂时离线、目标缺失、读取失败或内容不一致时保留计划与全部现场，报告待处理。
        var targets = VerifyCommittedTargets(journal);
        if (!targets.AllVerified)
            return PendingUnverifiedTargets(journal, targets, warnings);

        var cleanup = CleanupCommittedMoveSources(journal, null);
        warnings.AddRange(cleanup.Warnings);
        bool removedAny = RemoveEmptyVaultDirs(journal.Items.Select(e => Path.GetDirectoryName(e.From) ?? "")
            .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        bool ok = true;
        if (cleanup.PendingRetry > 0 || cleanup.Conflict > 0)
        {
            journal.Phase = cleanup.Conflict > 0 ? MoveJournal.PhaseConflict : MoveJournal.PhaseDeletePending;
            TrySaveMoveCheckpoint(journal, warnings);
            if (cleanup.PendingRetry > 0)
                warnings.Add("有 " + cleanup.PendingRetry + " 个旧副本暂时无法删除（可能被占用），新位置副本已校验，下次启动会继续清理。");
            if (cleanup.Conflict > 0)
                warnings.Add("有 " + cleanup.Conflict + " 个旧路径文件无法确认属于本次搬迁，已保留未删除，请人工核对后再处理。");
        }
        else
        {
            ok = MoveJournal.Clear();
            if (!ok) warnings.Add("数据位置与索引已更新完成，但迁移日志暂未删除，下次启动会自动清理。");
        }

        var result = new MoveResult
        {
            Ok = true,
            Committed = true,
            Conflict = cleanup.Conflict > 0,
            Message = cleanup.Conflict > 0 ? "数据位置与索引已更新，但旧位置存在归属不明的文件，已保留现场并报告冲突。" : message,
            Moved = journal.Items.Count(e => !e.Orphan),
            Orphans = journal.Items.Count(e => e.Orphan),
            Bytes = journal.Items.Sum(e => e.Size),
            OldDirectoriesRemoved = removedAny
        };
        // Q04：收尾告警必须随返回值交给界面，不能只写进调用方传入的列表后丢弃
        result.Warnings.AddRange(warnings.Distinct());
        return result;
    }

    private sealed class MoveCleanupResult
    {
        public int Deleted;
        /// <summary>暂时删不掉（被占用等），可下次重试。</summary>
        public int PendingRetry;
        /// <summary>归属/身份冲突：不得再次自动尝试删除，必须人工核对。</summary>
        public int Conflict;
        public int Failed => PendingRetry + Conflict;
        public List<string> Warnings { get; } = new();
    }

    /// <summary>
    /// Q02：只有本批明确做过跨卷复制、且源与目标双方都与计划记录的密文 SHA-256 完全一致的旧路径文件才允许清理。
    /// 同卷改名后旧名再次出现，无论内容是否相同，都不是本批留下的副本（可能是用户从备份还原），只保留并报告冲突。
    /// </summary>
    private sealed class MoveTargetCheck
    {
        public int Verified;
        /// <summary>目标所在磁盘当前不可用（暂时离线），待接回后重试。</summary>
        public int Offline;
        /// <summary>目标盘在线但目标文件不存在。</summary>
        public int Missing;
        /// <summary>目标存在但读取/校验时抛异常（占用、权限、IO）。</summary>
        public int Unreadable;
        /// <summary>目标存在但内容与计划记录不一致。</summary>
        public int Mismatch;
        public List<string> Details { get; } = new();
        public bool AllVerified => Offline == 0 && Missing == 0 && Unreadable == 0 && Mismatch == 0;
        public int Unverified => Offline + Missing + Unreadable + Mismatch;
        public string Summary()
        {
            var parts = new List<string>();
            if (Offline > 0) parts.Add("目标盘暂时离线 " + Offline);
            if (Missing > 0) parts.Add("目标缺失 " + Missing);
            if (Unreadable > 0) parts.Add("目标读取失败 " + Unreadable);
            if (Mismatch > 0) parts.Add("内容不一致 " + Mismatch);
            return string.Join("、", parts);
        }
    }

    private static bool IsMoveVolumeReady(string path)
    {
#if FOLDERVAULT_TESTHOOK
        if (MoveVolumeOnlineOverride != null) return MoveVolumeOnlineOverride(path);
#endif
        return IsVolumeReady(path);
    }

    /// <summary>
    /// M1：逐条核实已提交搬迁的唯一落点。同卷改名与跨卷复制使用同一套身份判定：
    /// 计划记录了密文 SHA-256 时按密文哈希逐字节核对；旧版计划没有哈希时按容器解密与元数据归属核对。
    /// 区分：目标暂时离线、目标缺失、目标读取失败、目标不一致与目标完整存在。只读操作，可重复执行。
    /// </summary>
    private MoveTargetCheck VerifyCommittedTargets(MovePlan plan)
    {
        var check = new MoveTargetCheck();
        var details = new List<string>();
        foreach (var e in plan.Items)
        {
            if (!IsMoveVolumeReady(e.To))
            {
                check.Offline++;
                details.Add("目标盘暂时离线：" + e.To);
                continue;
            }
            if (!File.Exists(e.To))
            {
                check.Missing++;
                details.Add("目标容器缺失（旧位置也没有该文件时即无法确认数据落点）：" + e.To);
                continue;
            }
            try
            {
                bool owned;
                if (e.CipherSha256.Length > 0)
                {
                    owned = string.Equals(ComputeFileSha256(e.To, CancellationToken.None), e.CipherSha256,
                        StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    owned = IsOwnedCopy(e, e.To);
                }
                if (owned) check.Verified++;
                else
                {
                    check.Mismatch++;
                    details.Add("目标容器内容与迁移计划记录的不一致：" + e.To);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                check.Unreadable++;
                details.Add("目标容器暂时无法读取（可能被占用或权限不足）：" + e.To + "（" + ex.Message + "）");
            }
            catch (Exception ex)
            {
                check.Unreadable++;
                details.Add("目标容器校验失败：" + e.To + "（" + ex.Message + "）");
            }
        }
        check.Details.AddRange(details);
        return check;
    }

    /// <summary>M1：目标未全部核实时：保留迁移计划与全部新旧文件，返回待处理结果（不算成功，也不删任何东西）。</summary>
    private MoveResult PendingUnverifiedTargets(MovePlan journal, MoveTargetCheck targets, List<string> warnings)
    {
        if (targets.Mismatch > 0) journal.Phase = MoveJournal.PhaseConflict;
        TrySaveMoveCheckpoint(journal, warnings);
        warnings.InsertRange(0, targets.Details.Take(5));
        warnings.Add("有 " + targets.Unverified + " 个目标容器当前无法核实（" + targets.Summary() +
                     "）。已保留迁移计划与新旧位置的容器，未清理旧文件；目标恢复可访问后重新启动或再次执行恢复会自动继续核对。");
        Audit.Log("move", "targets-unverified|" + targets.Summary());
        var pending = new MoveResult
        {
            Ok = false,
            Committed = true,
            Conflict = true,
            Message = "搬迁已提交到新位置，但有 " + targets.Unverified + " 个目标容器当前无法核实（" + targets.Summary() +
                      "）。待目标恢复访问后会自动继续收尾；若确认文件已永久丢失，请勿手工删除迁移日志。",
            Moved = journal.Items.Count(e => !e.Orphan),
            Orphans = journal.Items.Count(e => e.Orphan),
            Bytes = journal.Items.Sum(e => e.Size)
        };
        pending.Warnings.AddRange(warnings.Distinct());
        return pending;
    }

    private MoveCleanupResult CleanupCommittedMoveSources(MovePlan journal, IProgress<ProgressInfo>? progress)
    {
        var res = new MoveCleanupResult();
        int total = journal.Items.Count;
        for (int i = 0; i < total; i++)
        {
            var e = journal.Items[i];
            if (!File.Exists(e.From)) continue;
            progress?.Report(new ProgressInfo(1, 1, "清理旧文件", Path.GetFileName(e.From), i + 1, total));

            bool isCopy = journal.Version >= 2 && e.TargetAbsentAtPlan &&
                          string.Equals(e.Operation, "copy", StringComparison.Ordinal);
            if (!isCopy)
            {
                // 同卷改名后旧名重新出现（或旧版无操作类型记录）：无法证明是本批冗余副本，绝不删除
                res.Conflict++;
                res.Warnings.Add("旧位置重新出现同名文件，无法确认是本次搬迁的副本（本次为同卷改名），已保留未删除：" + e.From);
                continue;
            }

            bool srcOwned, dstOwned;
            try { srcOwned = IsOwnedCopy(e, e.From); }
            catch (Exception ex)
            {
                res.Conflict++;
                res.Warnings.Add("核对旧副本失败，已保留未删除：" + e.From + "（" + ex.Message + "）");
                continue;
            }
            try { dstOwned = File.Exists(e.To) && IsOwnedCopy(e, e.To); }
            catch (Exception)
            {
                dstOwned = false;
            }

            if (!srcOwned)
            {
                // 旧路径内容与本批复制版本不同：可能是中断期间用户放入/还原的另一版本，保留现场
                res.Conflict++;
                res.Warnings.Add("旧位置文件内容与本次复制的版本不一致，已保留未删除：" + e.From);
                continue;
            }
            if (!dstOwned)
            {
                // 目标缺失或待核验：源很可能是最后一份有效数据，绝不删除
                res.PendingRetry++;
                res.Warnings.Add("新位置副本尚未通过核验，旧位置源文件已保留：" + e.To);
                continue;
            }
            if (TryDeleteFile(e.From)) res.Deleted++;
            else
            {
                res.PendingRetry++;
                res.Warnings.Add("旧副本暂时删不掉（可能被占用），下次启动会继续清理：" + e.From);
            }
        }
        return res;
    }

    /// <summary>
    /// Q03：逐项回退并核对最终文件状态。只有每一项都确认"源容器在原位完好、本批产生的暂存/目标副本已不存在"
    /// 才返回 true；任何删除失败、身份不明或读取异常都保留现场、写入警告并返回 false，计划不得清除。
    /// 本方法不响应取消（属于必要回退），重复执行幂等。
    /// </summary>
    private bool TryRollbackMove(MovePlan plan, List<string> warnings)
    {
        bool allSafe = true;
        foreach (var e in plan.Items)
        {
            try
            {
                bool fromOk = File.Exists(e.From) && IsOriginalSourceIntact(e, e.From);
                if (!fromOk)
                {
                    // From 不在了：只有确认 To（或完整暂存）就是那份原容器时才能移回，绝不把唯一副本删掉
                    string? sole = null;
                    if (File.Exists(e.To) && IsOwnedCopy(e, e.To)) sole = e.To;
                    else if (e.Staging.Length > 0 && File.Exists(e.Staging) && IsOwnedCopy(e, e.Staging)) sole = e.Staging;

                    if (sole != null)
                    {
                        Store.MoveFileWithRetry(sole, e.From);
                        fromOk = File.Exists(e.From) && IsOriginalSourceIntact(e, e.From);
                    }
                }
                if (!fromOk)
                {
                    warnings.Add("源容器未能确认在原位置完好：" + e.From);
                    allSafe = false;
                    continue;
                }

                // 独占暂存文件一定由本批创建（Version=2 才写 Staging）：删除失败必须保留待办
                if (e.Staging.Length > 0 && File.Exists(e.Staging) &&
                    (plan.Version >= 2 || e.TargetAbsentAtPlan))
                {
                    if (!TryDeleteFile(e.Staging))
                    {
                        warnings.Add("本次搬迁的临时暂存文件暂时删不掉，已保留待下次处理：" + e.Staging);
                        allSafe = false;
                    }
                }

                if (File.Exists(e.To))
                {
                    if (plan.Version >= 2 && e.TargetAbsentAtPlan)
                    {
                        // 新版：计划落盘时 To 不存在，且内容身份匹配原容器 → 属本批创建
                        if (IsOwnedCopy(e, e.To))
                        {
                            if (!TryDeleteFile(e.To))
                            {
                                warnings.Add("本次搬迁产生的目标副本暂时删不掉（可能被占用），已保留待下次重试：" + e.To);
                                allSafe = false;
                            }
                        }
                        else
                        {
                            // 归属不明或内容异常：保留现场，不自动删
                            warnings.Add("目标位置文件归属无法确认，已保留未删除：" + e.To);
                            allSafe = false;
                        }
                    }
                    else
                    {
                        // 旧版计划无“目标预先不存在”证明：只有 From 完好且 To 与 From 逐字节相同时，
                        // 才可视为冗余副本清理；否则可能是原有目标，一律保留。
                        if (string.Equals(ComputeFileSha256(e.From, CancellationToken.None),
                                ComputeFileSha256(e.To, CancellationToken.None), StringComparison.OrdinalIgnoreCase))
                        {
                            if (!TryDeleteFile(e.To))
                            {
                                warnings.Add("冗余副本暂时删不掉：" + e.To);
                                allSafe = false;
                            }
                        }
                        else
                        {
                            warnings.Add("旧版迁移计划缺少目标归属记录，目标文件已原样保留：" + e.To);
                            allSafe = false;
                        }
                    }
                }

                // 终态复核：源仍在原位完好，且本批的暂存与目标都已清理（或本就不属于本批/不存在）
                bool stagingLeft = e.Staging.Length > 0 && File.Exists(e.Staging) && plan.Version >= 2;
                if (!File.Exists(e.From) || !IsOriginalSourceIntact(e, e.From) || File.Exists(e.To) || stagingLeft)
                    allSafe = false;
            }
            catch (Exception ex)
            {
                allSafe = false;
                warnings.Add("回退检查失败（" + Path.GetFileName(e.From) + "）：" + ex.Message);
            }
        }
        return allSafe;
    }

    /// <summary>源文件仍在原位时，确认它仍是计划记录的那份容器（大小与密文哈希或完整解密元数据）。</summary>
    private bool IsOriginalSourceIntact(MoveEntry e, string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            if (e.CipherSha256.Length > 0)
                return string.Equals(ComputeFileSha256(path, CancellationToken.None), e.CipherSha256,
                    StringComparison.OrdinalIgnoreCase);
            return IsOwnedCopy(e, path);
        }
        catch (Exception) { return false; }
    }

    private bool IsOwnedCopy(MoveEntry e, string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            if (e.CipherSha256.Length > 0)
                return string.Equals(ComputeFileSha256(path, CancellationToken.None), e.CipherSha256,
                    StringComparison.OrdinalIgnoreCase);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
            using var sink = new FrameStripStream(Stream.Null);
            Crypto.DecryptStream(input, sink, EncKey, MacKey, out _, CancellationToken.None);
            var meta = sink.Meta;
            if (meta == null) return false;
            if (!e.Orphan && !string.Equals(meta.Id, e.Id, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (Exception) { return false; }
    }

    private void SaveMoveRootConfig(MovePlan journal)
    {
        var cfg = LoadConfigWithLedger();
        string previous = cfg.VaultRoot ?? "";
        if (previous.Length == 0 && journal.OldRoot.Length > 0) previous = journal.OldRoot;
        cfg.VaultRoot = journal.NewRoot;
        cfg.VaultRootSerial = journal.NewRootSerial;
        var history = new List<string>(cfg.VaultRoots ?? new List<string>());
        if (previous.Length > 0) history.Add(previous);
        cfg.VaultRoots = history
            .Where(h => !string.IsNullOrWhiteSpace(h) &&
                        !string.Equals(h, journal.NewRoot, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        InvokeMoveFault("before-root-config-save", null);
        SaveConfigSealed(cfg);

        var verify = Store.LoadConfig(out _);
        if (verify == null || !string.Equals(verify.VaultRoot, journal.NewRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("根目录配置写入后回读不一致，已停止后续清理。");
    }

    private void SaveMoveCheckpoint(MovePlan plan) => MoveJournal.Save(plan, EncKey, MacKey);

    private void TrySaveMoveCheckpoint(MovePlan plan, List<string> warnings)
    {
        try { SaveMoveCheckpoint(plan); }
        catch (Exception ex) { warnings.Add("迁移状态日志写入失败：" + ex.Message); }
    }

    private void ReloadSessionAfterMoveAbort(MovePlan journal)
    {
        try
        {
            var cfg = Store.LoadConfig(out _);
            if (cfg != null)
            {
                AppPaths.SetCustomRoot(cfg.VaultRoot, cfg.VaultRoots);
                _sessionVaultRoot = cfg.VaultRoot ?? "";
            }
            var disk = Store.LoadIndex(EncKey, MacKey);
            ApplyItemsInPlace(disk);
        }
        catch (Exception) { }
    }

    private void SyncSessionToConfigRoot(VaultConfig cfg, string cfgRoot)
    {
        AppPaths.SetCustomRoot(cfgRoot, cfg.VaultRoots);
        if (!string.Equals(_sessionVaultRoot, cfgRoot, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var disk = Store.LoadIndex(EncKey, MacKey);
                ApplyItemsInPlace(disk);
            }
            catch (Exception) { }
            _sessionVaultRoot = cfgRoot;
        }
    }

    /// <summary>原地更新 Items 中同 ID 的对象属性，保持外部持有的 VaultItem 引用同步（兼容既有契约）。</summary>
    private void ApplyItemsInPlace(List<VaultItem> incoming)
    {
        var current = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in Items) current[it.Id] = it;
        var next = new List<VaultItem>(incoming.Count);
        foreach (var inc in incoming)
        {
            if (current.TryGetValue(inc.Id, out var existing))
            {
                existing.Name = inc.Name;
                existing.OriginalPath = inc.OriginalPath;
                existing.ContainerPath = inc.ContainerPath;
                existing.PendingPath = inc.PendingPath;
                existing.Size = inc.Size;
                existing.HiddenAt = inc.HiddenAt;
                existing.Sha256 = inc.Sha256;
                existing.PayloadSha256 = inc.PayloadSha256;
                existing.ManifestHash = inc.ManifestHash;
                existing.IsDirectory = inc.IsDirectory;
                existing.Protected = inc.Protected;
                existing.Note = inc.Note;
                next.Add(existing);
            }
            else next.Add(inc);
        }
        Items.Clear();
        Items.AddRange(next);
        _dirty.Clear();
        _removed.Clear();
    }

    private static void EnsureNoRotationInProgressForMove()
    {
        if (RotationManifest.Load() != null)
            throw new InvalidOperationException("存在未完成的密码轮换，请先完成轮换收尾再迁移数据位置。");
    }

    private List<VaultItem> ReadDiskIndexForMove()
    {
        try
        {
            if (IndexMissing || IndexDamaged || IndexUnreadable) return new List<VaultItem>(Items);
            List<VaultItem> disk = new();
            Store.WithIndexLock(() => disk = Store.LoadIndex(EncKey, MacKey));
            return disk;
        }
        catch (Exception) { return new List<VaultItem>(Items); }
    }

    /// <summary>根据实际落盘索引与根配置判断迁移是否提交，绝不靠内存布尔或 copied 阶段名。</summary>
    private MoveCommitState GetMoveCommitState(MovePlan plan)
    {
        try
        {
            var diskIndex = Store.LoadIndex(EncKey, MacKey);
            var byId = diskIndex.ToDictionary(i => i.Id, i => i, StringComparer.OrdinalIgnoreCase);
            int nonOrphan = 0, atNew = 0;
            foreach (var e in plan.Items.Where(x => !x.Orphan))
            {
                nonOrphan++;
                if (byId.TryGetValue(e.Id, out var it) &&
                    string.Equals(Path.GetFullPath(it.ContainerPath), Path.GetFullPath(e.To),
                        StringComparison.OrdinalIgnoreCase)) atNew++;
            }

            bool indexCommitted = nonOrphan == 0 || atNew == nonOrphan;
            bool indexOld = nonOrphan > 0 && plan.Items.Where(x => !x.Orphan).All(e =>
                byId.TryGetValue(e.Id, out var it) &&
                string.Equals(Path.GetFullPath(it.ContainerPath), Path.GetFullPath(e.From),
                    StringComparison.OrdinalIgnoreCase));

            var cfg = Store.LoadConfig(out _);
            bool cfgCommitted = cfg != null &&
                                string.Equals(cfg.VaultRoot, plan.NewRoot, StringComparison.OrdinalIgnoreCase);

            if (nonOrphan == 0)
            {
                // 空箱或全是孤儿：配置根提交是提交点
                if (cfgCommitted) return MoveCommitState.Committed;
                if (cfg != null && string.Equals(cfg.VaultRoot, plan.OldRoot, StringComparison.OrdinalIgnoreCase))
                    return MoveCommitState.NotCommitted;
                return MoveCommitState.MixedOrUnknown;
            }

            if (indexCommitted && (cfgCommitted || atNew == nonOrphan))
            {
                // 索引已全部指向新位置即已提交；若部分项又指回旧位置由上面条件拦截
                return MoveCommitState.Committed;
            }
            if (indexOld && !cfgCommitted) return MoveCommitState.NotCommitted;
            return MoveCommitState.MixedOrUnknown;
        }
        catch (Exception)
        {
            return MoveCommitState.MixedOrUnknown; // 读不出索引时宁可保留现场也不回滚/删旧
        }
    }

    // ---------- 复制、校验与工具 ----------

    private static string ComputeFileSha256(string path, CancellationToken ct, Action<long, long>? progress = null)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        long len = fs.Length;
        long readTotal = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastMs = -1000;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int n;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, n);
                readTotal += n;
                if (progress != null && clock.Elapsed.TotalMilliseconds - lastMs >= 150)
                {
                    lastMs = clock.Elapsed.TotalMilliseconds;
                    progress(readTotal, len);
                }
            }
            return Convert.ToHexString(sha.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool SameVolumeForMove(string from, string to)
    {
        try
        {
            string a = PathSafety.VolumeSerialOf(from);
            string b = PathSafety.VolumeSerialOf(to);
            if (a.Length > 0 && b.Length > 0) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { }
        return string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase);
    }

    private static string VolumeKeyOf(string path)
    {
        try
        {
            string serial = PathSafety.VolumeSerialOf(path);
            if (serial.Length > 0) return serial;
        }
        catch (Exception) { }
        return Path.GetPathRoot(path) ?? path;
    }

    private static void CopyWithProgress(string from, string staging, long totalBytes, ref long doneBytes,
        IProgress<ProgressInfo>? progress, int index, int count, CancellationToken ct)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20,
            FileOptions.WriteThrough);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double lastReportMs = -1000;
        bool first = true;
        try
        {
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, n);
                doneBytes += n;
                // F08：首条立即报告，其后按 150ms 节流（每秒 ≤ 7 次），块级取消检查不变
                if (progress != null && (first || clock.Elapsed.TotalMilliseconds - lastReportMs >= 150))
                {
                    first = false;
                    lastReportMs = clock.Elapsed.TotalMilliseconds;
                    progress.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "搬迁",
                        Path.GetFileName(from), index, count));
                }
            }
            output.Flush(true);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void VerifyCrossVolumeCopy(MoveEntry entry, string stagedPath,
        Dictionary<string, VaultItem> serviceItemById, CancellationToken ct)
    {
        // 密文 SHA-256 与源文件逐字节一致；再完整解密验收（孤儿容器也不能只读头部，M08）
        string stagedHash = ComputeFileSha256(stagedPath, ct);
        if (!string.Equals(stagedHash, entry.CipherSha256, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("复制后的密文哈希与源容器不一致，已保留原容器。");

        if (!entry.Orphan)
        {
            if (!serviceItemById.TryGetValue(entry.Id, out var item))
                throw new InvalidOperationException("索引里找不到这条记录，已中止迁移。");
            VerifyContainer(stagedPath, ExpectedHash(item), item.Id, item.OriginalPath, item.IsDirectory, ct: ct);
        }
        else
        {
            // 完整流式解密校验内容 GCM/HMAC 与元数据绑定（不输出明文到磁盘）。
            // 注意不能对 stagedPath 用 IsContainerFile：暂存名是 .fvmove-*.part 而非 .fv，外层 From 已完成容器文件与属主筛选，
            // 且前面已核对 staged 密文 SHA-256 与源逐字节一致；这里再核验元数据完整且 Id 对应源文件名。
            using var input = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
            using var sink = new FrameStripStream(Stream.Null);
            Crypto.DecryptStream(input, sink, EncKey, MacKey, out _, ct);
            string expectedFileId = Path.GetFileNameWithoutExtension(entry.From);
            if (sink.Meta == null || !string.IsNullOrEmpty(expectedFileId) &&
                !string.Equals(sink.Meta.Id, expectedFileId, StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("复制后的未入索引容器完整校验失败（元数据与原容器不一致）。");
        }

        // 再次核对源文件在复制期间未被外部替换（可取消）
        if (!string.Equals(ComputeFileSha256(entry.From, ct), entry.CipherSha256,
                StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("复制期间源容器发生变化，已中止且保留原文件。");
    }

    private static List<MoveEntry> CollectMoveEntries(string targetRoot, List<VaultItem> sourceItems,
        out int missing, out int skippedOrphans)
    {
#if FOLDERVAULT_TESTHOOK
        MoveEntryCollectionCount++;
#endif
        missing = 0;
        skippedOrphans = 0;
        bool toDefault = targetRoot.Length == 0;
        var list = new List<MoveEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(sourceItems.Where(x => !string.IsNullOrEmpty(x.ContainerPath))
            .Select(x => x.ContainerPath), StringComparer.OrdinalIgnoreCase);

        foreach (var item in sourceItems)
        {
            if (item.Protected || string.IsNullOrEmpty(item.ContainerPath)) continue;
            if (!File.Exists(item.ContainerPath)) { missing++; continue; }
            if (!seen.Add(item.ContainerPath)) continue;

            string dir;
            try
            {
                dir = toDefault
                    ? AppPaths.DefaultVaultDirFor(item.OriginalPath)
                    : Path.Combine(targetRoot, AppPaths.UserVaultDirName);
            }
            catch (Exception ex)
            {
                throw new IOException("无法确定 " + item.OriginalPath + " 所在磁盘：" + ex.Message);
            }

            string to = Path.Combine(dir, Path.GetFileName(item.ContainerPath));
            if (string.Equals(to, item.ContainerPath, StringComparison.OrdinalIgnoreCase)) continue;

            list.Add(new MoveEntry
            {
                Id = item.Id,
                OriginalPath = item.OriginalPath,
                From = item.ContainerPath,
                To = to,
                Size = SafeFileLength(item.ContainerPath)
            });
        }

        foreach (var scope in EnumerateVaultDirScopes(true))
        {
            foreach (var f in OrphanContainers(scope, known))
            {
                if (!seen.Add(f)) continue;
                if (toDefault) { skippedOrphans++; continue; }
                string dir = Path.Combine(targetRoot, AppPaths.UserVaultDirName);
                string target = Path.Combine(dir, Path.GetFileName(f));
                if (string.Equals(target, f, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new MoveEntry
                {
                    Id = "",
                    From = f,
                    To = target,
                    Size = SafeFileLength(f),
                    Orphan = true
                });
            }
        }
        return list;
    }

    private static List<string> OrphanContainers(VaultDirScope scope, HashSet<string>? known = null)
    {
        var list = new List<string>();
        if (!Directory.Exists(scope.Path)) return list;
        // 不在此吞掉目录枚举异常：无法确认旧目录内容时迁移必须停止清点，而不是漏搬后误判
        foreach (var f in Directory.EnumerateFiles(scope.Path, "*.fv"))
        {
            if (!string.Equals(Path.GetExtension(f), ".fv", StringComparison.OrdinalIgnoreCase)) continue;
            if (known != null && known.Contains(f)) continue;
            if (!IsContainerFile(f)) continue;
            if (!BelongsToCurrentUser(scope, f)) continue;
            list.Add(f);
        }
        return list;
    }

    private static bool RemoveEmptyVaultDirs(List<string> dirs)
    {
        bool any = false;
        foreach (var dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                if (!AppPaths.IsVaultDirName(Path.GetFileName(dir.TrimEnd('\\')))) continue;
                if (Directory.EnumerateFileSystemEntries(dir).Any()) continue;

                File.SetAttributes(dir, FileAttributes.Directory);
                Directory.Delete(dir);
                any = true;
                Audit.Log("move", "old-dir-removed|" + Path.GetFileName(dir));
            }
            catch (Exception) { }
        }
        return any;
    }

    // ---------- 启动续跑 ----------

    private void ResumeMoveIfAny(RecoveryReport report)
    {
        // T3：四态读取。只有确定缺失才直接返回；不可读取/损坏时保留 move.plan 原样并报告待核对，
// 绝不隔离/删除唯一现场，也绝不据此认定“没有搬迁计划”。
        var inspection = MoveJournal.Inspect(EncKey, MacKey);
        if (inspection.State == MoveJournalState.Missing) return;
        if (inspection.State == MoveJournalState.Unreadable)
        {
            report.AddConflict("数据位置搬迁计划当前无法读取（可能被占用或权限不足）：" + inspection.Error +
                               "。已保留迁移日志、全部容器与现场，未做任何自动处理；请解除占用后重启。");
            Audit.Log("move", "plan-unreadable");
            return;
        }
        if (inspection.State == MoveJournalState.Corrupt)
        {
            report.AddConflict("数据位置搬迁计划文件存在但无法解析或校验失败：" + inspection.Error +
                               "。已原样保留 move.plan、全部新旧容器与现场，未做任何自动清理；请核对数据位置后再处理。");
            Audit.Log("move", "plan-corrupt");
            return;
        }
        MovePlan? plan = inspection.Plan;
        if (plan == null) return;

        if (MoveJournal.IsLive(plan))
        {
            report.AddConflict("另一个 FolderVault 实例正在更换数据位置，已跳过自动收尾。");
            return;
        }

        try
        {
            var state = GetMoveCommitState(plan);
            if (state == MoveCommitState.MixedOrUnknown || plan.Phase == MoveJournal.PhaseConflict && state != MoveCommitState.Committed)
            {
                // 即使日志此前写过 conflict，只要磁盘索引明确已提交，仍可安全向前收尾；未提交则看能否完全回退
                if (state == MoveCommitState.NotCommitted)
                {
                    // 继续走下面的回退分支
                }
                else
                {
                    plan.Phase = MoveJournal.PhaseConflict;
                    TrySaveMoveCheckpoint(plan, new List<string>());
                    report.AddConflict("数据迁移现场存在冲突或不一致，已保留新旧目录全部容器与迁移日志（未删除任何文件）。请先核对索引和根目录位置：" +
                                       plan.OldRoot + " → " + (plan.NewRoot.Length == 0 ? "默认位置" : plan.NewRoot));
                    return;
                }
            }

            state = GetMoveCommitState(plan);
            if (state == MoveCommitState.NotCommitted)
            {
                var warnings = new List<string>();
                bool rolledBack = TryRollbackMove(plan, warnings);
                if (rolledBack && MoveJournal.Clear())
                {
                    ReloadSessionAfterMoveAbort(plan);
                    report.RecoveredOne("上次更换数据位置未完成：已核对全部源容器在原位置完好，并清理了本次产生的临时副本/改名。");
                    Audit.Log("move", "resume|aborted-safely");
                }
                else
                {
                    plan.Phase = MoveJournal.PhaseConflict;
                    TrySaveMoveCheckpoint(plan, warnings);
                    report.AddConflict("上次更换数据位置中断后的自动回退未完全确认（剩余 " + warnings.Count +
                                       " 项待核对）。已保留全部新旧文件和迁移日志，绝不删除归属不明的文件：" +
                                       string.Join("；", warnings.Take(3)));
                    Audit.Log("move", "resume|conflict-preserved");
                }
                return;
            }

            // 已提交：补根配置、按核实后的新副本清理旧文件
            var w = new List<string>();
            var result = FinishCommittedMove(plan, w, "已继续完成上次数据迁移的收尾。");
            if (!result.Ok || result.Warnings.Count > 0 || w.Count > 0)
                report.AddConflict("上次更换数据位置已提交到新位置，但还有待处理/收尾告警：" +
                                   string.Join("；", w.Concat(result.Warnings).DefaultIfEmpty(result.Message).Take(6)));
            else
                report.RecoveredOne("已完成上次未收尾的数据迁移（根配置、索引与全部目标容器均已核实指向新位置）。");
            Audit.Log("move", "resume|finished");
        }
        catch (Exception ex)
        {
            report.AddConflict("收尾上次的数据迁移失败，已保留全部现场与日志：" + ex.Message);
            Audit.Log("move", "resume|fail|" + ex.GetType().Name);
        }
    }
}
