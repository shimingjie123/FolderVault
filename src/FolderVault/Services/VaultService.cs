using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderVault;

internal sealed class HideResult
{
    public string Path { get; init; } = "";
    public bool Ok { get; init; }
    /// <summary>取消已完成回滚后返回 true，供调用方显式按取消反馈（不与普通失败混淆）。</summary>
    public bool Cancelled { get; init; }
    public string Message { get; init; } = "";
    public List<string> Warnings { get; init; } = new();
}

internal sealed class RestoreResult
{
    public string Path { get; init; } = "";
    public List<string> Warnings { get; init; } = new();
}

/// <summary>保险箱目录权限加固结果（Q-01）。</summary>
internal sealed class HardenReport
{
    /// <summary>本次真正收紧了权限的目录/容器说明。</summary>
    public List<string> Hardened { get; } = new();
    /// <summary>尝试收紧但失败的说明（多见于他人的保险箱目录或被安全软件拦截）。</summary>
    public List<string> Failed { get; } = new();
    public bool HasWork => Hardened.Count > 0 || Failed.Count > 0;
}

/// <summary>Q-06：清理失效登记的预览（只读，不改任何数据）。</summary>
internal sealed class DiscardPlan
{
    /// <summary>所在磁盘在线、容器文件确实已不存在：可以安全移除。</summary>
    public List<string> SafeToRemove { get; } = new();
    /// <summary>所在磁盘当前离线：默认保留，只有用户明确确认才移除。</summary>
    public List<string> OfflineBlocked { get; } = new();
    /// <summary>曾用过保险箱、当前离线的卷。</summary>
    public List<string> OfflineVolumes { get; } = new();
    public bool HasOffline => OfflineBlocked.Count > 0 || OfflineVolumes.Count > 0;
    public bool HasSafe => SafeToRemove.Count > 0;
    public bool HasWork => HasSafe || HasOffline;
}

/// <summary>Q-06：被清理掉的登记，用于撤销。</summary>
internal sealed class DiscardedRecord
{
    public VaultItem? Item { get; set; }
    public ProtectedEntry? Ledger { get; set; }
    public string? Volume { get; set; }
    public DateTime At { get; set; }
}

/// <summary>
/// Q-13：操作前的磁盘空间预检。
/// 写到最后才报"磁盘空间不足"会浪费大量时间并留下临时文件，所以提前拒绝。
/// 读不到卷空间信息时不阻断（宁可让真实写入去报错，也不误拒）。
/// </summary>
internal static class SpaceGuard
{
    /// <summary>除数据本身外还要预留的余量（索引、日志、目录项、文件系统开销）。</summary>
    public const long OverheadBytes = 64L * 1024 * 1024;

    /// <summary>隐藏/原地加密：容器与源同卷，源要等提交后才删除，所以需要额外一份容器空间。</summary>
    public static long RequiredForContainer(long sourceSize) =>
        sourceSize + sourceSize / 50 + OverheadBytes;

    /// <summary>恢复：需要一份明文空间（容器长度是明文长度的上界）。</summary>
    public static long RequiredForRestore(long containerSize) =>
        containerSize + containerSize / 20 + OverheadBytes;

    /// <summary>打开：Q-14 起目录改为流式解压，不再额外落 data.tar，只需约 1 倍空间。</summary>
    public static long RequiredForOpen(long containerSize, bool isDirectory) =>
        containerSize + containerSize / 20 + OverheadBytes;

    public static void Ensure(string pathOnVolume, long neededBytes, string what)
    {
        if (neededBytes <= 0) return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(pathOnVolume));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;

            long free = drive.AvailableFreeSpace;
            if (free >= neededBytes) return;

            throw new IOException(
                "磁盘空间不足：" + what + "大约需要 " + HumanSize(neededBytes) + "，" +
                root + " 只剩 " + HumanSize(free) + "。请先清理空间（或换一个磁盘）后再试。");
        }
        catch (IOException) { throw; }
        catch (Exception) { /* 读不到空间信息时不阻断 */ }
    }

    public static string HumanSize(long bytes)
    {
        double v = bytes;
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return (i == 0
            ? v.ToString("0", CultureInfo.InvariantCulture)
            : v.ToString("0.0", CultureInfo.InvariantCulture)) + " " + units[i];
    }
}

internal sealed class RecoveryReport
{
    public int Recovered { get; set; }
    public int Conflicts { get; set; }
    public List<string> Messages { get; } = new();
    public List<string> Corrupt { get; } = new();
    /// <summary>Q-09：应该删掉却删不掉的恢复日志（路径 + 原因）。</summary>
    public List<string> Uncleaned { get; } = new();
    public bool AnyActivity =>
        Recovered > 0 || Conflicts > 0 || Corrupt.Count > 0 || Uncleaned.Count > 0;

    public void RecoveredOne(string message)
    {
        Recovered++;
        Messages.Add(message);
    }

