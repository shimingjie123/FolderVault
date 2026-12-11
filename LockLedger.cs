using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FolderVault;

/// <summary>Q-19：一条防误删锁记录。路径只在加密台账里出现。</summary>
internal sealed class LockEntry
{
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public int OriginalAttributes { get; set; }
    public DateTime LockedAt { get; set; } = DateTime.Now;
}

/// <summary>
/// Q-19：防误删锁台账。存在数据目录的 locks.bin 里，用数据密钥加密；
/// 命令行（无密钥）产生的锁先写入 locks.pending，主程序解锁后并入台账。
/// </summary>
internal static class LockLedger
{
    public static string FilePath => System.IO.Path.Combine(AppPaths.Root, "locks.bin");
    public static string PendingPath => System.IO.Path.Combine(AppPaths.Root, "locks.pending");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public static List<LockEntry> Load(byte[] encKey, byte[] macKey)
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<LockEntry>();
            var raw = Crypto.DecryptBytes(Store.ReadAllBytesWithRetry(FilePath), encKey, macKey);
            var list = JsonSerializer.Deserialize<List<LockEntry>>(raw, Opts) ?? new List<LockEntry>();
            return list.Where(e => IsValid(e)).ToList();
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "ledger-read-fail|" + ex.GetType().Name);
            return new List<LockEntry>();
        }
    }

    public static void Save(List<LockEntry> entries, byte[] encKey, byte[] macKey)
    {
        AppPaths.EnsureRoot();
        var raw = JsonSerializer.SerializeToUtf8Bytes(entries, Opts);
        Store.WriteAtomic(FilePath, Crypto.EncryptBytes(raw, encKey, macKey));
    }

    private static bool IsValid(LockEntry e) =>
        e != null && !string.IsNullOrWhiteSpace(e.Path) && System.IO.Path.IsPathFullyQualified(e.Path);

    /// <summary>命令行进程没有数据密钥：只记一条待并入的变更，下次主程序解锁时处理。</summary>
    public static void QueuePending(string path, bool locked)
    {
        try
        {
            AppPaths.EnsureRoot();
            string line = (locked ? "lock\t" : "unlock\t") + path;
            File.AppendAllText(PendingPath, line + Environment.NewLine, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "pending-write-fail|" + ex.GetType().Name);
        }
    }

    /// <summary>读取并清空 pending；返回 (路径, 是否加锁)。读失败时保留文件下次再试。</summary>
    public static List<(string Path, bool Locked)> TakePending()
    {
        var list = new List<(string, bool)>();
        try
        {
            if (!File.Exists(PendingPath)) return list;
            foreach (string raw in File.ReadAllLines(PendingPath, Encoding.UTF8))
            {
                int tab = raw.IndexOf('\t');
                if (tab <= 0) continue;
                string kind = raw[..tab];
                string path = raw[(tab + 1)..].Trim();
                if (path.Length == 0 || !System.IO.Path.IsPathFullyQualified(path)) continue;
                list.Add((path, kind == "lock"));
            }
            File.Delete(PendingPath);
        }
        catch (Exception ex)
        {
            Audit.Log("lock", "pending-read-fail|" + ex.GetType().Name);
        }
        return list;
    }

    public static string Describe(LockEntry e)
    {
        string age = e.LockedAt == default ? "时间未知" : "锁于 " + e.LockedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        return (e.IsDirectory ? "文件夹" : "文件") + "｜" + age;
    }
}
