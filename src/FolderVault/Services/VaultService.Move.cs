using System.Security.Cryptography;

namespace FolderVault;

/// <summary>当前数据位置（给界面显示用，不含密钥材料）。</summary>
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

/// <summary>迁移前预览：能不能搬、要搬多少、目标盘够不够。</summary>
internal sealed class MovePreview
{
    public bool Ok { get; init; }
    public string Error { get; init; } = "";
    public string OldRoot { get; init; } = "";
    public string NewRoot { get; init; } = "";
    public bool ToDefault { get; init; }
    public int Containers { get; init; }
    public int Orphans { get; init; }
    public int SkippedOrphans { get; init; }
    public long Bytes { get; init; }
    public long FreeBytes { get; init; }
    public bool SameVolume { get; init; }
    /// <summary>目标位置与当前生效的位置是否同一个（空对空也算相同）。</summary>
    public bool SameAsCurrent { get; init; }
    public string NewRootSerial { get; init; } = "";
    public List<string> Blockers { get; init; } = new();
    public bool CanProceed => Ok && Blockers.Count == 0;

    /// <summary>
    /// 位置没变、也没有容器要搬：按下去只会写一遍配置，等于什么也没做。
    /// 界面据此禁掉「开始搬迁」，否则用户会以为按钮坏了或者搬了但没生效。
    /// </summary>
    public bool NothingToDo => CanProceed && Containers == 0 && Orphans == 0 && SameAsCurrent;

    public string Describe()
    {
        if (!Ok) return Error;
        if (NothingToDo)
            return ToDefault
                ? "当前就在默认位置（每个磁盘各一个），没有需要搬迁的容器。"
                : "当前就放在这个位置，没有需要搬迁的容器。";
        string where = ToDefault ? "默认位置（每个磁盘各一个）" : NewRoot;
        string text = "搬到 " + where + "：容器 " + Containers + " 个（约 " + ProgressInfo.FormatBytes(Bytes) + "）";
        if (Orphans > 0) text += "，另有 " + Orphans + " 个未入索引的容器一起搬";
        if (SkippedOrphans > 0) text += "；" + SkippedOrphans + " 个没有原路径的未入索引容器会留在原处";
        text += SameVolume ? "\n同一块磁盘，改名即可，通常几秒完成。" : "\n跨磁盘搬运，需要按数据量复制一遍，请留出时间。";
        if (FreeBytes > 0)
        {
            text += "\n目标盘剩余 " + ProgressInfo.FormatBytes(FreeBytes);
            // 小批量时空间余量由固定开销主导，写"约需 64 MB"只会让人以为要占这么多
            if (Bytes >= 1024 * 1024)
                text += "，本次约需 " + ProgressInfo.FormatBytes(Bytes + Bytes / 50 + SpaceGuard.OverheadBytes) +
                        "（含临时文件余量）";
            text += "。";
        }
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
}

internal sealed partial class VaultService
{
    // 职责：A-11 更换保险箱数据根目录
    // ---------- 状态 ----------

    /// <summary>当前数据位置摘要。</summary>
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
            // 只在"已经入索引的容器之外"才算孤儿，否则界面会把正常容器误报成未入索引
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

