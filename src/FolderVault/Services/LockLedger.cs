using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FolderVault;

internal sealed class LockEntry
{
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public int OriginalAttributes { get; set; }
    public DateTime LockedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// Q-19 / L02：防误删锁台账与跨进程待处理队列。
/// 队列、认领批次、台账保存全部在同一把 GlobalLock 下串行；批次落盘确认后才清 batch。
/// </summary>
internal static class LockLedger
{
    public static string FilePath => Path.Combine(AppPaths.Root, "locks.bin");
    public static string PendingPath => Path.Combine(AppPaths.Root, "locks.pending");
    /// <summary>已认领但尚未确认并入台账的批次（崩溃后下次继续幂等重放）。</summary>
    public static string BatchPath => Path.Combine(AppPaths.Root, "locks.pending.batch");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public static List<LockEntry> Load(byte[] encKey, byte[] macKey)
    {
        try { return LoadStrict(encKey, macKey); }
        catch (Exception ex)
        {
            Audit.Log("lock", "ledger-read-fail|" + ex.GetType().Name);
            return new List<LockEntry>();
        }
    }

    /// <summary>严格读取：文件不存在才是空表；存在但占用、解密或格式失败一律抛异常，禁止用空表覆盖。</summary>
    public static List<LockEntry> LoadStrict(byte[] encKey, byte[] macKey)
    {
        if (!File.Exists(FilePath)) return new List<LockEntry>();
        var raw = Crypto.DecryptBytes(Store.ReadAllBytesWithRetry(FilePath), encKey, macKey);
        var list = JsonSerializer.Deserialize<List<LockEntry>>(raw, Opts) ?? new List<LockEntry>();
        return list.Where(e => IsValid(e)).ToList();
    }

    public static bool TryLoadStrict(byte[] encKey, byte[] macKey, out List<LockEntry> entries)
    {
        try { entries = LoadStrict(encKey, macKey); return true; }
        catch (Exception) { entries = new List<LockEntry>(); return false; }
    }

    public static void Save(List<LockEntry> entries, byte[] encKey, byte[] macKey)
    {
        AppPaths.EnsureRoot();
        var raw = JsonSerializer.SerializeToUtf8Bytes(entries, Opts);
        Store.WriteAtomic(FilePath, Crypto.EncryptBytes(raw, encKey, macKey));
    }

    private static bool IsValid(LockEntry e) =>
        e != null && !string.IsNullOrWhiteSpace(e.Path) && Path.IsPathFullyQualified(e.Path);

    /// <summary>无密钥命令行进程把变更追加到队列；与批次认领共用 GlobalLock，写失败抛给调用方。</summary>
    public static void QueuePending(string path, bool locked)
    {
        Store.WithGlobalLock(() =>
        {
            try
            {
                AppPaths.EnsureRoot();
                string full = Path.GetFullPath(path);
                byte[] line = Encoding.UTF8.GetBytes((locked ? "lock\t" : "unlock\t") + full + Environment.NewLine);
                using var fs = new FileStream(PendingPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                fs.Seek(0, SeekOrigin.End);
                fs.Write(line, 0, line.Length);
                fs.Flush(true);
            }
            catch (Exception ex)
            {
                Audit.Log("lock", "pending-write-fail|" + ex.GetType().Name);
                throw;
            }
        });
    }

    /// <summary>
    /// 认领待处理批次（在 GlobalLock 内调用）：把遗留 batch + 当前 pending 原始行写成一个持久化批次，
    /// 先确认 batch 写盘成功再删除 pending。绝不“先删 pending 再尝试保存台账”。
    /// </summary>
    public static List<(string Path, bool Locked)> ClaimPendingBatch()
    {
        var rawLines = new List<string>();
        try
        {
            if (File.Exists(BatchPath)) rawLines.AddRange(File.ReadAllLines(BatchPath, Encoding.UTF8));
            if (File.Exists(PendingPath)) rawLines.AddRange(File.ReadAllLines(PendingPath, Encoding.UTF8));
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "pending-read-fail|" + ex.GetType().Name);
            throw new IOException("读取锁待处理队列失败，队列原样保留：" + ex.Message, ex);
        }

        var result = ParseLines(rawLines);
        if (rawLines.Count == 0)
        {
            TryDeleteIfExists(BatchPath);
            return result;
        }

        AppPaths.EnsureRoot();
        Store.WriteAtomic(BatchPath, Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, rawLines) + Environment.NewLine));
        if (File.Exists(PendingPath)) File.Delete(PendingPath); // batch 原子写成功后才移除原 pending
        return result;
    }

    /// <summary>台账保存成功后才确认清除批次。返回 false 表示批次文件还在（下次幂等重放）。</summary>
    public static bool AckPendingBatch()
    {
        try
        {
            if (File.Exists(BatchPath)) File.Delete(BatchPath);
            return !File.Exists(BatchPath);
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "batch-ack-fail|" + ex.GetType().Name);
            return false;
        }
    }

    private static List<(string Path, bool Locked)> ParseLines(IEnumerable<string> lines)
    {
        var list = new List<(string, bool)>();
        foreach (string raw in lines)
        {
            int tab = raw.IndexOf('\t');
            if (tab <= 0) continue;
            string kind = raw[..tab];
            string path = raw[(tab + 1)..].Trim();
            if (path.Length == 0 || !Path.IsPathFullyQualified(path)) continue;
            list.Add((path, kind == "lock"));
        }
        return list;
    }

    /// <summary>兼容旧调用：只读当前队列（不删除），新代码请用 Claim/Ack。</summary>
    public static List<(string Path, bool Locked)> TakePending()
    {
        var list = new List<(string, bool)>();
        Store.WithGlobalLock(() =>
        {
            try
            {
                if (File.Exists(BatchPath)) list.AddRange(ParseLines(File.ReadAllLines(BatchPath, Encoding.UTF8)));
                if (File.Exists(PendingPath)) list.AddRange(ParseLines(File.ReadAllLines(PendingPath, Encoding.UTF8)));
            }
            catch (Exception ex) { Audit.Log("lock", "pending-read-fail|" + ex.GetType().Name); }
        });
        return list;
    }

    private static void TryDeleteIfExists(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public static string Describe(LockEntry e)
    {
        string age = e.LockedAt == default ? "时间未知" : "锁于 " + e.LockedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return (e.IsDirectory ? "文件夹" : "文件") + "｜" + age;
    }
}
