using System.Text.Json;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：临时明文目录的登记、保留与清理
    // ---------- 临时目录清理 ----------

    /// <summary>旧版保留标记；仅用于识别/迁移旧目录，新标记写在 %TEMP%\FolderVault\kept。</summary>
    public const string KeepMarker = "keep-open.txt";

    private static string KeepMarkerPath(string dir) =>
        Path.Combine(AppPaths.KeepDir, Path.GetFileName(dir.TrimEnd('\\')) + ".keep");

    /// <summary>
    /// 是否被用户标记为保留。优先看 work 目录外的新标记；
    /// 旧版在 work 目录内写的 keep-open.txt 只有内容匹配时才认，避免用户同名文件冲突。
    /// </summary>
    private static bool IsKept(string dir)
    {
        try
        {
            if (File.Exists(KeepMarkerPath(dir))) return true;
            string legacy = Path.Combine(dir, KeepMarker);
            if (!File.Exists(legacy)) return false;
            string text = File.ReadAllText(legacy);
            if (!text.StartsWith("保留的临时明文副本", StringComparison.Ordinal)) return false;

            // 迁移到 work 目录外，后续不再受用户文件同名影响
            Directory.CreateDirectory(AppPaths.KeepDir);
            File.WriteAllText(KeepMarkerPath(dir), dir + Environment.NewLine);
            try { File.Delete(legacy); } catch (Exception) { }
            return true;
        }
        catch (Exception)
        {
            return false;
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
            // 跨进程 read-modify-write 必须串行，否则多个 --hide 进程会互相覆盖登记
            Store.WithIndexLock(() =>
            {
                var list = ReadPending();
                list.RemoveAll(x => string.Equals(x.Path, dir, StringComparison.OrdinalIgnoreCase));
                list.Add(new PendingEntry
                {
                    Path = dir,
                    Time = DateTime.Now,
                    OwnerPid = Environment.ProcessId,
                    OwnerStartTicks = Store.CurrentProcessStartTicks()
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

    /// <summary>解密完成后记录基线时间，用于判断临时副本是否被外部编辑过。</summary>
    private static void MarkPendingDecrypted(string dir)
    {
        try
        {
            Store.WithIndexLock(() =>
            {
                var list = ReadPending();
                var e = list.FirstOrDefault(x => string.Equals(x.Path, dir, StringComparison.OrdinalIgnoreCase));
                if (e == null) return;
                e.DecryptedAt = DateTime.UtcNow;
                Store.WriteAtomic(AppPaths.PendingFile,
                    JsonSerializer.SerializeToUtf8Bytes(list));
            });
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "mark-decrypted-fail");
        }
    }

    /// <summary>本进程登记在册、仍存在的临时明文目录（按打开顺序）。</summary>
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

    /// <summary>用户选择保留临时副本：写标记防止后续自动清理，并移除登记。</summary>
    public static void KeepOpenDirs(IEnumerable<string> paths)
    {
        var kept = new List<string>();
        foreach (var p in paths)
        {
            try
            {
                if (!IsInsideTemp(p) || !Directory.Exists(p)) continue;
                Directory.CreateDirectory(AppPaths.KeepDir);
                File.WriteAllText(KeepMarkerPath(p), p + Environment.NewLine);
                kept.Add(p);
                Audit.Log("cleanup", "user-keep|" + Audit.Mask(p));
            }
            catch (Exception)
            {
                Audit.Log("cleanup", "keep-fail");
            }
        }
        RemovePendingEntries(kept);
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
                if (list.RemoveAll(x => set.Contains(x.Path)) > 0)
                    Store.WriteAtomic(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(list));
            });
        }
        catch (Exception)
        {
            Audit.Log("cleanup", "pending-remove-fail");
        }
    }

    /// <summary>解密完成后目录内是否有文件被写入过（说明外部编辑器可能还有未保存内容）。</summary>
    private static bool LooksEdited(string dir, PendingEntry entry)
    {
        if (entry.DecryptedAt == default) return false;
        DateTime cutoff = entry.DecryptedAt.AddSeconds(2);
        try
        {
            if (!Directory.Exists(dir)) return false;
            int guard = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (++guard > 200_000) return false;
                if (File.GetLastWriteTimeUtc(f) > cutoff) return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
        return false;
    }

    public static int CleanupLeftovers()
    {
        int failed = 0;
        try
        {
            // 清理是尽力而为：另一个进程长时间隐藏时不阻塞启动/退出
            Store.WithGlobalLock(TimeSpan.FromSeconds(2), () => failed = CleanupLeftoversCore());
        }
        catch (Exception)
        {
            failed++;
            Audit.Log("cleanup", "lock-fail");
        }
        return failed;
    }

    private static int CleanupLeftoversCore()
    {
        int failed = 0;
        Store.CleanupStaleTempFiles();
        var list = ReadPending();
        var keep = new List<PendingEntry>();
        foreach (var e in list)
        {
            if (string.IsNullOrEmpty(e.Path)) continue;

            // 只删自己临时目录里的东西：pending.json 可被同用户改写，不能当删除指令用
            if (!IsInsideTemp(e.Path))
            {
                Audit.Log("cleanup", "skip-outside");
                continue;
            }

            if (IsActiveOwner(e.OwnerPid, e.OwnerStartTicks, e.Path)) continue;

            if (IsKept(e.Path))
            {
                Audit.Log("cleanup", "skip-kept|" + Audit.Mask(e.Path));
                continue;
            }

            // 解密后被外部编辑过的副本默认保留：里面可能有用户尚未保存的新内容
            if (LooksEdited(e.Path, e))
            {
                failed++;
                keep.Add(e);
                Audit.Log("cleanup", "keep-edited|" + Audit.Mask(e.Path));
                continue;
            }

            try
            {
                if (Directory.Exists(e.Path))
                {
                    ClearReadOnly(e.Path);
                    Directory.Delete(e.Path, true);
                }
            }
            catch (Exception)
            {
                failed++;
                keep.Add(e);
                Audit.Log("cleanup", "fail|" + Audit.Mask(e.Path));
            }
        }

        try
        {
            // 与 RegisterPendingCleanup 共用索引锁，避免跨进程读-改-写互相覆盖
            Store.WithIndexLock(() =>
            {
                if (keep.Count == 0)
                {
                    if (File.Exists(AppPaths.PendingFile)) File.Delete(AppPaths.PendingFile);
                }
                else
                {
                    Store.WriteAtomic(AppPaths.PendingFile,
                        JsonSerializer.SerializeToUtf8Bytes(keep));
                }
            });
        }
        catch (Exception)
        {
            failed++;
            Audit.Log("cleanup", "pending-save-fail");
        }

        failed += TrySweepOpenDirs();
        return failed;
    }

    /// <summary>清理所有遗留的 open_* 明文目录（不碰仍被活动进程使用的目录）。</summary>
    private static int TrySweepOpenDirs()
    {
        int failed = 0;
        try
        {
            if (!Directory.Exists(AppPaths.TempRoot)) return 0;
            var pendingByPath = ReadPending()
                .Where(x => !string.IsNullOrEmpty(x.Path))
                .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var dir in Directory.EnumerateDirectories(AppPaths.TempRoot, "open_*"))
            {
                string name = Path.GetFileName(dir);
                if (TryParseOwner(name, out int pid, out long ticks))
                {
                    if (IsActiveOwner(pid, ticks, dir)) continue;
                }
                else
                {
                    // 旧版本目录没有进程标记：只清理一小时以前的，避免误删仍在运行的旧实例
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(dir) > DateTime.UtcNow.AddHours(-1)) continue;
                    }
                    catch (Exception) { continue; }
                }

                if (IsKept(dir))
                {
                    Audit.Log("cleanup", "skip-kept|" + name);
                    continue;
                }

                if (pendingByPath.TryGetValue(dir, out var entry) && LooksEdited(dir, entry))
                {
                    failed++;
                    Audit.Log("cleanup", "keep-edited|" + name);
                    continue;
                }

                try
                {
                    ClearReadOnly(dir);
                    Directory.Delete(dir, true);
                }
                catch (Exception)
                {
                    failed++;
                    Audit.Log("cleanup", "sweep-fail|" + name);
                }
            }
        }
        catch (Exception)
        {
            failed++;
            Audit.Log("cleanup", "sweep-fail");
        }
        return failed;
    }

    private static bool TryParseOwner(string dirName, out int pid, out long ticks)
    {
        pid = 0;
        ticks = 0;
        // open_<pid>_<startTicks>_...
        if (!dirName.StartsWith("open_", StringComparison.Ordinal)) return false;
        string[] parts = dirName.Split('_');
        if (parts.Length < 4) return false;
        return int.TryParse(parts[1], out pid) && long.TryParse(parts[2], out ticks);
    }

    private static bool IsActiveOwner(int pid, long ticks, string path)
    {
        if (pid > 0 && pid != Environment.ProcessId && Store.IsProcessAlive(pid, ticks))
        {
            Audit.Log("cleanup", "skip-active");
            return true;
        }

        // 没有所有者信息时，只保护近期目录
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

    /// <summary>锁定时把密钥从内存里抹掉，并让这个服务实例永久失效。</summary>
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
        /// <summary>解密完成时间；用于判断副本是否在打开后被外部编辑过。</summary>
        public DateTime DecryptedAt { get; set; }
    }

    private static List<PendingEntry> ReadPending()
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
            return new List<PendingEntry>();
        }
    }

}