    public void AddConflict(string message)
    {
        Conflicts++;
        Messages.Add(message);
    }

    public void AddUnclean(string message) => Uncleaned.Add(message);
}

/// <summary>Q-15：从恢复副本导入配置的结果。</summary>
internal sealed class ImportConfigResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    /// <summary>导入前自动备份的原配置路径（导入失败时为空）。</summary>
    public string BackupPath { get; init; } = "";
    public int VerifiedContainers { get; init; }
}

internal sealed class RebuildResult{
    public int Scanned { get; set; }
    public int Added { get; set; }
    public int Skipped { get; set; }
    public int Corrupt { get; set; }
    /// <summary>台账里存在、但当前找不到的 .fvlock 数量。</summary>
    public int MissingProtected { get; set; }
    /// <summary>A-04：属于其他 Windows 账户、已跳过的容器数量（不是损坏，不要把用户吓一跳）。</summary>
    public int Foreign { get; set; }
    public bool Persisted { get; set; } = true;
    /// <summary>扫描中无法枚举（权限/IO）的目录数；>0 时禁止把结果当全量落盘。</summary>
    public int UnreadableDirectories { get; set; }
    /// <summary>同 ID 旧路径失效、已修正为唯一核实新位置的记录数。</summary>
    public int PathCorrected { get; set; }
    /// <summary>同 ID 存在多个候选位置、未擅自修正而交人工选择的记录数。</summary>
    public int AmbiguousPaths { get; set; }
    /// <summary>Q05：扫描时因占用/权限等暂时读不到的容器数（不是确认损坏），&gt;0 时扫描不完整。</summary>
    public int TemporarilyUnavailable { get; set; }
    /// <summary>Q05：已知但当前找不到的文件数（离线或缺失），&gt;0 时不能宣告完整重建。</summary>
    public int OfflineKnownItems { get; set; }
    /// <summary>Q05：扫描结果不完整（仅预览，未落盘、未清除缺失标记）。</summary>
    public bool Incomplete { get; set; }
    /// <summary>Q06：同 ID 多处副本内容完全一致，已按确定优先级选址并报告的数量。</summary>
    public int ConfirmedDuplicates { get; set; }
    /// <summary>Q06：同 ID 多处副本内容不一致，保留全部文件待人工选择。</summary>
    public List<string> AmbiguousIds { get; set; } = new();
    /// <summary>U1：重建的真实结果状态（界面与健康修复统一据此判断，不再把预览/冲突/写入失败说成已完成）。</summary>
    public RebuildOutcome Outcome { get; set; } = RebuildOutcome.Committed;
}

/// <summary>U1：一次重建/修复尝试的五种真实结局。</summary>
internal enum RebuildOutcome
{
    /// <summary>扫描完整、结果已写入磁盘索引（可能含被跳过/损坏/冲突条目 → 部分完成）。</summary>
    Committed,
    /// <summary>扫描不完整，只生成预览：未写入索引、未清除缺失/损坏标记。</summary>
    Preview,
    /// <summary>存在需人工处理的冲突（多位置不一致副本、并发修改或基线不可读）：未写入。</summary>
    Conflict,
    /// <summary>扫描与合并完成但写盘失败：磁盘索引保持原样。</summary>
    WriteFailed
}

internal sealed partial class VaultService : IVaultService
{
#if FOLDERVAULT_TESTHOOK
    /// <summary>测试钩子：隐藏流程校验源快照之前调用（参数为暂存路径）。</summary>
    public static Action<string>? BeforeSourceVerify = null;
    /// <summary>测试钩子：索引首次提交之后、删除暂存之前调用（参数为暂存路径）。</summary>
    public static Action<string>? AfterIndexCommit = null;
    /// <summary>测试钩子：恢复到最终目标之前调用（参数为计划目标路径）。</summary>
    public static Action<string>? BeforeCommitMove = null;
    /// <summary>S3 回归：Persist 已宣告本地写入（_mutationSeq 递增）但尚未拿到索引锁时的同步点。</summary>
    public static Action? PersistMutationStarted = null;
    /// <summary>T1 回归：临时副本指纹已核对、删除前（索引锁外）的同步点；参数为待删目录。</summary>
    public static Action<string>? TempWorkspacePreDeleteHook = null;
#endif

    public byte[] EncKey { get; private set; }
    public byte[] MacKey { get; private set; }

    /// <summary>索引条目（服务内部用可写视图；对外通过 <see cref="IVaultService.Items"/> 只读暴露）。</summary>
    public List<VaultItem> Items { get; }

    /// <summary>A-06：UI 只能拿到只读视图，避免界面绕过服务层直接改索引。</summary>
    IReadOnlyList<VaultItem> IVaultService.Items => Items;

