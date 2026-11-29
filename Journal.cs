using System.Text.Json;

namespace FolderVault;

/// <summary>隐藏/恢复/删除操作的中途状态，用于崩溃后恢复。按操作 ID 独立存放，互不覆盖。</summary>
internal sealed class RecoveryRecord
{
    public int Version { get; set; } = 2;
    /// <summary>hide / restore / delete</summary>
    public string Kind { get; set; } = Journal.KindHide;
    /// <summary>staged / encrypted / indexed / moved / recycled / delete-pending 等阶段标记。</summary>
    public string Phase { get; set; } = "";
    public string Id { get; set; } = "";
    public string Original { get; set; } = "";
    public string Pending { get; set; } = "";
    public string Container { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public bool IsDirectory { get; set; }
    /// <summary>原位密码保护：容器为“原路径.fvlock”，而不是保险箱目录内的 .fv。</summary>
    public bool Protected { get; set; }
    public long Size { get; set; }
    public DateTime HiddenAt { get; set; } = DateTime.Now;

    /// <summary>恢复操作实际落地的目标路径。</summary>
    public string Target { get; set; } = "";
    /// <summary>恢复操作用的私有工作目录。</summary>
    public string WorkDir { get; set; } = "";

    public int OwnerPid { get; set; }
    public long OwnerStartTicks { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

internal static class Journal
{
    public const string KindHide = "hide";
    public const string KindRestore = "restore";
    public const string KindDelete = "delete";

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    private static string PathFor(string kind, string id) =>
        Path.Combine(AppPaths.JournalDir, kind + "_" + id + ".bin");

    public static string PathFor(RecoveryRecord rec) => PathFor(rec.Kind, rec.Id);

    public static void Save(RecoveryRecord rec, byte[] encKey, byte[] macKey)
    {
        ValidateForWrite(rec);
        rec.Version = 2;
        rec.OwnerPid = Environment.ProcessId;
        rec.OwnerStartTicks = Store.CurrentProcessStartTicks();
        rec.UpdatedAt = DateTime.Now;

        AppPaths.EnsureRoot();
        var json = JsonSerializer.SerializeToUtf8Bytes(rec, Opts);
        Store.WriteAtomic(PathFor(rec), Crypto.EncryptBytes(json, encKey, macKey));
    }

    public static void Clear(RecoveryRecord rec)
    {
        try { File.Delete(PathFor(rec)); }
        catch (Exception) { }
    }

    public static RecoveryRecord? Load(string id, string kind, byte[] encKey, byte[] macKey)
    {
        string path = PathFor(kind, id);
        if (!File.Exists(path)) return null;
        return ReadRecord(path, encKey, macKey);
    }

    /// <summary>读取全部独立日志。坏日志不静默丢弃，通过 corrupt 列表上报。</summary>
    public static List<RecoveryRecord> LoadAll(byte[] encKey, byte[] macKey, out List<string> corrupt)
    {
        corrupt = new List<string>();
        var list = new List<RecoveryRecord>();
        try
        {
            if (!Directory.Exists(AppPaths.JournalDir)) return list;
            foreach (var file in Directory.EnumerateFiles(AppPaths.JournalDir, "*.bin"))
            {
                try
                {
                    var rec = ReadRecord(file, encKey, macKey);
                    if (rec == null) corrupt.Add(Path.GetFileName(file));
                    else list.Add(rec);
                }
                catch (Exception)
                {
                    corrupt.Add(Path.GetFileName(file));
                }
            }
        }
        catch (Exception)
        {
            corrupt.Add("journal-dir");
        }
        return list;
    }

    /// <summary>兼容 v2.1 的单个明文 journal.json；读取后由调用方决定迁移或保留。</summary>
    public static RecoveryRecord? LoadLegacy()
    {
        try
        {
            string legacy = Path.Combine(AppPaths.Root, "journal.json");
            if (!File.Exists(legacy)) return null;
            var rec = JsonSerializer.Deserialize<RecoveryRecord>(Store.ReadAllBytesWithRetry(legacy), Opts);
            if (rec == null) return null;
            rec.Kind = KindHide;
            rec.Phase = string.IsNullOrEmpty(rec.Phase) ? "staged" : rec.Phase;
            return rec;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static void DeleteLegacy()
    {
        try
        {
            string legacy = Path.Combine(AppPaths.Root, "journal.json");
            if (File.Exists(legacy)) File.Delete(legacy);
        }
        catch (Exception) { }
    }

    public static bool IsOwnerAlive(RecoveryRecord rec) =>
        Store.IsProcessAlive(rec.OwnerPid, rec.OwnerStartTicks);

    private static RecoveryRecord? ReadRecord(string path, byte[] encKey, byte[] macKey)
    {
        var raw = Crypto.DecryptBytes(Store.ReadAllBytesWithRetry(path), encKey, macKey);
        var rec = JsonSerializer.Deserialize<RecoveryRecord>(raw, Opts);
        if (rec == null) return null;
        if (!IsValid(rec, out string expectedName)) return null;
        if (!string.Equals(Path.GetFileName(path), expectedName, StringComparison.OrdinalIgnoreCase)) return null;
        return rec;
    }

    public static bool IsValid(RecoveryRecord rec, out string expectedFileName)
    {
        expectedFileName = "";
        if (rec.Kind is not (KindHide or KindRestore or KindDelete)) return false;
        if (!Guid.TryParseExact(rec.Id, "N", out _)) return false;
        if (!Path.IsPathFullyQualified(rec.Original) || !Path.IsPathFullyQualified(rec.Container)) return false;
        if (string.IsNullOrWhiteSpace(rec.Name)) return false;
        if (!Store.IsValidHash(rec.Sha256)) return false;

        expectedFileName = rec.Kind + "_" + rec.Id + ".bin";
        return true;
    }

    private static void ValidateForWrite(RecoveryRecord rec)
    {
        if (!IsValid(rec, out _)) throw new InvalidOperationException("恢复日志字段非法。");
        if (string.IsNullOrEmpty(rec.Pending) && rec.Kind == KindHide)
            throw new InvalidOperationException("隐藏日志缺少暂存路径。");
        if (!string.IsNullOrEmpty(rec.Pending))
        {
            string expectedName = "~fv~" + rec.Id + ".pending";
            if (!string.Equals(Path.GetFileName(rec.Pending), expectedName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("暂存文件名与操作 ID 不匹配。");
            if (!string.Equals(Path.GetDirectoryName(rec.Pending), Path.GetDirectoryName(rec.Original),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("暂存路径必须与原路径同目录。");
        }

        string expectedContainer = rec.Protected
            ? rec.Original + ".fvlock"
            : Path.Combine(AppPaths.VaultDirFor(rec.Original), rec.Id + ".fv");
        if (!string.Equals(Path.GetFullPath(rec.Container), Path.GetFullPath(expectedContainer),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("日志中的容器路径与操作 ID 不匹配。");
    }
}
