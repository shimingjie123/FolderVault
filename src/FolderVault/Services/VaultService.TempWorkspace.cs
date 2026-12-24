using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：临时明文目录的登记、基线指纹、保留与清理（T01）
    public const string KeepMarker = "keep-open.txt";

    private static string KeepMarkerPath(string dir) =>
        Path.Combine(AppPaths.KeepDir, Path.GetFileName(dir.TrimEnd('\\')) + ".keep");

    private static bool IsKept(string dir)
    {
        try
        {
            if (File.Exists(KeepMarkerPath(dir))) return true;
            string legacy = Path.Combine(dir, KeepMarker);
            if (!File.Exists(legacy)) return false;
            string text = File.ReadAllText(legacy);
            if (!text.StartsWith("保留的临时明文副本", StringComparison.Ordinal)) return false;

            Directory.CreateDirectory(AppPaths.KeepDir);
            File.WriteAllText(KeepMarkerPath(dir), dir + Environment.NewLine);
            try { File.Delete(legacy); } catch (Exception) { }
            return true;
        }
        catch (Exception)
        {
            // 标记读取失败时按已保留处理：宁可不自动删，也不冒丢编辑的风险
            return true;
        }
    }

    private static bool EnsureTempRoot()
    {
        Directory.CreateDirectory(AppPaths.TempRoot);
        return SecurityUtil.SecurePrivateDirectory(AppPaths.TempRoot);
    }

    private static void RegisterPendingCleanup(string dir)
    {
        try
        {
            EnsureTempRoot();
            Store.WithIndexLock(() =>
            {
                var list = ReadPending();
                if (list == null) return;
                list.RemoveAll(x => string.Equals(x.Path, dir, StringComparison.OrdinalIgnoreCase));
                list.Add(new PendingEntry
                {
                    Path = dir,
                    Time = DateTime.Now,
                    OwnerPid = Environment.ProcessId,
                    OwnerStartTicks = Store.CurrentProcessStartTicks(),
                    BaselineComplete = false // 解密未完成前一律不视为有基线
                });
                Store.WriteAtomic(AppPaths.PendingFile,
                    JsonSerializer.SerializeToUtf8Bytes(list));
            });
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "register-fail");
        }
    }

    /// <summary>解密完成后记录内容基线指纹（而非仅记一个时间点，避免 2 秒窗口与保留时间戳替换漏检）。</summary>
    private static void MarkPendingDecrypted(string dir)
    {
        string fingerprint = ComputeDirectoryBaseline(dir, out bool complete);
        try
        {
            Store.WithIndexLock(() =>
            {
                var list = ReadPending();
                if (list == null) return;
                var e = list.FirstOrDefault(x => string.Equals(x.Path, dir, StringComparison.OrdinalIgnoreCase));
                if (e == null) return;
                e.DecryptedAt = DateTime.UtcNow;
                e.BaselineComplete = complete;
                e.BaselineHash = complete ? fingerprint : "";
                Store.WriteAtomic(AppPaths.PendingFile,
                    JsonSerializer.SerializeToUtf8Bytes(list));
            });
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "mark-decrypted-fail");
        }
    }

    internal static void RegisterAndMarkBaselineForTest(string dir)
    {
        RegisterPendingCleanup(dir);
        MarkPendingDecrypted(dir);
    }

    public static List<string> ListOwnOpenDirs()
    {
        var result = new List<string>();
        try
        {
            if (!Directory.Exists(AppPaths.TempRoot)) return result;
            long myTicks = Store.CurrentProcessStartTicks();
            foreach (var dir in Directory.EnumerateDirectories(AppPaths.TempRoot, "open_*"))
            {
                if (!TryParseOwner(Path.GetFileName(dir), out int pid, out long ticks)) continue;
                if (pid != Environment.ProcessId) continue;
                if (myTicks > 0 && ticks > 0 && ticks != myTicks) continue;
                if (IsKept(dir)) continue;
                result.Add(dir);
            }
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "list-own-fail");
        }
        return result;
    }

    /// <summary>Q18：临时副本“保留/删除”的逐目录真实结果，界面与卸载流程据此决定是否允许继续退出。</summary>
    internal sealed class TempWorkspaceBatchResult
    {
        public List<string> Kept { get; } = new();
        public List<string> KeepFailed { get; } = new();
        public List<string> Deleted { get; } = new();
        public List<string> DeleteFailed { get; } = new();
        /// <summary>未处理/被跳过的目录（路径越界、原本不存在或已标记保留等），必须保留给用户核对。</summary>
        public List<string> Pending { get; } = new();
        public bool AllKept => KeepFailed.Count == 0 && Pending.Count == 0;
        public bool AllDeleted => DeleteFailed.Count == 0 && Pending.Count == 0;
    }

    public static void KeepOpenDirs(IEnumerable<string> paths) => KeepOpenDirsDetailed(paths);

    /// <summary>Q18：逐目录写保留标记并回读确认；写失败不能只写日志后当作已保留。</summary>
    public static TempWorkspaceBatchResult KeepOpenDirsDetailed(IEnumerable<string> paths)
    {
        var result = new TempWorkspaceBatchResult();
        var kept = new List<string>();
        foreach (var p in paths)
        {
            try
            {
                if (!IsInsideTemp(p) || !Directory.Exists(p)) { result.Pending.Add(p); continue; }
                Directory.CreateDirectory(AppPaths.KeepDir);
                string marker = KeepMarkerPath(p);
                string temp = marker + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                byte[] content = new UTF8Encoding(false).GetBytes(p + Environment.NewLine);
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           4096, FileOptions.WriteThrough))
                {
                    fs.Write(content, 0, content.Length);
                    fs.Flush(true);
                }
                File.Move(temp, marker, overwrite: true);
                if (!File.Exists(marker)) throw new IOException("保留标记写入后不存在。");
                string read = File.ReadAllText(marker);
                if (!read.StartsWith(p, StringComparison.OrdinalIgnoreCase)) throw new IOException("保留标记回读不一致。");
                result.Kept.Add(p);
                kept.Add(p);
                Audit.Log("cleanup", "user-keep|" + Audit.Mask(p));
            }
            catch (Exception ex)
            {
                result.KeepFailed.Add(p);
                Audit.Log("cleanup", "keep-fail|" + ex.GetType().Name);
            }
        }
        RemovePendingEntries(kept); // 只有确认已持久化保留的目录才移除待清理登记
        return result;
    }

    /// <summary>用户在退出弹窗中明确选择“删除副本并退出”：只删这批明确选择的目录，不走自动清扫的保守保留逻辑。</summary>
    public static int DeleteOpenDirsExplicitly(IEnumerable<string> paths)
    {
        var r = DeleteOpenDirsExplicitlyDetailed(paths);
        return r.DeleteFailed.Count + r.Pending.Count;
    }

    /// <summary>Q18：逐目录删除并回读确认，明确报告已删除、失败和未处理项。</summary>
    public static TempWorkspaceBatchResult DeleteOpenDirsExplicitlyDetailed(IEnumerable<string> paths)
    {
        var result = new TempWorkspaceBatchResult();
        var deleted = new List<string>();
        foreach (string dir in paths)
        {
            try
            {
                if (!IsInsideTemp(dir) || IsKept(dir)) { result.Pending.Add(dir); continue; }
                if (Directory.Exists(dir))
                {
                    ClearReadOnly(dir);
                    Directory.Delete(dir, true);
                }
                if (Directory.Exists(dir)) throw new IOException("删除后目录仍然存在（可能被占用）。");
                result.Deleted.Add(dir);
                deleted.Add(dir);
            }
            catch (Exception)
            {
                result.DeleteFailed.Add(dir);
                Audit.Log("cleanup", "explicit-delete-fail|" + Audit.Mask(dir));
            }
        }
        RemovePendingEntries(deleted);
        return result;
    }

    private static void RemovePendingEntries(IEnumerable<string> paths)
    {
        var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0) return;
        try
        {
            Store.WithIndexLock(() =>
            {
                var list = ReadPending();
                if (list == null) return;
                if (list.RemoveAll(x => set.Contains(x.Path)) > 0)
                    WritePendingOrDelete(list);
            });
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "pending-remove-fail");
        }
    }

    private static void WritePendingOrDelete(List<PendingEntry> list)
    {
        if (list.Count == 0)
        {
            if (File.Exists(AppPaths.PendingFile)) File.Delete(AppPaths.PendingFile);
        }
        else Store.WriteAtomic(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(list));
    }

    /// <summary>
    /// 计算目录完整基线指纹：相对路径 + 文件长度 + 修改时间 + 内容 SHA-256（以及目录项本身，能发现新建空目录）。
    /// 任何枚举/读取异常或超过 200,000 项都令 complete=false —— 无法确认即不自动清理。
    /// </summary>
    internal static string ComputeDirectoryBaseline(string dir, out bool complete)
    {
        complete = false;
        if (!Directory.Exists(dir)) return "";
        try
        {
            var lines = new List<string>();
            int count = 0;
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = 0
            };
            foreach (string d in Directory.EnumerateDirectories(dir, "*", opts))
            {
                if (++count > 200_000) return "";
                lines.Add("D|" + Path.GetRelativePath(dir, d));
            }
            foreach (string f in Directory.EnumerateFiles(dir, "*", opts))
            {
                if (++count > 200_000) return "";
                long len = new FileInfo(f).Length;
                long ticks = File.GetLastWriteTimeUtc(f).Ticks;
                byte[] hash;
                using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920))
                    hash = SHA256.HashData(fs);
                lines.Add("F|" + Path.GetRelativePath(dir, f) + "|" + len + "|" + ticks + "|" + Convert.ToHexString(hash));
            }
            lines.Sort(StringComparer.Ordinal);
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
            complete = true;
            return Convert.ToHexString(digest);
        }
        catch (Exception)
        {
            return "";
        }
    }

    public static int CleanupLeftovers(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        int failed = 0;
        try
        {
            // P-E：目录指纹计算、占用扫描与删除都不再持有全局操作锁；临时副本的登记只由 IndexLock 原子合并。
            // 这样启动/退出清理不会因另一实例持锁而失败，也不会把大文件哈希时间转嫁给全局锁等待者。
            failed = CleanupLeftoversCore(progress, ct);
        }
        catch (OperationCanceledException)
        {
            Audit.Log("cleanup", "canceled");
            failed++;
        }
        catch (Exception ex)
        {
            failed++;
            Audit.Log("cleanup", "core-fail|" + ex.GetType().Name);
        }
        return failed;
    }

    private static int CleanupLeftoversCore(IProgress<string>? progress = null, CancellationToken ct = default)
    {
        int failed = 0;
        progress?.Report("正在检查遗留的临时副本…");
        try { Store.CleanupStaleTempFiles(); } catch { }
        List<PendingEntry>? list = null;
        Store.WithIndexLock(() => list = ReadPending()); // 只短暂持索引锁读取登记快照，随后在锁外核对内容
        if (list == null)
        {
            Audit.Log("cleanup", "pending-unreadable-skip");
            return 1; // pending.json 不可读时绝不清空登记或盲扫
        }

        var removedRecords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Q19：记录清理开始时看到的每条登记快照，写回时只在“最新登记仍与快照一致”时才应用删除，
        // 绝不把旧基线字段覆盖回最新登记，也不复活已被其它实例移除的记录。
        var processed = new Dictionary<string, PendingEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e0 in list)
            if (!string.IsNullOrEmpty(e0.Path)) processed[e0.Path] = SnapshotPending(e0);

        // P-E：逐目录报告可见进度，长耗时基线哈希不在无反馈状态下进行
        int totalPending = list.Count;
        for (int idx = 0; idx < totalPending; idx++)
        {
            if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            var e = list[idx];
            if (idx % 10 == 0)
                progress?.Report("正在核对临时副本 " + (idx + 1) + "/" + totalPending + "…");
            if (string.IsNullOrEmpty(e.Path) || !IsInsideTemp(e.Path))
            {
                removedRecords.Add(e.Path ?? ""); // 只移除非法登记项，不触碰对应路径
                continue;
            }
            if (IsActiveOwner(e.OwnerPid, e.OwnerStartTicks, e.Path))
            {
                // T01/Q19：活动实例正在使用的副本绝不清理；其登记保持最新状态，不做覆盖写回
                continue;
            }
            if (!Directory.Exists(e.Path))
            {
                removedRecords.Add(e.Path);
                continue;
            }
            if (IsKept(e.Path))
            {
                continue;
            }

            if (!IsUnchangedWithCompleteBaseline(e, out string reason, out string quickState))
            {
                failed++;
                Audit.Log("cleanup", "keep-unconfirmed|" + Audit.Mask(e.Path));
                continue;
            }

#if FOLDERVAULT_TESTHOOK
            TempWorkspacePreDeleteHook?.Invoke(e.Path); // T1 测试：指纹算完后、删除前模拟“刷新登记/重新打开”
#endif
            // T1：耗时哈希已在锁外完成。删除前在短索引锁内重新读取最新登记，逐项核对
            // 记录版本（归属进程/时间/基线字段）、路径范围、是否保留、内容状态（轻量状态指纹与
            // 哈希前一致）后才删除；整个“复核+删除”在索引锁内完成，新登记无法与之并发插入。
            bool skipLocked = false;
            Store.WithIndexLock(() =>
            {
                var latest = ReadPending();
                if (latest == null)
                {
                    skipLocked = true;
                    failed++;
                    Audit.Log("cleanup", "skip-locked|pending-unreadable|" + Audit.Mask(e.Path));
                    return;
                }
                var rec = latest.FirstOrDefault(x => string.Equals(x.Path, e.Path, StringComparison.OrdinalIgnoreCase));
                if (rec == null || !processed.TryGetValue(e.Path, out var snap) || !SamePendingRecord(rec, snap))
                {
                    skipLocked = true; // 登记已被刷新/替换/移除：本轮不删，交给新一轮清理重新核对
                    Audit.Log("cleanup", "skip-locked|record-changed|" + Audit.Mask(e.Path));
                    return;
                }
                if (!IsInsideTemp(e.Path) || IsActiveOwner(rec.OwnerPid, rec.OwnerStartTicks, e.Path) || IsKept(e.Path))
                {
                    skipLocked = true;
                    Audit.Log("cleanup", "skip-locked|owner-or-keep-changed|" + Audit.Mask(e.Path));
                    return;
                }
                if (!Directory.Exists(e.Path))
                {
                    removedRecords.Add(e.Path);
                    skipLocked = true;
                    return;
                }
                string nowQuick = ComputeDirectoryQuickState(e.Path, out bool quickOk);
                if (!quickOk || !string.Equals(nowQuick, quickState, StringComparison.OrdinalIgnoreCase))
                {
                    skipLocked = true;
                    failed++;
                    Audit.Log("cleanup", "skip-locked|content-changed|" + Audit.Mask(e.Path));
                    return;
                }
                try
                {
                    ClearReadOnly(e.Path);
                    Directory.Delete(e.Path, true);
                    removedRecords.Add(e.Path);
                }
                catch (Exception)
                {
                    failed++;
                    Audit.Log("cleanup", "fail|" + Audit.Mask(e.Path));
                }
            });
            _ = skipLocked;
        }

        // Q19：写回前在 IndexLock 内以“最新登记”为主：只应用已核实且版本未变的删除；
        // 二次读取失败绝不当空列表覆盖；任何在清理期间新增/更新的登记原样保留。
        try
        {
            bool mergeOk = true;
            Store.WithIndexLock(() =>
            {
                var latest = ReadPending();
                if (latest == null)
                {
                    mergeOk = false;
                    Audit.Log("cleanup", "pending-merge-read-fail");
                    return;
                }
                int before = latest.Count;
                latest.RemoveAll(x =>
                    !string.IsNullOrEmpty(x.Path) &&
                    removedRecords.Contains(x.Path) &&
                    processed.TryGetValue(x.Path, out var snap) &&
                    SamePendingRecord(x, snap));
                if (latest.Count != before || !File.Exists(AppPaths.PendingFile) && latest.Count == 0)
                    WritePendingOrDelete(latest);
            });
            if (!mergeOk) failed++;
        }
        catch (Exception)
        {
            failed++;
            Audit.Log("cleanup", "pending-save-fail");
        }

        SweepEmptyUntrackedOpenDirs();
        progress?.Report(failed == 0 ? "临时副本清理完成。" : "临时副本清理完成，有 " + failed + " 项保留待处理。");
        return failed;
    }

    private static bool IsUnchangedWithCompleteBaseline(PendingEntry e, out string reason, out string quickState)
    {
        reason = "";
        quickState = "";
        if (!e.BaselineComplete || string.IsNullOrEmpty(e.BaselineHash))
        {
            reason = "缺少完整解密基线";
            return false;
        }
        // T1：先取哈希前的轻量内容状态（路径+大小+修改时间，不读文件内容），
        // 删除前在锁内重算并与它比较；哈希期间内容被改写则状态不一致而跳过。
        quickState = ComputeDirectoryQuickState(e.Path, out bool quickComplete);
        if (!quickComplete)
        {
            reason = "目录状态扫描不完整或文件正被占用";
            return false;
        }
        string now = ComputeDirectoryBaseline(e.Path, out bool complete);
        if (!complete)
        {
            reason = "目录扫描不完整或文件正被占用";
            return false;
        }
        if (!string.Equals(now, e.BaselineHash, StringComparison.OrdinalIgnoreCase))
        {
            reason = "临时副本与解密完成时相比发生了变化";
            return false;
        }
        return true;
    }

    /// <summary>T1：目录轻量状态（相对路径 + 大小 + 最后写入时间），不读取文件内容，用于删除前锁内快速确认内容未被改写。</summary>
    private static string ComputeDirectoryQuickState(string dir, out bool complete)
    {
        complete = false;
        try
        {
            var lines = new List<string>();
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = 0
            };
            int count = 0;
            foreach (string d in Directory.EnumerateDirectories(dir, "*", opts))
            {
                if (++count > 200_000) return "";
                lines.Add("D|" + Path.GetRelativePath(dir, d));
            }
            foreach (string f in Directory.EnumerateFiles(dir, "*", opts))
            {
                if (++count > 200_000) return "";
                long len = new FileInfo(f).Length;
                long ticks = File.GetLastWriteTimeUtc(f).Ticks;
                lines.Add("F|" + Path.GetRelativePath(dir, f) + "|" + len + "|" + ticks);
            }
            lines.Sort(StringComparer.Ordinal);
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
            complete = true;
            return Convert.ToHexString(digest);
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>无基线的未跟踪目录只清理“确认为空目录且非活动/未保留”的外壳；有内容的保留给用户核对。</summary>
    private static void SweepEmptyUntrackedOpenDirs()
    {
        try
        {
            if (!Directory.Exists(AppPaths.TempRoot)) return;
            var pendingPaths = new HashSet<string>(
                (ReadPending() ?? new List<PendingEntry>()).Select(x => x.Path),
                StringComparer.OrdinalIgnoreCase);

            foreach (var dir in Directory.EnumerateDirectories(AppPaths.TempRoot, "open_*"))
            {
                if (pendingPaths.Contains(dir) || IsKept(dir)) continue;
                if (TryParseOwner(Path.GetFileName(dir), out int pid, out long ticks) &&
                    IsActiveOwner(pid, ticks, dir)) continue;
                try
                {
                    if (Directory.EnumerateFileSystemEntries(dir).Any()) continue; // 有内容无基线：保留
                    File.SetAttributes(dir, FileAttributes.Directory);
                    Directory.Delete(dir);
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool TryParseOwner(string dirName, out int pid, out long ticks)
    {
        pid = 0;
        ticks = 0;
        if (!dirName.StartsWith("open_", StringComparison.Ordinal)) return false;
        string[] parts = dirName.Split('_');
        if (parts.Length < 4) return false;
        return int.TryParse(parts[1], out pid) && long.TryParse(parts[2], out ticks);
    }

    private static bool IsActiveOwner(int pid, long ticks, string path)
    {
        if (pid > 0 && pid != Environment.ProcessId && Store.IsProcessAlive(pid, ticks)) return true;
        if (pid <= 0)
        {
            try { return Directory.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-1); }
            catch (Exception) { return true; }
        }
        return false;
    }

    private static bool IsInsideTemp(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetFullPath(AppPaths.TempRoot)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Forget()
    {
        _forgotten = true;
        Array.Clear(EncKey);
        Array.Clear(MacKey);
        Items.Clear();
        _dirty.Clear();
        _removed.Clear();
    }

    private sealed class PendingEntry
    {
        public string Path { get; set; } = "";
        public DateTime Time { get; set; }
        public int OwnerPid { get; set; }
        public long OwnerStartTicks { get; set; }
        public DateTime DecryptedAt { get; set; }
        public string BaselineHash { get; set; } = "";
        public bool BaselineComplete { get; set; }
    }

    private static PendingEntry SnapshotPending(PendingEntry e) => new()
    {
        Path = e.Path, Time = e.Time, OwnerPid = e.OwnerPid, OwnerStartTicks = e.OwnerStartTicks,
        DecryptedAt = e.DecryptedAt, BaselineHash = e.BaselineHash, BaselineComplete = e.BaselineComplete
    };

    private static bool SamePendingRecord(PendingEntry a, PendingEntry b) =>
        string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase) &&
        a.OwnerPid == b.OwnerPid && a.OwnerStartTicks == b.OwnerStartTicks &&
        a.DecryptedAt == b.DecryptedAt && a.Time == b.Time &&
        a.BaselineComplete == b.BaselineComplete &&
        string.Equals(a.BaselineHash, b.BaselineHash, StringComparison.OrdinalIgnoreCase);

    private static List<PendingEntry>? ReadPending()
    {
        try
        {
            if (!File.Exists(AppPaths.PendingFile)) return new List<PendingEntry>();
            var json = File.ReadAllBytes(AppPaths.PendingFile);
            return JsonSerializer.Deserialize<List<PendingEntry>>(json) ?? new List<PendingEntry>();
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "pending-read-fail");
            return null; // 区分“没有文件”和“文件不可读”
        }
    }
}