    /// <summary>
    /// 迁移预览。<paramref name="newRoot"/> 传空表示"回到默认布局（每个磁盘一个）"。
    /// 不做任何写入，可以放心在 UI 里反复调用。
    /// </summary>
    public MovePreview PreviewMove(string newRoot)
    {
        bool toDefault = string.IsNullOrWhiteSpace(newRoot);
        string normalized = "";
        string error = "";
        bool ok = true;

        if (!toDefault)
        {
            (ok, error) = VaultRootPolicy.Validate(newRoot, forMigration: true);
            if (ok) normalized = VaultRootPolicy.Normalize(newRoot);
        }

        var blockers = new List<string>();
        if (MoveJournal.Exists) blockers.Add("上一次数据迁移没有收尾（journal/move.plan 仍在），请先完成或隔离它。");
        if (IndexUnreadable) blockers.Add("索引当前无法读取，已拒绝迁移以免覆盖记录。");

        List<MoveEntry> entries;
        int missing;
        int skippedOrphans;
        try
        {
            entries = CollectMoveEntries(toDefault ? "" : normalized, out missing, out skippedOrphans);
            if (missing > 0)
                blockers.Add("有 " + missing + " 个容器的文件找不到。请先在主界面用「移除失效记录」或「从容器重建索引」处理。");
        }
        catch (Exception ex)
        {
            return new MovePreview { Ok = false, Error = "清点容器失败：" + ex.Message, Blockers = blockers };
        }

        long bytes = entries.Sum(e => e.Size);
        int containers = entries.Count(e => !e.Orphan);

        long free = 0;
        bool sameVolume = entries.Count > 0;
        try
        {
            var targets = entries.Select(e => Path.GetPathRoot(e.To) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var sources = entries.Select(e => Path.GetPathRoot(e.From) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            sameVolume = targets.Count == 1 && sources.Count == 1 &&
                         string.Equals(targets[0], sources[0], StringComparison.OrdinalIgnoreCase);
            if (targets.Count == 1 && targets[0].Length > 0)
            {
                var drive = new DriveInfo(targets[0]);
                if (drive.IsReady) free = drive.AvailableFreeSpace;
            }
        }
        catch (Exception) { }

        long needed = bytes + bytes / 50 + SpaceGuard.OverheadBytes;
        if (bytes > 0 && free > 0 && free < needed)
            blockers.Add("目标盘空间不足：需要约 " + ProgressInfo.FormatBytes(needed) +
                         "，当前只剩 " + ProgressInfo.FormatBytes(free) + "。");

        if (ok && !toDefault && entries.Count > 0 &&
            string.Equals(normalized, AppPaths.CustomRoot, StringComparison.OrdinalIgnoreCase))
            blockers.Add("新位置与当前位置相同。");

        return new MovePreview
        {
            Ok = ok,
            Error = error,
            OldRoot = AppPaths.CustomRoot,
            NewRoot = normalized,
            ToDefault = toDefault,
            Containers = containers,
            Orphans = entries.Count(e => e.Orphan),
            SkippedOrphans = skippedOrphans,
            Bytes = bytes,
            FreeBytes = free,
            SameVolume = sameVolume,
            SameAsCurrent = toDefault
                ? AppPaths.CustomRoot.Length == 0
                : string.Equals(normalized, AppPaths.CustomRoot, StringComparison.OrdinalIgnoreCase),
            NewRootSerial = toDefault ? "" : PathSafety.VolumeSerialOf(normalized),
            Blockers = blockers
        };
    }

    // ---------- 迁移 ----------

    /// <summary>
    /// 把容器搬到新的根目录（传空表示回到默认逐卷布局）。
    /// 顺序固定：复制/改名 → 全量校验 → 改索引 → 删旧；任何时刻每个容器都至少有一份通过校验的副本。
    /// </summary>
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

        var plan = PreviewMove(newRoot);
        if (!plan.Ok)
            return new MoveResult { Ok = false, Message = plan.Error };
        if (plan.Blockers.Count > 0)
            return new MoveResult { Ok = false, Message = string.Join("\n", plan.Blockers) };

        var entries = CollectMoveEntries(plan.NewRoot, out int missing, out _);
        if (missing > 0)
            return new MoveResult { Ok = false, Message = "有 " + missing + " 个容器的文件找不到，已中止迁移。" };

        var warnings = new List<string>();

        try
        {
            foreach (var dir in entries.Select(e => Path.GetDirectoryName(e.To) ?? "").Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (dir.Length == 0) continue;
                Directory.CreateDirectory(dir);
                Store.HideFolderAttributes(dir);
                if (!SecurityUtil.IsPrivateVaultAcl(dir, true) && !SecurityUtil.SecureVaultDirectory(dir))
                    warnings.Add("未能把新目录收紧为仅当前账户可访问：" + dir + "。请检查是否有安全软件拦截。");
            }
        }
        catch (Exception ex)
        {
            return new MoveResult { Ok = false, Message = "无法创建目标目录：" + ex.Message };
        }

        var journal = new MovePlan
        {
            Phase = MoveJournal.PhasePlanned,
            OldRoot = plan.OldRoot,
            NewRoot = plan.NewRoot,
            NewRootSerial = plan.ToDefault ? "" : PathSafety.VolumeSerialOf(plan.NewRoot),
            Items = entries
        };

        long totalBytes = Math.Max(1, journal.Items.Sum(e => e.Size));
        long doneBytes = 0;
        bool committed = false;

        try
        {
            MoveJournal.Save(journal, EncKey, MacKey);
            journal.Phase = MoveJournal.PhaseCopying;
            MoveJournal.Save(journal, EncKey, MacKey);

            // ---------- 阶段 1：搬运 + 全量校验 ----------
            int total = journal.Items.Count;
            for (int i = 0; i < total; i++)
            {
                var e = journal.Items[i];
                ct.ThrowIfCancellationRequested();

                if (File.Exists(e.To))
                    throw new IOException("目标位置已经有同名容器：" + e.To);

                bool sameVolume = string.Equals(Path.GetPathRoot(e.From), Path.GetPathRoot(e.To),
                    StringComparison.OrdinalIgnoreCase);
                string name = Path.GetFileName(e.From);

                if (sameVolume)
                {
                    progress?.Report(new ProgressInfo(doneBytes, totalBytes, "搬迁", name, i + 1, total));
                    Store.MoveFileWithRetry(e.From, e.To);
                    e.Renamed = true;
                    doneBytes += e.Size;
                    progress?.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "搬迁",
                        name, i + 1, total));
                }
                else
                {
                    CopyWithProgress(e.From, e.To, totalBytes, ref doneBytes, progress, i + 1, total, ct);
                    progress?.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "校验",
                        name, i + 1, total));
                    VerifyMovedContainer(e, e.To);
                }

