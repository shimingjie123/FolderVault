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
    /// <summary>纯内容哈希（文件）；用于恢复收尾核对目标。</summary>
    public string PayloadSha256 { get; set; } = "";
    /// <summary>目录清单哈希；用于恢复收尾核对目标。</summary>
    public string ManifestHash { get; set; } = "";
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

    /// <summary>清理失败但还没处理掉的日志（路径 → 描述）。Q-09：必须能被看见、重试。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ClearFailures =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Q-09：返回是否真正删除。失败不再静默，进待处理队列并写审计。</summary>
    public static bool Clear(RecoveryRecord rec)
    {
        string path = PathFor(rec);
        try
        {
            if (!File.Exists(path))
            {
                ClearFailures.TryRemove(path, out _);
                return true;
            }
            File.Delete(path);
            ClearFailures.TryRemove(path, out _);
            return true;
        }
        catch (Exception ex)
        {
            // 文件被占用/权限不足时，日志会一直挡住后续改密与恢复；
            // 记录失败原因，启动报告与健康检查据此提示，而不是假装完成。
            ClearFailures[path] = rec.Kind + "/" + rec.Id + "｜" + ex.GetType().Name +
                                  "：" + ex.Message;
            Audit.Log("journal", "clear-failed|" + rec.Kind + "|" + rec.Id + "|" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>取走“清理失败”的日志清单（启动报告展示用），取走后队列清空。</summary>
    public static List<(string Path, string Reason)> TakeClearFailures()
    {
        var list = new List<(string, string)>();
        foreach (var kv in ClearFailures.ToArray())
            if (ClearFailures.TryRemove(kv.Key, out var reason))
                list.Add((kv.Key, reason));
        return list;
    }

    /// <summary>Q-09：重试删除这些日志；返回仍然删不掉的路径。</summary>
    public static List<(string Path, string Reason)> RetryClearFailures(IEnumerable<string> paths)
    {
        var still = new List<(string, string)>();
        foreach (var path in paths)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                ClearFailures.TryRemove(path, out _);
            }
            catch (Exception ex)
            {
                string reason = ex.GetType().Name + "：" + ex.Message;
                ClearFailures[path] = reason;
                Audit.Log("journal", "retry-clear-failed|" + Path.GetFileName(path) + "|" + ex.GetType().Name);
                still.Add((path, reason));
            }
        }
        return still;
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

    /// <summary>
    /// 把剩余无法自动处理的日志改名隔离（不再参与 HasJournalFiles / LoadAll）。
    /// 文件仍在原目录，供人工核对；活动进程持有的日志跳过。
    /// </summary>
    /// <summary>隔离旧版明文 journal.json；它同样会阻塞 HasJournalFiles。</summary>
    public static int QuarantineLegacy()
    {
        string legacy = Path.Combine(AppPaths.Root, "journal.json");
        if (!File.Exists(legacy)) return 0;
        try
        {
            string stamp = DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            string target = legacy + ".quarantined-" + stamp;
            int n = 1;
            while (File.Exists(target))
                target = legacy + ".quarantined-" + stamp + "-" + n++;
            File.Move(legacy, target);
            return 1;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static int QuarantineAll(byte[] encKey, byte[] macKey, out int skippedLive)
    {
        skippedLive = 0;
        int count = 0;
        if (!Directory.Exists(AppPaths.JournalDir)) return 0;

        foreach (var file in Directory.EnumerateFiles(AppPaths.JournalDir, "*.bin").ToList())
        {
            try
            {
                RecoveryRecord? rec = null;
                try { rec = ReadRecord(file, encKey, macKey); }
                catch (Exception) { rec = null; }

                // 本进程自己持有的记录不是“活动操作”，隔离工具必须能处理它。
                if (rec != null && rec.OwnerPid != Environment.ProcessId && IsOwnerAlive(rec))
                {
                    skippedLive++;
                    continue;
                }

                string stamp = DateTime.Now.ToString("yyyyMMddHHmmss",
                    System.Globalization.CultureInfo.InvariantCulture);
                string target = file + ".quarantined-" + stamp;
                int n = 1;
                while (File.Exists(target))
                    target = file + ".quarantined-" + stamp + "-" + n++;
                File.Move(file, target);
                count++;
            }
            catch (Exception)
            {
                // 单个文件隔离失败不阻塞其余日志
            }
        }
        return count;
    }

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
        if (!Store.IsValidHash(rec.PayloadSha256)) return false;
        if (!Store.IsValidHash(rec.ManifestHash)) return false;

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

        // 直接恢复一个被复制/改名后的 .fvlock 时，容器不必仍在“原路径 + .fvlock”；
        // 但隐藏/删除日志仍必须满足严格绑定，避免日志被挪用到任意文件。
        if (rec.Kind == KindRestore && rec.Protected)
        {
            if (!rec.Container.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("恢复日志中的容器不是 .fvlock 文件。");
            return;
        }

        if (rec.Protected)
        {
            if (!rec.Container.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFullPath(rec.Container),
                    Path.GetFullPath(rec.Original + ".fvlock"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("日志中的容器路径与操作 ID 不匹配。");
            return;
        }

        if (!string.Equals(Path.GetFileName(rec.Container), rec.Id + ".fv", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("日志中的容器路径与操作 ID 不匹配。");

        // A-04：容器可能在新布局（按账户）目录，也可能是 2.5.0 遗留的旧共用目录，两者都接受
        string? parent = Path.GetDirectoryName(Path.GetFullPath(rec.Container));
        bool inVaultDir = false;
        foreach (var dir in AppPaths.VaultDirsFor(rec.Original))
        {
            if (string.Equals(parent, Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase))
            {
                inVaultDir = true;
                break;
            }
        }
        if (!inVaultDir)
            throw new InvalidOperationException("日志中的容器路径与操作 ID 不匹配。");
    }
}