    public bool IndexDamaged { get; private set; }
    public bool IndexUnreadable { get; private set; }
    public bool IndexRestoredFromBackup { get; private set; }
    public bool IndexMissing { get; private set; }
    public bool IndexRepairFailed { get; private set; }
    public int IndexReconciled { get; private set; }
    public bool ConfigRestoredFromBackup { get; private set; }
    /// <summary>当前配置是否设置了密保问题（可选找回方式）。</summary>
    public bool SecurityQuestionsConfigured { get; private set; }
    /// <summary>轮换清单（rotate.json）清理失败：旧密码仍可能从残留清单恢复新密钥。</summary>
    public bool RotationManifestCleanupFailed { get; private set; }
    /// <summary>本次解锁的 KDF 参数升级失败；旧参数仍可用，下次解锁会自动重试。</summary>
    public bool KdfUpgradeFailed { get; private set; }
    /// <summary>Q-03：加密的文件登记表（.fvlock 台账）无法解开；此时不能当成“没有登记”。</summary>
    public bool LedgerDamaged { get; private set; }
    /// <summary>Q-03：本次解锁把旧版明文台账迁移成了加密台账。</summary>
    public bool LedgerMigrated { get; private set; }
    public string ConfigId { get; private set; } = "";

    /// <summary>台账条数（供 UI / 健康检查使用，不暴露路径）。</summary>
    public int LedgerCount
    {
        get
        {
            try { return LoadConfigWithLedger().ProtectedContainers.Count; }
            catch (Exception) { return -1; }
        }
    }

    /// <summary>台账快照（含路径）；只给本机 UI / 健康检查用，不进日志。</summary>
    public List<ProtectedEntry> LedgerSnapshot()
    {
        var cfg = LoadConfigWithLedger();
        return cfg.ProtectedContainers
            .Select(x => new ProtectedEntry { Id = x.Id, Path = x.Path })
            .ToList();
    }

    private VaultConfig LoadConfigWithLedger()
    {
        var cfg = Store.LoadConfig(out _)
                  ?? throw new InvalidOperationException("配置文件已丢失，无法读取文件登记表。");
        if (!TryOpenLedger(cfg, out bool _)) 
            throw new InvalidOperationException(
                "加密的文件登记表无法解开（配置可能被替换，或数据密钥不匹配）。" +
                "为免改密时漏掉 .fvlock，已暂停需要登记表的操作。");
        return cfg;
    }

    private bool TryOpenLedger(VaultConfig cfg, out bool migrated) =>
        TryOpenLedgerCore(cfg, EncKey, MacKey, out migrated);

    private static bool TryOpenLedgerCore(VaultConfig cfg, byte[] encKey, byte[] macKey, out bool migrated)
    {
        migrated = false;
        cfg.ProtectedContainers ??= new List<ProtectedEntry>();

        if (cfg.LedgerMigrationPending)
        {
            // 旧版明文：条目已在 ReadConfig 里校验并装入内存，这里只负责加密写回
            try
            {
                cfg.ProtectedLedger = Store.SealLedger(cfg.ProtectedContainers, encKey, macKey);
                cfg.LegacyProtectedContainers = null;
                cfg.LedgerMigrationPending = false;
                migrated = true;
            }
            catch (Exception)
            {
                // 迁移失败：保持旧字段不动，下次再试；绝不清空台账
            }
            return true;
        }

        if (string.IsNullOrEmpty(cfg.ProtectedLedger)) return true;

        try
        {
            cfg.ProtectedContainers = Store.OpenLedger(cfg.ProtectedLedger, encKey, macKey);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Q-03：写配置的唯一出口——先把台账加密，再落盘。</summary>
    private void SaveConfigSealed(VaultConfig cfg)
    {
        cfg.ProtectedLedger = Store.SealLedger(cfg.ProtectedContainers, EncKey, MacKey);
        cfg.LegacyProtectedContainers = null;
        cfg.LedgerMigrationPending = false;
        Store.SaveConfig(cfg);
    }

    private static void SaveConfigSealed(VaultConfig cfg, byte[] encKey, byte[] macKey)
    {
        cfg.ProtectedLedger = Store.SealLedger(cfg.ProtectedContainers, encKey, macKey);
        cfg.LegacyProtectedContainers = null;
        cfg.LedgerMigrationPending = false;
        Store.SaveConfig(cfg);
    }

    private bool _forceIndexRewrite;
    private bool _forgotten;
    private string _sessionVaultRoot = "";
    private readonly Dictionary<string, VaultItem> _dirty = new();
    private readonly HashSet<string> _removed = new();
    /// <summary>S3：本地写入开始即递增；刷新快照携带捕获时的序号，写入开始后旧快照一律失效。</summary>
    private long _mutationSeq;
    /// <summary>S2/S3：本会话最近一次成功应用或写入的最大索引代际（-1=未知）；旧代际快照不得回退覆盖。</summary>
    private long _appliedIndexGeneration = -1;

    private VaultService(byte[] encKey, byte[] macKey, List<VaultItem> items)
    {
        EncKey = encKey;
        MacKey = macKey;
        Items = items;
    }

}