                e.Done = true;
                MoveJournal.Save(journal, EncKey, MacKey);
            }

            // ---------- 阶段 2：改索引 ----------
            journal.Phase = MoveJournal.PhaseCopied;
            MoveJournal.Save(journal, EncKey, MacKey);

            var byId = journal.Items.Where(e => !e.Orphan)
                .ToDictionary(e => e.Id, e => e, StringComparer.OrdinalIgnoreCase);
            int reindexed = 0;
            foreach (var item in Items.ToList())
            {
                if (!byId.TryGetValue(item.Id, out var e)) continue;
                item.ContainerPath = e.To;
                item.PendingPath = "";
                TouchItem(item);
                reindexed++;
            }
            if (reindexed > 0) Persist();
            journal.Phase = MoveJournal.PhaseReindexed;
            MoveJournal.Save(journal, EncKey, MacKey);
            committed = true;

            // ---------- 阶段 3：删旧 ----------
            int deleteFailed = 0;
            int toDelete = journal.Items.Count;
            for (int i = 0; i < toDelete; i++)
            {
                var e = journal.Items[i];
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(e.From)) continue;
                progress?.Report(new ProgressInfo(totalBytes, totalBytes, "清理旧文件",
                    Path.GetFileName(e.From), i + 1, toDelete));
                if (!TryDeleteFile(e.From)) deleteFailed++;
            }

            var oldDirs = journal.Items.Select(e => Path.GetDirectoryName(e.From) ?? "")
                .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            bool removed = RemoveEmptyVaultDirs(oldDirs);
            int keptDirs = oldDirs.Count(Directory.Exists);

            if (deleteFailed > 0)
            {
                journal.Phase = MoveJournal.PhaseDeletePending;
                MoveJournal.Save(journal, EncKey, MacKey);
                warnings.Add("有 " + deleteFailed + " 个旧容器暂时删不掉，两份都在；下次启动会自动重试。");
            }
            else
            {
                MoveJournal.Clear();
            }

            // ---------- 阶段 4：改配置 ----------
            var cfg = LoadConfigWithLedger();
            string previous = AppPaths.CustomRoot;
            cfg.VaultRoot = plan.NewRoot;
            cfg.VaultRootSerial = plan.NewRootSerial;
            var history = new List<string>(cfg.VaultRoots ?? new List<string>());
            if (previous.Length > 0 && !history.Contains(previous, StringComparer.OrdinalIgnoreCase))
                history.Add(previous);
            cfg.VaultRoots = history
                .Where(h => !string.Equals(h, plan.NewRoot, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            SaveConfigSealed(cfg);

            if (keptDirs > 0)
                warnings.Add("有 " + keptDirs + " 个旧目录里还有其它内容，已保留未删除。");

            Audit.Log("move", "ok|" + journal.Items.Count + "|" + (plan.NewRoot.Length == 0 ? "default" : plan.NewRoot));
            var success = new MoveResult
            {
                Ok = true,
                Message = "已把 " + reindexed + " 个容器搬到" +
                          (plan.ToDefault ? "默认位置（每个磁盘各一个）" : " " + plan.NewRoot),
                Moved = reindexed,
                Orphans = journal.Items.Count(e => e.Orphan),
                Bytes = journal.Items.Sum(e => e.Size),
                OldDirectoriesRemoved = removed
            };
            success.Warnings.AddRange(warnings);
            return success;
        }
        catch (OperationCanceledException)
        {
            RollbackMoveJournal(journal, committed, warnings);
            Audit.Log("move", "canceled");
            var cancelled = new MoveResult
            {
                Ok = false,
                Cancelled = true,
                Message = "已取消：数据仍在原来的位置（这次只复制了一部分，已清理干净）。"
            };
            cancelled.Warnings.AddRange(warnings);
            return cancelled;
        }
        catch (Exception ex)
        {
            if (!committed)
            {
                RollbackMoveJournal(journal, false, warnings);
                Audit.Log("move", "fail|" + ex.GetType().Name);
                return new MoveResult
                {
                    Ok = false,
                    Message = "迁移没有完成，数据仍在原来的位置：" + ex.Message
                };
            }

            // 索引已改：只能往前修，绝不能回滚成"索引指向旧路径但旧文件已删"
            Audit.Log("move", "commit-warn|" + ex.GetType().Name);
            try
            {
                journal.Phase = MoveJournal.PhaseDeletePending;
                MoveJournal.Save(journal, EncKey, MacKey);
            }
            catch (Exception) { }

            var partial = new MoveResult
            {
                Ok = true,
                Message = "容器已搬到新位置，收尾步骤有告警（下次启动会继续处理）：" + ex.Message,
                Moved = journal.Items.Count(e => !e.Orphan)
            };
            partial.Warnings.AddRange(warnings);
            return partial;
        }
    }

    /// <summary>迁移未提交前的回退：删掉本次新建的副本，把改过名的改回去，清日志。</summary>
    private static void RollbackMoveJournal(MovePlan journal, bool committed, List<string> warnings)
    {
        if (committed) return;
        foreach (var e in journal.Items)
        {
            try
            {
                if (e.Renamed)
                {
                    if (File.Exists(e.To) && !File.Exists(e.From))
                        Store.MoveFileWithRetry(e.To, e.From);
                    continue;
                }
                if (File.Exists(e.To)) TryDeleteFile(e.To);
            }
            catch (Exception ex)
            {
                warnings.Add("回退时未能恢复 " + Path.GetFileName(e.From) + "：" + ex.Message);
            }
        }
        // 日志删不掉时不能让异常冒出去：界面会以为"取消失败"，而且用户会以为数据只搬了一半。
        // 留着日志，下次启动的续跑会按 planned/copying 阶段清掉未完成的副本。
        try { MoveJournal.Clear(); }
        catch (Exception ex) { warnings.Add("迁移日志暂时删不掉（下次启动会自动收尾）：" + ex.Message); }
    }

    private static void CopyWithProgress(string from, string to, long totalBytes, ref long doneBytes,
        IProgress<ProgressInfo>? progress, int index, int count, CancellationToken ct)
    {
        using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20,
            FileOptions.WriteThrough);
        byte[] buffer = new byte[1 << 20];
        int n;
        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, n);
            doneBytes += n;
            progress?.Report(new ProgressInfo(Math.Min(doneBytes, totalBytes), totalBytes, "搬迁",
                Path.GetFileName(from), index, count));
        }
        output.Flush(true);
    }

    /// <summary>校验刚搬过去的容器：索引里有记录就按记录哈希全量校验，孤儿容器至少要能读出头部。</summary>
    private void VerifyMovedContainer(MoveEntry entry, string path)
    {
        if (entry.Orphan)
        {
            ContainerMeta.ReadBest(path, EncKey, MacKey, CancellationToken.None);
            return;
        }

        var item = Items.FirstOrDefault(x => string.Equals(x.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                   ?? throw new InvalidOperationException("索引里找不到这条记录，已中止迁移。");
        VerifyContainer(path, ExpectedHash(item), item.Id, item.OriginalPath, item.IsDirectory);
    }

    /// <summary>
    /// 收集要搬的容器：索引里的隐藏容器 + 旧目录里的孤儿 .fv。
    /// <paramref name="targetRoot"/> 为空表示回到"每个磁盘一个"的默认布局，此时按原路径所在磁盘归位；
    /// 不知道原路径的孤儿容器留在原处（无法判断该去哪个磁盘）。
    /// </summary>
    private List<MoveEntry> CollectMoveEntries(string targetRoot, out int missing, out int skippedOrphans)
    {
        missing = 0;
        skippedOrphans = 0;
        bool toDefault = targetRoot.Length == 0;
        var list = new List<MoveEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in Items)
        {
            if (item.Protected || string.IsNullOrEmpty(item.ContainerPath)) continue;
            if (!File.Exists(item.ContainerPath))
            {
                missing++;
                continue;
            }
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
            // 已经在这个位置（例如切回默认时本来就在默认布局）：不需要搬，跳过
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
            foreach (var f in OrphanContainers(scope))
            {
                if (!seen.Add(f)) continue;
                if (toDefault)
                {
                    skippedOrphans++;
                    continue;
                }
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

    /// <summary>旧目录里没有索引记录的 .fv（改密必须一起轮换，所以迁移也一起搬）。</summary>
    private static List<string> OrphanContainers(VaultDirScope scope, HashSet<string>? known = null)
    {
        var list = new List<string>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(scope.Path, "*.fv"))
            {
                if (known != null && known.Contains(f)) continue;
                if (!IsContainerFile(f)) continue;
                try
                {
                    if (!BelongsToCurrentUser(scope, f)) continue;
                }
                catch (Exception) { continue; }
                list.Add(f);
            }
        }
        catch (Exception) { }
        return list;
    }

    /// <summary>删掉搬空的旧保险箱目录；目录里还有别的东西就保留。</summary>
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

    /// <summary>启动时处理未完成的迁移（崩溃/断电）。</summary>
    private void ResumeMoveIfAny(RecoveryReport report)
    {
        if (!MoveJournal.Exists) return;

        var plan = MoveJournal.Load(EncKey, MacKey);
        if (plan == null)
        {
            if (MoveJournal.Quarantine())
                report.AddConflict("检测到无法解析的数据迁移日志，已隔离（journal/move.plan.quarantined-*）。");
            else
                report.AddConflict("检测到无法解析的数据迁移日志，且隔离失败，请手动检查 " + MoveJournal.FilePath);
            return;
        }

        if (MoveJournal.IsLive(plan))
        {
            report.AddConflict("另一个 FolderVault 实例正在更换数据位置，已跳过。");
            return;
        }

        try
        {
            if (plan.Phase is MoveJournal.PhasePlanned or MoveJournal.PhaseCopying)
            {
                // 索引还没动过：把新建到一半的副本删掉（改名过的改回去），回到原样
                foreach (var e in plan.Items)
                {
                    if (e.Renamed && File.Exists(e.To) && !File.Exists(e.From))
                    {
                        try { Store.MoveFileWithRetry(e.To, e.From); } catch (Exception) { }
                        continue;
                    }
                    if (!e.Renamed && File.Exists(e.To)) TryDeleteFile(e.To);
                }
                MoveJournal.Clear();
                report.AddConflict("上次更换数据位置在复制阶段中断，已清理未完成的副本，数据仍在原来的位置。");
                Audit.Log("move", "resume|aborted-copy");
                return;
            }

            if (plan.Phase == MoveJournal.PhaseConflict)
            {
                report.AddConflict("上次更换数据位置停在冲突状态，请核对两处目录后手动确认：" +
                                   plan.OldRoot + " → " + (plan.NewRoot.Length == 0 ? "默认位置" : plan.NewRoot));
                return;
            }

            // copied / reindexed / delete-pending：索引已经指向新位置，只能往前收尾
            int deleted = 0, failed = 0;
            foreach (var e in plan.Items)
            {
                if (!File.Exists(e.From)) continue;
                if (!File.Exists(e.To))
                {
                    failed++;
                    continue;
                }
                if (TryDeleteFile(e.From)) deleted++;
                else failed++;
            }
            RemoveEmptyVaultDirs(plan.Items.Select(e => Path.GetDirectoryName(e.From) ?? "")
                .Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

            if (failed == 0)
            {
                MoveJournal.Clear();
                report.RecoveredOne("已完成上次未收尾的数据迁移（清理 " + deleted + " 个旧容器）。");
            }
            else
            {
                plan.Phase = MoveJournal.PhaseDeletePending;
                MoveJournal.Save(plan, EncKey, MacKey);
                report.AddConflict("上次更换数据位置还有 " + failed + " 个旧容器没删掉，两份都在，下次启动会继续。");
            }
            Audit.Log("move", "resume|finish|" + deleted);
        }
        catch (Exception ex)
        {
            report.AddConflict("收尾上次的数据迁移失败：" + ex.Message);
            Audit.Log("move", "resume|fail|" + ex.GetType().Name);
        }
    }
}