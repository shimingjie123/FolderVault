using System.Text.Json;

namespace FolderVault;

/// <summary>单个待搬容器（A-11）。</summary>
internal sealed class MoveEntry
{
    public string Id { get; set; } = "";
    /// <summary>原文件路径（回到"每个磁盘一个"的默认布局时，用它决定去哪个盘）。</summary>
    public string OriginalPath { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public long Size { get; set; }
    /// <summary>索引里没有对应记录的容器（孤儿），搬完只保留文件，不改索引。</summary>
    public bool Orphan { get; set; }
    /// <summary>已经从 From 搬到 To（或已改名）；崩溃续跑据此判断。</summary>
    public bool Done { get; set; }
    /// <summary>只在同卷改名时为真：回滚只需改回名字。</summary>
    public bool Renamed { get; set; }
}

/// <summary>
/// A-11：迁移"保险箱根目录"的中途状态。
/// 与隐藏/恢复的 <see cref="RecoveryRecord"/> 分开存（<c>journal/move.plan</c>），
/// 因为它描述的是"一批容器 + 两个目录"，塞进单条记录会让那套严格校验失效。
/// </summary>
internal sealed class MovePlan
{
    public int Version { get; set; } = 1;
    public string Phase { get; set; } = MoveJournal.PhasePlanned;
    public string OldRoot { get; set; } = "";
    public string NewRoot { get; set; } = "";
    public string NewRootSerial { get; set; } = "";
    public List<MoveEntry> Items { get; set; } = new();
    public int OwnerPid { get; set; }
    public long OwnerStartTicks { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

internal static class MoveJournal
{
    public const string PhasePlanned = "planned";
    public const string PhaseCopying = "copying";
    public const string PhaseCopied = "copied";
    public const string PhaseReindexed = "reindexed";
    public const string PhaseDeletePending = "delete-pending";
    public const string PhaseConflict = "conflict";

    private static readonly string[] Phases =
    {
        PhasePlanned, PhaseCopying, PhaseCopied, PhaseReindexed, PhaseDeletePending, PhaseConflict
    };

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    /// <summary>刻意不用 .bin：它不属于"单条 hide/restore 日志"，不该被那套加载与隔离逻辑当成损坏记录。</summary>
    public static string FilePath => Path.Combine(AppPaths.JournalDir, "move.plan");

    public static bool Exists
    {
        get
        {
            try { return File.Exists(FilePath); }
            catch (Exception) { return false; }
        }
    }

    public static void Save(MovePlan plan, byte[] encKey, byte[] macKey)
    {
        if (!IsValid(plan, out string error))
            throw new InvalidOperationException("迁移日志字段非法：" + error);
        plan.OwnerPid = Environment.ProcessId;
        plan.OwnerStartTicks = Store.CurrentProcessStartTicks();
        plan.UpdatedAt = DateTime.Now;

        AppPaths.EnsureRoot();
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(plan, Opts);
        Store.WriteAtomic(FilePath, Crypto.EncryptBytes(json, encKey, macKey));
    }

    /// <summary>读取；不存在或无法解析返回 null（无法解析时由调用方决定是否隔离）。</summary>
    public static MovePlan? Load(byte[] encKey, byte[] macKey)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            byte[] raw = Crypto.DecryptBytes(Store.ReadAllBytesWithRetry(FilePath), encKey, macKey);
            var plan = JsonSerializer.Deserialize<MovePlan>(raw, Opts);
            if (plan == null) return null;
            if (!IsValid(plan, out _)) return null;
            return plan;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool Clear()
    {
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把读不出内容的迁移日志改名隔离，避免它永久挡住后续迁移。</summary>
    public static bool Quarantine()
    {
        try
        {
            if (!File.Exists(FilePath)) return true;
            string target = FilePath + ".quarantined-" +
                            DateTime.Now.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            File.Move(FilePath, target);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsLive(MovePlan plan) =>
        plan.OwnerPid != Environment.ProcessId && Store.IsProcessAlive(plan.OwnerPid, plan.OwnerStartTicks);

    private static bool IsValid(MovePlan plan, out string error)
    {
        error = "";
        if (plan.Version != 1) { error = "版本不支持"; return false; }
        if (!Phases.Contains(plan.Phase)) { error = "阶段未知"; return false; }
        // NewRoot 为空表示"回到默认逐卷布局"，此时每个条目各自落在原路径所在磁盘
        bool toDefault = plan.NewRoot.Length == 0;
        if (!toDefault && !Path.IsPathFullyQualified(plan.NewRoot)) { error = "新根目录不是绝对路径"; return false; }
        if (plan.OldRoot.Length > 0 && !Path.IsPathFullyQualified(plan.OldRoot))
        {
            error = "旧根目录不是绝对路径";
            return false;
        }
        if (plan.Items.Count > 100_000) { error = "条目过多"; return false; }

        string newRoot = toDefault ? "" : Path.GetFullPath(plan.NewRoot);
        foreach (var e in plan.Items)
        {
            if (!Path.IsPathFullyQualified(e.From) || !Path.IsPathFullyQualified(e.To))
            {
                error = "容器路径不是绝对路径";
                return false;
            }
            if (!string.Equals(Path.GetFileName(e.From), Path.GetFileName(e.To), StringComparison.OrdinalIgnoreCase))
            {
                error = "搬移前后文件名不一致";
                return false;
            }
            if (!toDefault && !Path.GetFullPath(e.To).StartsWith(newRoot, StringComparison.OrdinalIgnoreCase))
            {
                error = "目标路径不在新根目录下";
                return false;
            }
            if (e.Orphan) continue;
            if (!Guid.TryParseExact(e.Id, "N", out _) ||
                !string.Equals(Path.GetFileName(e.From), e.Id + ".fv", StringComparison.OrdinalIgnoreCase))
            {
                error = "容器与记录 ID 不匹配";
                return false;
            }
        }
        return true;
    }
}