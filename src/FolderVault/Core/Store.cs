using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderVault;

internal sealed class VaultItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTime HiddenAt { get; set; }
    public string ContainerPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    /// <summary>纯内容（不含元数据帧）的 SHA256；用于恢复崩溃收尾时核对文件目标。</summary>
    public string PayloadSha256 { get; set; } = "";
    /// <summary>目录清单哈希；用于恢复崩溃收尾时核对目录目标。</summary>
    public string ManifestHash { get; set; } = "";
    /// <summary>原位密码保护：容器是同目录下的“原名.fvlock”，而不是隐藏到 .fvaulthide。</summary>
    public bool Protected { get; set; }
    /// <summary>已提交但尚未删除干净的暂存路径；启动时重试清理。</summary>
    public string PendingPath { get; set; } = "";
    /// <summary>Q-17：用户备注（明文存索引，用于搜索与辨认；不要写密码）。</summary>
    public string Note { get; set; } = "";
}

/// <summary>
/// 受保护的 .fvlock 容器台账；随 config.json 保存。
/// 它的寿命与“解锁密钥”一致：即使 index.bin 丢失，改密时仍能发现这些容器。
/// </summary>
internal sealed class ProtectedEntry
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
}

internal sealed class VaultConfig
{
    public int Version { get; set; } = 4;
    public string Salt { get; set; } = "";
    /// <summary>被主密码派生的 KEK 包裹的随机数据密钥（64 字节：32 加密 + 32 MAC）。</summary>
    public string WrappedKey { get; set; } = "";
    /// <summary>派生 KEK 的迭代次数；v3 配置没有该字段，按 150000 处理。</summary>
    public int KdfIterations { get; set; } = Crypto.DefaultIterations;
    /// <summary>配置代际标识；改密后变化，用于让其他已解锁实例停止用旧密钥写数据。</summary>
    public string ConfigId { get; set; } = "";
    /// <summary>曾存放过保险箱容器的卷根（如 C:\）。改密前用它检查离线卷，避免未入索引的容器被漏掉。</summary>
    public List<string> KnownVolumes { get; set; } = new();

    // ---------- A-11：自定义保险箱根目录 ----------
    /// <summary>
    /// 用户指定的保险箱根目录；空表示沿用默认的"每卷一个 .fvaulthide-u-&lt;账户键&gt;"。
    /// 容器仍放在它下面的 <c>.fvaulthide-u-&lt;账户键&gt;</c> 子目录里。
    /// </summary>
    public string VaultRoot { get; set; } = "";

    /// <summary>曾经用过的根目录（迁移过的旧位置）。只用于扩大扫描/改密范围，不参与"有效位置"判断。</summary>
    public List<string> VaultRoots { get; set; } = new();

    /// <summary>根目录所在卷的序列号（8 位十六进制）；用于识别"盘符漂移"，读不到时为空。</summary>
    public string VaultRootSerial { get; set; } = "";

    /// <summary>
    /// Q-03：受保护的 .fvlock 台账，Base64（内部是用数据密钥加密的 JSON 数组）。
    /// 配置文件本身不再出现任何 .fvlock 明文路径。
    /// </summary>
    public string ProtectedLedger { get; set; } = "";

    /// <summary>旧版明文台账：只用于读兼容，解锁后立即迁移进 <see cref="ProtectedLedger"/> 并清空。</summary>
    [JsonPropertyName("ProtectedContainers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ProtectedEntry>? LegacyProtectedContainers { get; set; }

    /// <summary>内存中的台账；不参与序列化。解锁后由 <see cref="ProtectedLedger"/> 解密填充。</summary>
    [JsonIgnore]
    public List<ProtectedEntry> ProtectedContainers { get; set; } = new();

    /// <summary>读到旧版明文台账，需要加密迁移。</summary>
    [JsonIgnore]
    public bool LedgerMigrationPending { get; set; }

    // ---------- 密保问题（可选找回方式） ----------
    /// <summary>密保答案 KDF 的盐；空表示未设置密保问题。</summary>
    public string QaSalt { get; set; } = "";
    public int QaKdfIterations { get; set; }
    /// <summary>用户选择的 3 个问题 ID，顺序参与答案派生。</summary>
    public List<int> QaQuestionIds { get; set; } = new();
    /// <summary>随机恢复秘密，由密保答案派生的 KEK 包裹。</summary>
    public string QaWrappedSecret { get; set; } = "";
    /// <summary>恢复秘密由当前数据密钥包裹；改密时用它重新包裹新数据密钥。</summary>
    public string SecretWrappedByDataKey { get; set; } = "";
    /// <summary>当前数据密钥由恢复秘密包裹；密保找回时使用。</summary>
    public string DataKeyWrappedBySecret { get; set; } = "";

    // ---------- 恢复密钥（A-03，可选找回方式，可与密保问题并存） ----------
    /// <summary>恢复密钥 KDF 的盐；空表示未设置恢复密钥。</summary>
    public string RkSalt { get; set; } = "";
    public int RkKdfIterations { get; set; }
    /// <summary>恢复秘密由恢复密钥派生的 KEK 包裹。恢复秘密与密保问题共用同一个。</summary>
    public string RkWrappedSecret { get; set; } = "";
    public DateTime RkCreatedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

internal static class AppPaths
{
    /// <summary>2.5.0 及更早版本的保险箱目录名；现在只用于读取旧容器（多账户共用时会互相看到）。</summary>
    public const string VaultDirName = ".fvaulthide";

    /// <summary>
    /// A-04：按 Windows 账户隔离的保险箱目录名。同一卷上每个账户各有自己的目录，
    /// 目录名里的账户键是 SID 的哈希，不含明文账户名。
    /// </summary>
    public static string UserVaultDirName => VaultDirName + "-u-" + SecurityUtil.CurrentUserKey;

    private const string UserVaultDirPrefix = VaultDirName + "-u-";

    /// <summary>目录名是否是本工具的保险箱目录（含 A-04 的按账户命名与 2.5.0 的旧命名）。</summary>
    public static bool IsVaultDirName(string name) =>
        name.Equals(VaultDirName, StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(UserVaultDirPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 路径本身或它的任意一级目录是否是本工具的保险箱数据目录（新旧命名都算）。
    /// 用于拒绝"把保险箱自己藏起来"以及防误删锁误伤数据目录。
    /// </summary>
    public static bool IsVaultDirectoryPath(string fullPath)
    {
        try
        {
            string full = Path.GetFullPath(fullPath);
            foreach (var part in full.Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Equals(VaultDirName, StringComparison.OrdinalIgnoreCase) ||
                    part.StartsWith(UserVaultDirPrefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch (Exception) { }
        return false;
    }

    // ---------- A-11：自定义根目录（解锁前也要能读到） ----------

    private static string _customRoot = "";
    private static List<string> _rootHistory = new();

    /// <summary>当前生效的自定义根目录；空表示默认的"每卷一个保险箱目录"。</summary>
    public static string CustomRoot => _customRoot;

    /// <summary>历史根目录（迁移过的旧位置），用于扩大扫描与改密范围。</summary>
    public static IReadOnlyList<string> RootHistory => _rootHistory;

    /// <summary>
    /// 设置自定义根目录。传空表示回到默认布局。
    /// 只做字符串规范化，合法性由 <see cref="VaultRootPolicy"/> 判定——这里抛异常会让程序读不到自己的数据。
    /// </summary>
    public static void SetCustomRoot(string? root, IEnumerable<string>? history = null)
    {
        _customRoot = NormalizeRoot(root);
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (history != null)
        {
            foreach (var h in history)
            {
                string n = NormalizeRoot(h);
                if (n.Length > 0 && !string.Equals(n, _customRoot, StringComparison.OrdinalIgnoreCase) && seen.Add(n))
                    list.Add(n);
            }
        }
        _rootHistory = list;
    }

    /// <summary>供 <see cref="VaultRootPolicy"/> 复用的路径规范化（去引号/展开 8.3/去尾部分隔符）。</summary>
    internal static string NormalizeRootPublic(string? root) => NormalizeRoot(root);

    private static string NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return "";
        string p = root.Trim().Trim('"');
        if (p.Length == 0) return "";
        try
        {
            p = Path.GetFullPath(p);
        }
        catch (Exception) { return ""; }
        p = PathSafety.ExpandLongPath(p);
        if (p.Length > 3) p = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p;
    }

    /// <summary>从配置文件读取根目录（不校验、不解密、不抛异常）。启动早期调用。</summary>
    public static void ReloadCustomRoot()
    {
        var (root, history) = Store.ReadVaultRootQuietly();
        SetCustomRoot(root, history);
    }

    public static string Root
    {
        get
        {
            // 仅供自动化测试重定向数据目录；正式构建不含此分支，环境变量无法劫持
#if FOLDERVAULT_TESTHOOK
            // V02：测试构建禁止回退到真实用户数据目录，且数据目录必须位于已批准的隔离根内
            return TestIsolation.RequireAllowedPath(
                Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "", "数据目录(FOLDERVAULT_DATA)");
#else
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderVault");
#endif
        }
    }

    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string ConfigBackup => ConfigFile + ".bak";
    public static string IndexFile => Path.Combine(Root, "index.bin");
    public static string IndexBackup => IndexFile + ".bak";
    /// <summary>A-05：索引增量日志（追加写）；启动时与主索引合并，超阈值后压缩回主索引。</summary>
    public static string IndexWal => Path.Combine(Root, "index.wal");
    public static string JournalDir => Path.Combine(Root, "journal");
    /// <summary>Q-06：上一次"清理失效登记"的撤销清单（用数据密钥加密）。</summary>
    public static string DiscardUndoFile => Path.Combine(Root, "discarded.bin");
    /// <summary>Q-24：首次启动向导已展示过的标记（只写一次，避免每次启动都弹）。</summary>
    public static string FirstRunMarker => Path.Combine(Root, "firstrun.done");
    /// <summary>A-09：更新源地址（单行 https），存在时覆盖程序内置的默认地址。</summary>
    public static string UpdateFeedFile => Path.Combine(Root, "update-feed.txt");
    /// <summary>A-09：更新清单的验签公钥（PEM），存在时覆盖内置公钥。</summary>
    public static string UpdateKeyFile => Path.Combine(Root, "update.pub");
    public static string GlobalLockFile => Path.Combine(Root, ".lock");
    public static string IndexLockFile => Path.Combine(Root, ".index.lock");
    public static string TempRoot
    {
        get
        {
#if FOLDERVAULT_TESTHOOK
            // V02：测试构建的临时明文/保留标记必须落在已批准的隔离临时目录内（TEMP/TMP 重定向）
            return TestIsolation.RequireAllowedPath(
                Path.Combine(Path.GetTempPath(), "FolderVault"), "临时目录(TEMP/TMP)");
#else
            return Path.Combine(Path.GetTempPath(), "FolderVault");
#endif
        }
    }
    /// <summary>保留标记目录；放在 work 目录之外，避免用户的 keep-open.txt 被误当成标记。</summary>
    public static string KeepDir => Path.Combine(TempRoot, "kept");
    public static string PendingFile => Path.Combine(TempRoot, "pending.json");

    public static string VaultDirFor(string fullPath)
    {
        // A-11：用户指定了根目录时，所有容器都收在它下面的账户子目录里
        if (_customRoot.Length > 0)
            return Path.Combine(_customRoot, UserVaultDirName);
#if FOLDERVAULT_TESTHOOK
        // V02：测试构建禁止按真实源路径回落到真实磁盘根，必须显式配置隔离保险箱根
        return Path.Combine(TestVaultRootRequired(), "vault", UserVaultDirName);
#else
        string root = Path.GetPathRoot(fullPath) ?? throw new IOException("无法识别磁盘根目录。");
        return Path.Combine(root, UserVaultDirName);
#endif
    }

    /// <summary>A-04：2.5.0 及更早版本使用的共用路径；只读兼容，不再写入新容器。</summary>
    public static string LegacyVaultDirFor(string fullPath)
    {
        if (_customRoot.Length > 0)
            return Path.Combine(_customRoot, VaultDirName);
#if FOLDERVAULT_TESTHOOK
        return Path.Combine(TestVaultRootRequired(), "vault");
#else
        string root = Path.GetPathRoot(fullPath) ?? throw new IOException("无法识别磁盘根目录。");
        return Path.Combine(root, VaultDirName);
#endif
    }

#if FOLDERVAULT_TESTHOOK
    /// <summary>V02：测试构建下必须显式配置并位于隔离根内的测试保险箱根。</summary>
    private static string TestVaultRootRequired() =>
        TestIsolation.RequireAllowedPath(
            Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT") ?? "", "测试保险箱根(FOLDERVAULT_VAULTROOT)");
#endif

    /// <summary>
    /// 可能与某个源路径相关的保险箱目录：自定义根（若配置）、本卷新布局、本卷旧共用目录。
    /// 判断"容器是不是放在合法位置"时使用，迁移前后都要成立。
    /// </summary>
    public static IEnumerable<string> VaultDirsFor(string fullPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_customRoot.Length > 0)
        {
            string customUser = Path.Combine(_customRoot, UserVaultDirName);
            if (seen.Add(customUser)) yield return customUser;
            string customLegacy = Path.Combine(_customRoot, VaultDirName);
            if (seen.Add(customLegacy)) yield return customLegacy;
        }

        foreach (var dir in new[] { VolumeVaultDirFor(fullPath), VolumeLegacyVaultDirFor(fullPath) })
        {
            if (seen.Add(dir)) yield return dir;
        }
    }

    /// <summary>A-11：某路径所在磁盘的"默认"保险箱目录（回到默认布局时按它归位）。</summary>
    public static string DefaultVaultDirFor(string fullPath) => VolumeVaultDirFor(fullPath);

    private static string VolumeVaultDirFor(string fullPath)
    {
#if FOLDERVAULT_TESTHOOK
        return Path.Combine(TestVaultRootRequired(), "vault", UserVaultDirName);
#else
        string root = Path.GetPathRoot(fullPath) ?? throw new IOException("无法识别磁盘根目录。");
        return Path.Combine(root, UserVaultDirName);
#endif
    }

    private static string VolumeLegacyVaultDirFor(string fullPath)
    {
#if FOLDERVAULT_TESTHOOK
        return Path.Combine(TestVaultRootRequired(), "vault");
#else
        string root = Path.GetPathRoot(fullPath) ?? throw new IOException("无法识别磁盘根目录。");
        return Path.Combine(root, VaultDirName);
#endif
    }

    /// <summary>某个目录是否是当前账户的保险箱目录（自定义根、新布局或旧共用目录）。</summary>
    public static bool IsOwnVaultDirectory(string dir, string fullPathForVolume)
    {
        try
        {
            string full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
            return VaultDirsFor(fullPathForVolume)
                .Any(d => string.Equals(Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar),
                    full, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// A-11：给界面/CLI 文案用的一句话"文件藏哪了"。
    /// 自定义根目录下仍保留账户子目录，所以两种布局的描述对得上实际路径。
    /// </summary>
    public static string VaultLocationHint()
    {
        if (_customRoot.Length > 0)
            return "你指定的文件夹 " + Path.Combine(_customRoot, UserVaultDirName) + "（隐藏的系统目录）";
        return "磁盘上的加密存放目录 X:\\" + UserVaultDirName + "（每块磁盘一个，隐藏的系统目录）";
    }

    public static void EnsureRoot()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(JournalDir);
    }
}

internal sealed class IndexEnvelope
{
    public int V { get; set; } = 1;
    public long Generation { get; set; }
    public List<VaultItem> Items { get; set; } = new();
}

internal static class Store
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };
    // 同名文件锁在同一进程内也互斥；用线程局部记录允许同线程重入
    [ThreadStatic] private static HashSet<string>? _heldLocks;

    public static void WithIndexLock(Action action) =>
        WithIndexLock(TimeSpan.FromSeconds(15), action);

    /// <summary>UI 线程同步刷新等场景可缩短等待，避免窗口长时间无响应。</summary>
    public static void WithIndexLock(TimeSpan timeout, Action action) =>
        WithFileLock(AppPaths.IndexLockFile, timeout, action);

    /// <summary>
    /// 跨进程、跨 Windows 会话的全局操作锁（数据目录内文件锁）。
    /// 初始化、口令轮换、恢复日志处理等不能并发的动作都走这里。
    /// </summary>
    public static void WithGlobalLock(Action action) =>
        WithGlobalLock(TimeSpan.FromSeconds(30), action);

    public static void WithGlobalLock(TimeSpan timeout, Action action) =>
        WithFileLock(AppPaths.GlobalLockFile, timeout, action);

    private static void WithFileLock(string path, TimeSpan timeout, Action action)
    {
        AppPaths.EnsureRoot();
        _heldLocks ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_heldLocks.Contains(path))
        {
            action();
            return;
        }

        // 文件锁可能被同用户进程删除后重建而失效；命名互斥体作为第二道保险，
        // 保证 FolderVault 自己的多个实例始终互斥。
        Mutex? named = TryAcquireNamedLock(path, timeout);
        FileStream? fs = null;
        try
        {
            fs = AcquireFileLock(path, timeout);
            _heldLocks.Add(path);
            try
            {
                action();
            }
            finally
            {
                _heldLocks.Remove(path);
            }
        }
        finally
        {
            fs?.Dispose();
            if (named != null)
            {
                try { named.ReleaseMutex(); }
                catch (ApplicationException) { }
                named.Dispose();
            }
        }
    }

    private static FileStream AcquireFileLock(string path, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.None);
            }
            catch (Exception ex) when ((ex is IOException || ex is UnauthorizedAccessException) &&
                                        DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new IOException("另一个 FolderVault 实例正在执行耗时操作，等待操作锁超过 " +
                                      (int)timeout.TotalSeconds + " 秒。请等待其完成后再试。", ex);
            }
        }
    }

    private static Mutex? TryAcquireNamedLock(string path, TimeSpan timeout)
    {
        string key;
        try
        {
            string full = Path.GetFullPath(path).ToUpperInvariant();
            key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        }
        catch (Exception)
        {
            return null;
        }

        foreach (var prefix in new[] { @"Global\", @"Local\" })
        {
            Mutex? m = null;
            try
            {
                bool global = prefix.StartsWith(@"Global\", StringComparison.OrdinalIgnoreCase);
                string name = prefix + "FolderVault.fs." + key;
                try
                {
                    m = new Mutex(false, name,
                        new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = !global });
                }
                catch (ArgumentException)
                {
                    // 某些运行时/平台不支持命名对象选项：退回普通命名互斥体
                    m = new Mutex(false, name);
                }

                bool acquired;
                try
                {
                    acquired = m.WaitOne(timeout);
                }
                catch (AbandonedMutexException)
                {
                    // 上一个持有者崩溃，内核已把互斥体交给我们
                    acquired = true;
                }

                if (acquired) return m;

                m.Dispose();
                throw new IOException("另一个 FolderVault 实例正在执行耗时操作，等待操作锁超过 " +
                                      (int)timeout.TotalSeconds + " 秒。请等待其完成后再试。");
            }
            catch (UnauthorizedAccessException)
            {
                m?.Dispose();
                continue; // 全局命名空间不可用（会话隔离/权限），退回 Local
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                m?.Dispose();
                continue;
            }
        }

        // 命名互斥体不可用：仍由文件锁兜底，不阻断主流程
        return null;
    }

    // ---------- 配置 ----------

    /// <summary>
    /// A-11：只取"保险箱根目录"，不校验、不解密、不抛异常。
    /// 目录加固、初始化防覆盖、改密扫描都在解锁之前运行，必须能在持有密钥之前知道数据放在哪。
    /// </summary>
    public static (string Root, List<string> History) ReadVaultRootQuietly()
    {
        var history = new List<string>();
        foreach (string path in new[] { AppPaths.ConfigFile, AppPaths.ConfigBackup })
        {
            try
            {
                if (!File.Exists(path)) continue;
                string text = Encoding.UTF8.GetString(ReadAllBytesWithRetry(path)).TrimStart('\uFEFF');
                if (text.Length == 0) continue;

                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (!doc.RootElement.TryGetProperty("VaultRoot", out var rootEl) ||
                    rootEl.ValueKind != JsonValueKind.String)
                    continue;

                string root = rootEl.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("VaultRoots", out var listEl) &&
                    listEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in listEl.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String)
                            history.Add(item.GetString() ?? "");
                }
                return (root, history);
            }
            catch (Exception)
            {
                // 配置损坏/被占用时退回"默认布局"，真正的报错留给正式读取路径
            }
        }
        return ("", history);
    }

    public static VaultConfig? LoadConfig() => LoadConfig(out _);

    /// <summary>
    /// 主配置损坏时回退到同内容备份；只有两者都不可用才抛异常。
    /// </summary>
    public static VaultConfig? LoadConfig(out bool fromBackup)
    {
        fromBackup = false;
        bool primaryExists = File.Exists(AppPaths.ConfigFile);
        bool backupExists = File.Exists(AppPaths.ConfigBackup);
        Exception? primaryError = null;

        if (primaryExists)
        {
            try
            {
                return ReadConfig(AppPaths.ConfigFile);
            }
            catch (Exception ex) when (IsConfigUnreadable(ex))
            {
                // 暂时读不到（被杀软/备份软件占用、权限变更）不等于损坏。
                // 此时回退 .bak 可能拿到改密前的旧包裹密钥：正确的新密码会被判错，
                // 甚至把旧配置写回主文件。宁可明确报错让用户重试。
                throw new IOException("配置文件当前无法读取（可能被其他程序占用或权限不足）：" +
                                      ex.Message + "。请稍后重试，不要删除该文件。", ex);
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                primaryError = ex;
            }
        }

        if (backupExists)
        {
            try
            {
                var cfg = ReadConfig(AppPaths.ConfigBackup);
                fromBackup = true;
                return cfg;
            }
            catch (Exception ex) when (IsConfigUnreadable(ex))
            {
                throw new IOException("主配置不可用，且配置备份当前无法读取（可能被占用或权限不足）：" +
                                      ex.Message, ex);
            }
            catch (Exception ex) when (IsConfigError(ex))
            {
                if (primaryError != null)
                    throw new InvalidDataException(DescribeConfigError(ex) + "，且备份也无法读取。", ex);
                throw new InvalidDataException("配置文件备份已损坏，且主配置不存在。", ex);
            }
        }

        if (primaryExists)
            throw new InvalidDataException(DescribeConfigError(primaryError) + "，且没有可用备份。", primaryError);

        return null;
    }

    private static bool IsConfigError(Exception ex) =>
        ex is JsonException || ex is FormatException || ex is InvalidDataException ||
        ex is IOException || ex is CryptographicException || ex is ArgumentException ||
        ex is UnauthorizedAccessException;

    /// <summary>暂时读不到（占用/权限）与内容损坏必须分开：前者绝不能回退到可能更旧的备份。</summary>
    private static bool IsConfigUnreadable(Exception ex) =>
        ex is UnauthorizedAccessException || ex is IOException;

    private static string DescribeConfigError(Exception? ex) =>
        ex is UnauthorizedAccessException or IOException
            ? "配置文件当前无法读取（可能被占用或权限不足）"
            : "配置文件已损坏";

    /// <summary>Q-15：读取任意路径的配置（导入恢复副本用），校验规则与主配置一致。</summary>
    public static VaultConfig ReadConfigAt(string path) => ReadConfig(path);

    private static VaultConfig ReadConfig(string path)    {
        var raw = ReadAllBytesWithRetry(path);
        var cfg = JsonSerializer.Deserialize<VaultConfig>(raw, JsonOpts)
                  ?? throw new InvalidDataException("配置内容为空。");

        if (cfg.Version < 3 || cfg.Version > 4)
            throw new InvalidDataException("不支持的配置版本：" + cfg.Version);

        byte[] salt;
        try { salt = Convert.FromBase64String(cfg.Salt); }
        catch (FormatException) { throw new InvalidDataException("配置中的 Salt 不是合法 Base64。"); }
        if (salt.Length != 16) throw new InvalidDataException("配置中的 Salt 长度非法。");

        if (string.IsNullOrWhiteSpace(cfg.WrappedKey))
            throw new InvalidDataException("配置中的 WrappedKey 为空。");
        byte[] wrapped;
        try { wrapped = Convert.FromBase64String(cfg.WrappedKey); }
        catch (FormatException) { throw new InvalidDataException("配置中的 WrappedKey 不是合法 Base64。"); }
        if (wrapped.Length < Crypto.Magic.Length + 16 + 32)
            throw new InvalidDataException("配置中的 WrappedKey 长度非法。");

        if (cfg.Version < 4)
        {
            cfg.KdfIterations = Crypto.LegacyIterations;
        }
        else if (cfg.KdfIterations < 100_000 || cfg.KdfIterations > 10_000_000)
        {
            throw new InvalidDataException("配置中的 KDF 迭代次数超出允许范围。");
        }

        ValidateQaConfig(cfg);
        ValidateRkConfig(cfg);
        ValidateRecoverySecret(cfg);
        LoadLegacyLedger(cfg);
        ValidateSealedLedger(cfg);
        return cfg;
    }

    /// <summary>读到旧版明文台账时先做条目校验，并标记为待迁移。</summary>
    private static void LoadLegacyLedger(VaultConfig cfg)
    {
        var legacy = cfg.LegacyProtectedContainers;
        if (legacy == null || legacy.Count == 0)
        {
            cfg.LegacyProtectedContainers = null;
            return;
        }
        cfg.ProtectedContainers = ValidateLedgerEntries(legacy);
        cfg.LedgerMigrationPending = string.IsNullOrEmpty(cfg.ProtectedLedger);
        if (!cfg.LedgerMigrationPending)
        {
            // 已经迁移过但旧字段没清干净：以加密台账为准，旧字段丢弃
            cfg.LegacyProtectedContainers = null;
        }
    }

    private static void ValidateSealedLedger(VaultConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.ProtectedLedger)) return;
        try
        {
            byte[] raw = Convert.FromBase64String(cfg.ProtectedLedger);
            if (raw.Length < Crypto.Magic.Length + 16 + 32)
                throw new InvalidDataException("配置中的加密台账长度非法。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("配置中的加密台账不是合法 Base64。");
        }
    }

    /// <summary>台账条目必须可验证；非法条目丢弃并留审计，避免被坏配置拖垮改密。</summary>
    private static List<ProtectedEntry> ValidateLedgerEntries(List<ProtectedEntry> raw)
    {
        if (raw.Count > 100_000) raw = raw.Take(100_000).ToList();

        // 同一个 Id 可能对应多个路径（用户复制了 .fvlock）；按“Id + 路径”去重，不能只按 Id。
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<ProtectedEntry>(raw.Count);
        int dropped = 0;
        foreach (var e in raw)
        {
            if (e == null || !Guid.TryParseExact(e.Id, "N", out _) ||
                string.IsNullOrWhiteSpace(e.Path) || !Path.IsPathFullyQualified(e.Path) ||
                !e.Path.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase) ||
                !seenPaths.Add(e.Id + "|" + e.Path))
            {
                dropped++;
                continue;
            }
            valid.Add(new ProtectedEntry { Id = e.Id, Path = e.Path });
        }
        if (dropped > 0) Audit.Log("config", "dropped-protected=" + dropped);
        return valid;
    }

    /// <summary>Q-03：把台账加密成可写进配置的 Base64（调用前必须已有数据密钥）。</summary>
    public static string SealLedger(List<ProtectedEntry> entries, byte[] encKey, byte[] macKey)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(entries, JsonOpts);
        try
        {
            return Convert.ToBase64String(Crypto.EncryptBytes(json, encKey, macKey));
        }
        finally
        {
            Array.Clear(json);
        }
    }

    /// <summary>Q-03：解密台账；失败时抛异常，调用方必须当作“台账不可读”而不是“台账为空”。</summary>
    public static List<ProtectedEntry> OpenLedger(string sealedBase64, byte[] encKey, byte[] macKey)
    {
        byte[] raw = Convert.FromBase64String(sealedBase64);
        byte[] json = Crypto.DecryptBytes(raw, encKey, macKey);
        try
        {
            var list = JsonSerializer.Deserialize<List<ProtectedEntry>>(json, JsonOpts)
                       ?? new List<ProtectedEntry>();
            return ValidateLedgerEntries(list);
        }
        finally
        {
            Array.Clear(json);
        }
    }

    /// <summary>密保字段要么全空（未设置），要么必须完整且合法。</summary>
    private static void ValidateQaConfig(VaultConfig cfg)
    {
        bool any = !string.IsNullOrEmpty(cfg.QaSalt) ||
                   !string.IsNullOrEmpty(cfg.QaWrappedSecret) ||
                   (cfg.QaQuestionIds?.Count ?? 0) > 0 ||
                   cfg.QaKdfIterations != 0;
        if (!any) return;

        if (!SecurityQuestions.AreValidQuestionIds(cfg.QaQuestionIds))
            throw new InvalidDataException("配置中的密保问题选择非法。");
        if (cfg.QaKdfIterations < 100_000 || cfg.QaKdfIterations > 10_000_000)
            throw new InvalidDataException("配置中的密保问题 KDF 参数非法。");

        try
        {
            if (Convert.FromBase64String(cfg.QaSalt).Length != 16)
                throw new InvalidDataException("配置中的密保问题 Salt 长度非法。");

            if (string.IsNullOrEmpty(cfg.QaWrappedSecret) ||
                Convert.FromBase64String(cfg.QaWrappedSecret).Length < Crypto.Magic.Length + 16 + 32)
                throw new InvalidDataException("配置中的密保问题包裹数据不完整。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("配置中的密保问题数据包含非法 Base64。");
        }
    }

    /// <summary>
    /// A-03：密保问题与恢复密钥共用同一个恢复秘密，两条"数据密钥 ↔ 恢复秘密"通路是共用的；
    /// 只要设置了任意一种找回方式，这两条通路就必须存在且完整。
    /// </summary>
    private static void ValidateRecoverySecret(VaultConfig cfg)
    {
        bool need = !string.IsNullOrEmpty(cfg.QaSalt) || (cfg.QaQuestionIds?.Count ?? 0) > 0
                    || !string.IsNullOrEmpty(cfg.RkSalt);
        if (!need) return;

        try
        {
            foreach (var s in new[] { cfg.SecretWrappedByDataKey, cfg.DataKeyWrappedBySecret })
            {
                if (string.IsNullOrEmpty(s) ||
                    Convert.FromBase64String(s).Length < Crypto.Magic.Length + 16 + 32)
                    throw new InvalidDataException("配置中的找回秘密包裹数据不完整。");
            }
        }
        catch (FormatException)
        {
            throw new InvalidDataException("配置中的找回秘密数据包含非法 Base64。");
        }
    }

    /// <summary>恢复密钥字段要么全空（未设置），要么必须完整且合法。</summary>
    private static void ValidateRkConfig(VaultConfig cfg)
    {
        bool any = !string.IsNullOrEmpty(cfg.RkSalt) ||
                   !string.IsNullOrEmpty(cfg.RkWrappedSecret) ||
                   cfg.RkKdfIterations != 0;
        if (!any) return;

        if (cfg.RkKdfIterations < 100_000 || cfg.RkKdfIterations > 10_000_000)
            throw new InvalidDataException("配置中的恢复密钥 KDF 参数非法。");

        try
        {
            if (Convert.FromBase64String(cfg.RkSalt).Length != 16)
                throw new InvalidDataException("配置中的恢复密钥 Salt 长度非法。");
            if (string.IsNullOrEmpty(cfg.RkWrappedSecret) ||
                Convert.FromBase64String(cfg.RkWrappedSecret).Length < Crypto.Magic.Length + 16 + 32)
                throw new InvalidDataException("配置中的恢复密钥包裹数据不完整。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("配置中的恢复密钥数据包含非法 Base64。");
        }

        // 恢复密钥必须有一条可用的"数据密钥 ↔ 恢复秘密"通路，否则设置等于没设
        if (string.IsNullOrEmpty(cfg.SecretWrappedByDataKey) ||
            string.IsNullOrEmpty(cfg.DataKeyWrappedBySecret))
            throw new InvalidDataException("配置中的恢复密钥缺少数据密钥包裹记录。");
    }

    /// <summary>改密、KDF 升级、密保/恢复密钥重置等重建配置对象时必须完整继承的位置字段。</summary>
    public static void CopyLocationFields(VaultConfig source, VaultConfig target)
    {
        target.VaultRoot = source.VaultRoot ?? "";
        target.VaultRootSerial = source.VaultRootSerial ?? "";
        target.VaultRoots = (source.VaultRoots ?? new List<string>()).ToList();
    }

    public static void SaveConfig(VaultConfig cfg)
    {
        AppPaths.EnsureRoot();

        // Q-03：配置里绝不允许再出现 .fvlock 明文路径。
        // 调用方必须先 SealLedger（或确认台账为空），否则宁可失败也不泄露。
        if (cfg.LegacyProtectedContainers is { Count: > 0 })
            throw new InvalidOperationException(
                "安全保护：文件登记表尚未加密，已拒绝写入配置（避免明文路径泄露）。");
        if (string.IsNullOrEmpty(cfg.ProtectedLedger) && cfg.ProtectedContainers.Count > 0)
            throw new InvalidOperationException(
                "安全保护：文件登记表尚未加密，已拒绝写入配置（避免明文路径泄露）。");

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(cfg, JsonOpts);

        // 先写同内容备份，再写主配置：任何一步失败都不会留下“备份仍是旧密钥”的状态
        WriteAtomic(AppPaths.ConfigBackup, bytes);
        WriteAtomic(AppPaths.ConfigFile, bytes);

        // 落盘成功后再让运行时路径跟着配置走（失败时保持旧值，避免"配置没写进去但路径变了"）
        AppPaths.SetCustomRoot(cfg.VaultRoot, cfg.VaultRoots);
    }

    /// <summary>备份是否存在且与当前有效配置一致；不一致时应在解锁后重写备份。</summary>
    public static bool ConfigBackupMatches(VaultConfig cfg, byte[] encKey, byte[] macKey)
    {
        try
        {
            var backup = ReadConfig(AppPaths.ConfigBackup);
            // R06/R05：不假设调用方已事先把加密台账解到 cfg.ProtectedContainers；主、备分别按自身格式取真实条目列表。
            var mainEntries = !string.IsNullOrEmpty(cfg.ProtectedLedger)
                ? OpenLedger(cfg.ProtectedLedger, encKey, macKey)
                : (cfg.LegacyProtectedContainers ?? cfg.ProtectedContainers ?? new List<ProtectedEntry>());
            var backupEntries = !string.IsNullOrEmpty(backup.ProtectedLedger)
                ? OpenLedger(backup.ProtectedLedger, encKey, macKey)
                : (backup.LegacyProtectedContainers ?? backup.ProtectedContainers ?? new List<ProtectedEntry>());
            bool ledgerSame = SameProtectedEntries(backupEntries, mainEntries);

            return backup.Version == cfg.Version &&
                   backup.KdfIterations == cfg.KdfIterations &&
                   string.Equals(backup.Salt, cfg.Salt, StringComparison.Ordinal) &&
                   string.Equals(backup.WrappedKey, cfg.WrappedKey, StringComparison.Ordinal) &&
                   string.Equals(backup.ConfigId, cfg.ConfigId, StringComparison.Ordinal) &&
                   string.Equals(backup.QaSalt, cfg.QaSalt, StringComparison.Ordinal) &&
                   backup.QaKdfIterations == cfg.QaKdfIterations &&
                   SameIds(backup.QaQuestionIds, cfg.QaQuestionIds) &&
                   string.Equals(backup.QaWrappedSecret, cfg.QaWrappedSecret, StringComparison.Ordinal) &&
                   string.Equals(backup.RkSalt, cfg.RkSalt, StringComparison.Ordinal) &&
                   backup.RkKdfIterations == cfg.RkKdfIterations &&
                   string.Equals(backup.RkWrappedSecret, cfg.RkWrappedSecret, StringComparison.Ordinal) &&
                   string.Equals(backup.SecretWrappedByDataKey, cfg.SecretWrappedByDataKey,
                       StringComparison.Ordinal) &&
                   string.Equals(backup.DataKeyWrappedBySecret, cfg.DataKeyWrappedBySecret,
                       StringComparison.Ordinal) &&
                   string.Equals(NormalizePathForCompare(backup.VaultRoot), NormalizePathForCompare(cfg.VaultRoot),
                       StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(backup.VaultRootSerial ?? "", cfg.VaultRootSerial ?? "",
                       StringComparison.OrdinalIgnoreCase) &&
                   SamePathSet(backup.VaultRoots, cfg.VaultRoots) &&
                   SamePathSet(backup.KnownVolumes, cfg.KnownVolumes) &&
                   ledgerSame;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string NormalizePathForCompare(string? path) =>
        string.IsNullOrWhiteSpace(path) ? "" : AppPaths.NormalizeRootPublic(path);

    private static bool SamePathSet(IEnumerable<string>? a, IEnumerable<string>? b)
    {
        var sa = new HashSet<string>((a ?? Array.Empty<string>())
            .Select(NormalizePathForCompare).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
        var sb = new HashSet<string>((b ?? Array.Empty<string>())
            .Select(NormalizePathForCompare).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);
        return sa.SetEquals(sb);
    }

    private static bool SameIds(List<int>? a, List<int>? b)
    {
        if (a == null || b == null) return a == b;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static bool SameProtectedEntries(List<ProtectedEntry>? a, List<ProtectedEntry>? b)
    {
        a ??= new List<ProtectedEntry>();
        b ??= new List<ProtectedEntry>();
        if (a.Count != b.Count) return false;
        var setA = new HashSet<string>(a.Select(x => x.Id + "|" + x.Path), StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(b.Select(x => x.Id + "|" + x.Path), StringComparer.OrdinalIgnoreCase);
        return setA.SetEquals(setB);
    }

    // ---------- 索引（A-05：明文头 + 加密 payload + 追加式 WAL） ----------

    // 文件布局：magic(4) + version(2) + generation(8) + itemCount(4) + payloadLength(4) + headerMac(32) + payload
    // 头部明文且受 MAC 保护：判断"哪个索引更新"和分配新代际都不必解密 payload。
    private static readonly byte[] IndexMagic = { (byte)'F', (byte)'V', (byte)'X', (byte)'5' };
    private static readonly byte[] WalMagic = { (byte)'F', (byte)'V', (byte)'W', (byte)'5' };
    private const int IndexFormatVersion = 1;
    private const int HeaderFixedSize = 4 + 2 + 8 + 4 + 4 + 32;
    private const int MaxPayloadBytes = 64 * 1024 * 1024;
    private const int WalCompactRecords = 64;
    private const int WalCompactBytes = 512 * 1024;
    private const int WalCompactDeltaBytes = 128 * 1024;

    private sealed class IndexHeader
    {
        public long Generation;
        public int ItemCount;
        public int PayloadLength;
    }

    /// <summary>WAL 记录：一代增量（新增/更新 + 删除）。</summary>
    private sealed class WalEnvelope
    {
        public int V { get; set; } = 1;
        public long Generation { get; set; }
        public List<VaultItem> Upserts { get; set; } = new();
        public List<string> Removes { get; set; } = new();
    }

    private sealed class IndexDelta
    {
        public List<VaultItem> Upserts { get; } = new();
        public List<string> Removes { get; } = new();
        public int Count => Upserts.Count + Removes.Count;
    }

    public static List<VaultItem> LoadIndex(byte[] encKey, byte[] macKey) =>
        LoadIndex(encKey, macKey, out _);

    /// <summary>Q-16：读取某个索引文件的代际；新格式只读 54 字节头，读不到返回 -1。</summary>
    public static long ReadIndexGeneration(string path, byte[] encKey, byte[] macKey)
    {
        try
        {
            long generation;
            if (TryReadHeader(path, macKey, out var header)) generation = header!.Generation;
            else generation = ReadLegacyIndex(path, encKey, macKey).Generation;

            // 主索引的代际要算上 WAL：增量记录的代际比快照头更新
            if (string.Equals(path, AppPaths.IndexFile, StringComparison.OrdinalIgnoreCase))
                generation = Math.Max(generation, PeekWalLastGeneration(macKey));
            return generation;
        }
        catch (Exception) { return -1; }
    }

    /// <summary>
    /// S2/S3：当前磁盘有效索引代际（主备头部代际取较新者，再与 WAL 末条代际取最大；旧格式读不到头时为 -1）。
    /// 只读 54 字节头与 WAL 尾，成本低，可用于刷新应用前的"是否仍是最新"核对与提交后记录本会话已应用代际。
    /// </summary>
    public static long ReadEffectiveIndexGeneration(byte[] encKey, byte[] macKey)
    {
        try
        {
            long g;
            if (TryReadHeader(AppPaths.IndexFile, macKey, out var hm)) g = hm!.Generation;
            else if (!File.Exists(AppPaths.IndexFile) && File.Exists(AppPaths.IndexBackup)) g = -1;
            else g = ReadLegacyIndex(AppPaths.IndexFile, encKey, macKey).Generation;

            long gb = PeekGeneration(AppPaths.IndexBackup, macKey);
            if (gb > g) g = gb;
            long gw = PeekWalLastGeneration(macKey);
            if (gw > g) g = gw;
            return g;
        }
        catch (Exception) { return -1; }
    }

    /// <summary>A-05：只读明文头（含头 MAC 校验），不触碰 payload。测试与健康检查用。</summary>
    public static bool TryReadIndexHeader(string path, byte[] macKey, out long generation, out int itemCount,
        out int payloadLength)
    {
        generation = -1;
        itemCount = 0;
        payloadLength = 0;
        try
        {
            if (!TryReadHeader(path, macKey, out var header)) return false;
            generation = header!.Generation;
            itemCount = header.ItemCount;
            payloadLength = header.PayloadLength;
            return true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// 读取主索引与备份，取代际较新的一个；主索引损坏时自动回退。
    /// 只有“备份实际读取成功”后才置 usedBackup。读出的状态再叠加 WAL 增量。
    /// </summary>
    public static List<VaultItem> LoadIndex(byte[] encKey, byte[] macKey, out bool usedBackup) =>
        LoadIndexState(encKey, macKey, out usedBackup).Items;

    internal sealed class WalReplayInfo
    {
        public long LastGeneration { get; set; }
        public long TotalBytes { get; set; }
        public long ValidPrefixBytes { get; set; }
        public int RecordCount { get; set; }
        public bool HasPartialTail { get; set; }
        public bool Corrupt { get; set; }
        public string CorruptReason { get; set; } = "";
    }

    internal sealed class IndexLoadState
    {
        public List<VaultItem> Items { get; set; } = new();
        public long BaseGeneration { get; set; }
        public WalReplayInfo Wal { get; set; } = new();
    }

    internal static IndexLoadState LoadIndexState(byte[] encKey, byte[] macKey) =>
        LoadIndexState(encKey, macKey, out _);

    internal static IndexLoadState LoadIndexState(byte[] encKey, byte[] macKey, out bool usedBackup)
    {
        var (env, used) = LoadBaseIndex(encKey, macKey);
        usedBackup = used;
        var wal = ReplayWalStrict(env.Generation, env.Items, encKey, macKey, out var merged);
        return new IndexLoadState { Items = merged, BaseGeneration = env.Generation, Wal = wal };
    }

    private static (IndexEnvelope Env, bool UsedBackup) LoadBaseIndex(byte[] encKey, byte[] macKey)
    {
        bool hasMain = File.Exists(AppPaths.IndexFile);
        bool hasBackup = File.Exists(AppPaths.IndexBackup);
        if (!hasMain && !hasBackup)
            return (new IndexEnvelope(), false);

        long gMain = PeekGeneration(AppPaths.IndexFile, macKey);
        long gBackup = PeekGeneration(AppPaths.IndexBackup, macKey);

        // 两个头都读得出来：只解密较新的那个（A-05 的主要收益）
        if (hasMain && hasBackup && gMain >= 0 && gBackup >= 0)
        {
            var first = gBackup > gMain ? AppPaths.IndexBackup : AppPaths.IndexFile;
            var second = string.Equals(first, AppPaths.IndexFile, StringComparison.OrdinalIgnoreCase)
                ? AppPaths.IndexBackup
                : AppPaths.IndexFile;
            Exception? firstError = null;
            try
            {
                var env = ReadIndex(first, encKey, macKey);
                return (env, first == AppPaths.IndexBackup);
            }
            catch (Exception ex) when (IsIndexError(ex)) { firstError = ex; }

            try
            {
                var env = ReadIndex(second, encKey, macKey);
                return (env, second == AppPaths.IndexBackup);
            }
            catch (Exception ex) when (IsIndexError(ex))
            {
                throw FailIndexLoad(firstError, ex);
            }
        }

        // 头部不可读（旧格式、损坏、密钥不符）时退回原逻辑：逐个解密后比代际
        IndexEnvelope? primary = null;
        IndexEnvelope? backup = null;
        Exception? primaryError = null;
        Exception? backupError = null;

        if (hasMain)
        {
            try { primary = ReadIndex(AppPaths.IndexFile, encKey, macKey); }
            catch (Exception ex) when (IsIndexError(ex)) { primaryError = ex; }
        }

        if (hasBackup)
        {
            try { backup = ReadIndex(AppPaths.IndexBackup, encKey, macKey); }
            catch (Exception ex) when (IsIndexError(ex)) { backupError = ex; }
        }

        if (primary == null && backup == null)
        {
            // 竞争窗口里文件被删掉：按"没有索引"处理，交给上层走重建
            if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
                return (new IndexEnvelope(), false);
            throw FailIndexLoad(primaryError, backupError);
        }

        var chosen = primary!;
        bool usedBackup = false;
        if (backup != null && (primary == null || backup.Generation > primary.Generation))
        {
            chosen = backup;
            usedBackup = true;
        }

        return (chosen, usedBackup);
    }

    private static Exception FailIndexLoad(Exception? first, Exception? second)
    {
        var cause = first ?? second;
        // 只有"读到内容但认证/解析失败"才算损坏；纯权限/占用故障应转成可重试的不可读状态
        bool permanent = IsPermanentIndexError(first) || IsPermanentIndexError(second);
        if (!permanent && cause is UnauthorizedAccessException or IOException)
            return new UnauthorizedAccessException("索引文件当前无法读取（权限不足或被占用）。", cause);

        return new CryptographicException("索引文件已损坏，且没有可用备份。", cause);
    }

    private static bool IsIndexError(Exception ex) =>
        ex is CryptographicException || ex is JsonException || ex is IOException ||
        ex is InvalidDataException || ex is FormatException || ex is UnauthorizedAccessException ||
        ex is ArgumentException;

    private static bool IsPermanentIndexError(Exception? ex) =>
        ex is CryptographicException || ex is JsonException || ex is InvalidDataException ||
        ex is FormatException || ex is ArgumentException;

    /// <summary>只读头拿代际；读不出（旧格式/损坏/密钥不符）返回 -1。</summary>
    private static long PeekGeneration(string path, byte[] macKey)
    {
        try { return TryReadHeader(path, macKey, out var header) ? header!.Generation : -1; }
        catch (Exception) { return -1; }
    }

    private static bool TryReadHeader(string path, byte[] macKey, out IndexHeader? header)
    {
        header = null;
        if (!File.Exists(path)) return false;

        byte[] buf = new byte[HeaderFixedSize];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Length < HeaderFixedSize) return false;
            int read = 0;
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) return false;
                read += n;
            }
        }

        if (!buf.AsSpan(0, 4).SequenceEqual(IndexMagic)) return false;

        int version = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(4, 2));
        if (version != IndexFormatVersion)
            throw new InvalidDataException("索引格式版本不受支持。");

        long generation = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(6, 8));
        int itemCount = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(14, 4));
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(18, 4));
        if (payloadLength <= 0 || payloadLength > MaxPayloadBytes || itemCount < 0)
            throw new InvalidDataException("索引头部长度非法。");

        var mac = HMACSHA256.HashData(macKey, buf.AsSpan(0, 22));
        if (!CryptographicOperations.FixedTimeEquals(mac, buf.AsSpan(22, 32)))
            throw new CryptographicException("索引头校验失败（密钥已变更或文件损坏）。");

        header = new IndexHeader
        {
            Generation = generation,
            ItemCount = itemCount,
            PayloadLength = payloadLength
        };
        return true;
    }

    private static IndexEnvelope ReadIndex(string path, byte[] encKey, byte[] macKey)
    {
        if (!TryReadHeader(path, macKey, out var header))
            return ReadLegacyIndex(path, encKey, macKey);

        byte[] all = ReadAllBytesWithRetry(path);
        if (all.Length < HeaderFixedSize + header!.PayloadLength)
            throw new InvalidDataException("索引文件被截断。");

        byte[] container = all.AsSpan(HeaderFixedSize, header.PayloadLength).ToArray();
        byte[] raw = Crypto.DecryptBytes(container, encKey, macKey);
        return new IndexEnvelope
        {
            Generation = header.Generation,
            Items = ParseItemsPayload(raw, header.ItemCount)
        };
    }

    private static List<VaultItem> ParseItemsPayload(byte[] raw, int expectedCount)
    {
        List<VaultItem> items;
        try
        {
            items = JsonSerializer.Deserialize<List<VaultItem>>(raw, JsonOpts)
                    ?? throw new InvalidDataException("索引内容为空。");
        }
        catch (JsonException)
        {
            var env = JsonSerializer.Deserialize<IndexEnvelope>(raw, JsonOpts)
                      ?? throw new InvalidDataException("索引内容为空。");
            items = env.Items ?? new List<VaultItem>();
        }

        var valid = SanitizeItems(items);
        if (expectedCount > 0 && expectedCount != valid.Count)
            Audit.Log("index", "count-mismatch=" + expectedCount + "/" + valid.Count);
        return valid;
    }

    /// <summary>2.6.0 及更早的格式：整个文件就是一个加密容器。</summary>
    private static IndexEnvelope ReadLegacyIndex(string path, byte[] encKey, byte[] macKey)
    {
        var raw = Crypto.DecryptBytes(ReadAllBytesWithRetry(path), encKey, macKey);
        IndexEnvelope env;
        try
        {
            env = JsonSerializer.Deserialize<IndexEnvelope>(raw, JsonOpts)
                  ?? throw new InvalidDataException("索引内容为空。");
        }
        catch (JsonException)
        {
            // 兼容 v2.1 及更早的裸数组格式
            var legacy = JsonSerializer.Deserialize<List<VaultItem>>(raw, JsonOpts)
                         ?? throw new InvalidDataException("索引内容为空。");
            env = new IndexEnvelope { Generation = 0, Items = legacy };
        }

        env.Items = SanitizeItems(env.Items ?? new List<VaultItem>());
        return env;
    }

    private static List<VaultItem> SanitizeItems(List<VaultItem> items)
    {
        int before = items.Count;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<VaultItem>(items.Count);
        foreach (var item in items)
        {
            if (item == null) continue;
            if (!IsValidItem(item)) continue;
            if (!seen.Add(item.Id)) continue;
            valid.Add(item);
        }
        int dropped = before - valid.Count;
        if (dropped > 0) Audit.Log("index", "dropped=" + dropped);
        return valid;
    }

    private static bool IsValidItem(VaultItem x)
    {
        if (!Guid.TryParseExact(x.Id, "N", out _)) return false;
        if (string.IsNullOrWhiteSpace(x.Name)) return false;
        if (string.IsNullOrWhiteSpace(x.OriginalPath) || !Path.IsPathFullyQualified(x.OriginalPath)) return false;
        if (string.IsNullOrWhiteSpace(x.ContainerPath) || !Path.IsPathFullyQualified(x.ContainerPath)) return false;
        if (x.Size < 0) return false;
        if (!IsValidHash(x.Sha256)) return false;
        if (!IsValidHash(x.PayloadSha256)) return false;
        if (!IsValidHash(x.ManifestHash)) return false;

        if (!string.IsNullOrEmpty(x.PendingPath))
        {
            if (!Path.IsPathFullyQualified(x.PendingPath)) return false;
            string expectedName = "~fv~" + x.Id + ".pending";
            if (!string.Equals(Path.GetFileName(x.PendingPath), expectedName, StringComparison.OrdinalIgnoreCase))
                return false;
            string? pendingParent = Path.GetDirectoryName(x.PendingPath);
            string? originalParent = Path.GetDirectoryName(x.OriginalPath);
            if (!string.Equals(pendingParent, originalParent, StringComparison.OrdinalIgnoreCase)) return false;
        }

        return true;
    }

    public static bool IsValidHash(string? s)
    {
        if (string.IsNullOrEmpty(s)) return true;
        try
        {
            return Convert.FromBase64String(s).Length == 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// 保存索引（A-05）。内容变化较小且 WAL 没超阈值时只追加一条增量记录，
    /// 否则写全量快照（明文头 + 加密 payload）并压缩/删除 WAL。
    /// </summary>
    public static void SaveIndex(List<VaultItem> items, byte[] encKey, byte[] macKey) =>
        SaveIndex(items, null, encKey, macKey);

    /// <summary>
    /// Q-22：调用方（Persist）已经在同一把索引锁内读过磁盘状态时，可以把那份列表传进来，
    /// 省掉保存路径里重复的一次 "解密 + JSON 解析 + WAL 回放"（5000 条约 26 ms）。
    /// knownBase 必须是当前磁盘+WAL 的完整状态，且与本次保存处于同一把索引锁内。
    /// </summary>
    public static void SaveIndex(List<VaultItem> items, List<VaultItem>? knownBase, byte[] encKey, byte[] macKey) =>
        SaveIndexInternal(items, knownBase, null, encKey, macKey);

#if FOLDERVAULT_TESTHOOK
    internal static Func<bool>? IndexSaveFaultHook = null;
#endif

    internal static void SaveIndexWithState(List<VaultItem> items, IndexLoadState state, byte[] encKey, byte[] macKey) =>
        SaveIndexInternal(items, state.Items, state, encKey, macKey);

    private static void SaveIndexInternal(List<VaultItem> items, List<VaultItem>? knownBase,
        IndexLoadState? knownState, byte[] encKey, byte[] macKey)
    {
        AppPaths.EnsureRoot();
        bool haveBaseFile = File.Exists(AppPaths.IndexFile) || File.Exists(AppPaths.IndexBackup);

        IndexLoadState state;
        if (knownState != null)
        {
            state = knownState;
        }
        else if (knownBase != null)
        {
            // 调用方保证 knownBase 已在同一把索引锁内通过 LoadIndex 读出；此处再读一次轻量头信息以识别残尾
            state = new IndexLoadState
            {
                Items = knownBase,
                BaseGeneration = PeekGeneration(AppPaths.IndexFile, macKey),
                Wal = InspectWalTail(macKey)
            };
        }
        else
        {
            // I02：已有索引但基线读不出时绝不退化为全量重写覆盖；只有首次初始化（无任何索引文件）允许从零创建。
            if (haveBaseFile)
            {
                try { state = LoadIndexState(encKey, macKey, out _); }
                catch (Exception ex)
                {
                    Audit.Log("index", "save-base-unreadable|" + ex.GetType().Name);
                    throw new IOException("索引或增量日志当前无法完整读取，已拒绝写入以免丢失已提交的增量。请关闭占用程序并重试。", ex);
                }
            }
            else
            {
                WriteSnapshot(items, 1, encKey, macKey);
                TryDeleteWal();
                return;
            }
        }

        if (state.Wal.Corrupt)
            throw new InvalidDataException("索引增量日志存在中段损坏（" + state.Wal.CorruptReason + "），已暂停写入以免覆盖有效记录。请先备份并使用「从容器重建索引」。");
#if FOLDERVAULT_TESTHOOK
        if (IndexSaveFaultHook != null && IndexSaveFaultHook())
            throw new IOException("模拟索引写入失败（故障注入）");
#endif

        bool usedBackup = state.BaseGeneration >= 0 &&
                          PeekGeneration(AppPaths.IndexFile, macKey) < state.BaseGeneration;
        bool backupHealthy = PeekGeneration(AppPaths.IndexBackup, macKey) >= 0;
        long generation = Math.Max(state.BaseGeneration, Math.Max(state.Wal.LastGeneration, PeekMaxGeneration(macKey))) + 1;
        var merged = new List<VaultItem>(state.Items);
        var delta = BuildDelta(merged, items);
        int deltaBytes = EstimateDeltaBytes(delta);

        // I01：有残尾时绝不把新记录接在残尾之后；改为把有效前缀+本次变更写成完整主备快照，成功后再轮换旧 WAL。
        bool deltaFits = !state.Wal.HasPartialTail &&
                         delta.Count > 0 &&
                         delta.Upserts.Count * 2 <= Math.Max(1, items.Count) &&
                         deltaBytes <= WalCompactDeltaBytes &&
                         state.Wal.RecordCount + 1 < WalCompactRecords &&
                         state.Wal.TotalBytes + deltaBytes + HeaderFixedSize < WalCompactBytes;

        if (deltaFits && !usedBackup && haveBaseFile && backupHealthy)
        {
            try
            {
                AppendWal(BuildWalRecord(delta, generation, encKey, macKey));
                return;
            }
            catch (Exception ex)
            {
                // 追加失败（如占用）改走快照；快照也失败则异常原样抛出，绝不吞掉
                Audit.Log("index", "wal-append-fail|" + ex.GetType().Name);
            }
        }

        WriteSnapshot(items, generation, encKey, macKey);
        if (state.Wal.HasPartialTail) ArchiveTornWal();
        else TryDeleteWal();
    }

    /// <summary>
    /// 强制写全量快照（主索引 + 同内容备份）并清掉 WAL。
    /// 解锁、健康检查修复、改密后都走这里，保证主备双副本始终同代际。
    /// </summary>
    public static void SaveIndexSnapshot(List<VaultItem> items, byte[] encKey, byte[] macKey)
    {
#if FOLDERVAULT_TESTHOOK
        // 与 SaveIndexInternal 一致：测试构建的写故障注入同样覆盖“整份快照”保存路径
        if (IndexSaveFaultHook != null && IndexSaveFaultHook())
            throw new IOException("模拟索引写入失败（故障注入）");
#endif
        AppPaths.EnsureRoot();
        long generation = PeekMaxGeneration(macKey) + 1;
        WriteSnapshot(items, generation, encKey, macKey);
        TryDeleteWal();
    }

    private static void WriteSnapshot(List<VaultItem> items, long generation, byte[] encKey, byte[] macKey)    {
        byte[] file = BuildIndexFile(items, generation, items.Count, encKey, macKey);

        // 先写主索引，再写同内容备份；备份失败时删除旧备份，避免回退到过期记录
        WriteAtomic(AppPaths.IndexFile, file);
        try
        {
            WriteAtomic(AppPaths.IndexBackup, file);
        }
        catch (Exception ex)
        {
            Audit.Log("index", "backup-fail|" + ex.GetType().Name);
            try { File.Delete(AppPaths.IndexBackup); } catch (Exception) { }
        }
    }

    private static byte[] BuildIndexFile(List<VaultItem> items, long generation, int itemCount,
        byte[] encKey, byte[] macKey)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(items, JsonOpts);
        byte[] payload = Crypto.EncryptBytes(plain, encKey, macKey);
        byte[] file = new byte[HeaderFixedSize + payload.Length];

        IndexMagic.CopyTo(file, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(4, 2), IndexFormatVersion);
        BinaryPrimitives.WriteInt64LittleEndian(file.AsSpan(6, 8), generation);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(14, 4), itemCount);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(18, 4), payload.Length);
        HMACSHA256.HashData(macKey, file.AsSpan(0, 22)).CopyTo(file, 22);
        payload.CopyTo(file, HeaderFixedSize);
        return file;
    }

    private static byte[] BuildWalRecord(IndexDelta delta, long generation, byte[] encKey, byte[] macKey)
    {
        var envelope = new WalEnvelope
        {
            Generation = generation,
            Upserts = delta.Upserts,
            Removes = delta.Removes
        };
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOpts);
        byte[] payload = Crypto.EncryptBytes(plain, encKey, macKey);
        byte[] record = new byte[HeaderFixedSize + payload.Length];

        WalMagic.CopyTo(record, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4, 2), IndexFormatVersion);
        BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(6, 8), generation);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(14, 4), delta.Count);
        BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(18, 4), payload.Length);
        HMACSHA256.HashData(macKey, record.AsSpan(0, 22)).CopyTo(record, 22);
        payload.CopyTo(record, HeaderFixedSize);
        return record;
    }

    private static void AppendWal(byte[] record)
    {
        using var fs = new FileStream(AppPaths.IndexWal, FileMode.Append, FileAccess.Write, FileShare.None,
            4096, FileOptions.WriteThrough);
        fs.Write(record, 0, record.Length);
        fs.Flush(true);
    }

    /// <summary>
    /// 严格回放 WAL：
    /// - 文件读取异常（权限/独占占用）直接抛出，绝不退回旧快照冒充完整状态；
    /// - 尾部不足一个完整头、或声明长度超出文件末尾，视为可辨识的断电残尾（HasPartialTail=true），只回放有效前缀；
    /// - 完整长度内的魔数/版本/MAC/解密失败视为中段损坏（Corrupt=true），读端可返回已认证前缀供查看，写端拒绝继续。
    /// </summary>
    private static WalReplayInfo ReplayWalStrict(long baseGeneration, List<VaultItem> baseItems,
        byte[] encKey, byte[] macKey, out List<VaultItem> merged)
    {
        var info = new WalReplayInfo { LastGeneration = baseGeneration };
        if (!File.Exists(AppPaths.IndexWal))
        {
            merged = new List<VaultItem>(baseItems);
            return info;
        }

        byte[] all;
        try { all = ReadAllBytesWithRetry(AppPaths.IndexWal); }
        catch (Exception ex)
        {
            Audit.Log("index", "wal-read-fail|" + ex.GetType().Name);
            throw new UnauthorizedAccessException("索引增量日志（index.wal）当前无法读取，已暂停以旧快照继续。请关闭占用程序后重试。", ex);
        }

        info.TotalBytes = all.Length;
        var map = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in baseItems) map[item.Id] = item;

        int pos = 0;
        while (pos < all.Length)
        {
            int remaining = all.Length - pos;
            if (remaining < HeaderFixedSize)
            {
                info.HasPartialTail = true; // 半条头/尾部零散字节
                break;
            }

            var span = all.AsSpan(pos);
            if (!span[..4].SequenceEqual(WalMagic))
            {
                info.Corrupt = true;
                info.CorruptReason = "偏移 " + pos + " 魔数不符";
                break;
            }

            int version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
            long generation = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(6, 8));
            int count = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(14, 4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
            if (version != IndexFormatVersion || count < 0 || length <= 0 || length > MaxPayloadBytes)
            {
                // 尾部头部字段尚未写全（全是 0 或半更新）按残尾；其它非法值按损坏
                if (span.Slice(0, HeaderFixedSize).IndexOfAnyExcept((byte)0) < 0)
                    info.HasPartialTail = true;
                else { info.Corrupt = true; info.CorruptReason = "偏移 " + pos + " 头字段非法"; }
                break;
            }

            if (pos + HeaderFixedSize + (long)length > all.Length)
            {
                info.HasPartialTail = true; // 正文写一半断电
                break;
            }

            var mac = HMACSHA256.HashData(macKey, span[..22]);
            if (!CryptographicOperations.FixedTimeEquals(mac, span.Slice(22, 32)))
            {
                info.Corrupt = true;
                info.CorruptReason = "偏移 " + pos + " 头 MAC 失败";
                break;
            }

            WalEnvelope? record;
            try
            {
                byte[] plain = Crypto.DecryptBytes(span.Slice(HeaderFixedSize, length).ToArray(), encKey, macKey);
                record = JsonSerializer.Deserialize<WalEnvelope>(plain, JsonOpts);
            }
            catch (Exception)
            {
                info.Corrupt = true;
                info.CorruptReason = "偏移 " + pos + " 增量解密失败";
                break;
            }

            if (record == null)
            {
                info.Corrupt = true;
                info.CorruptReason = "偏移 " + pos + " 增量为空";
                break;
            }

            if (record.Generation > info.LastGeneration)
            {
                foreach (var id in record.Removes) map.Remove(id);
                foreach (var item in record.Upserts)
                {
                    if (!IsValidItem(item)) continue;
                    map[item.Id] = item;
                }
                info.LastGeneration = record.Generation;
            }

            pos += HeaderFixedSize + length;
            info.ValidPrefixBytes = pos;
            info.RecordCount++;
        }

        if (info.HasPartialTail || info.Corrupt)
            Audit.Log("index", (info.HasPartialTail ? "wal-tail-partial-at=" : "wal-corrupt-stop-at=") + pos);
        merged = map.Values.OrderBy(x => x.HiddenAt).ToList();
        return info;
    }

    /// <summary>不解密 payload 的轻量 WAL 检查，供持有已回放基线的调用方识别残尾与末尾代际。</summary>
    private static WalReplayInfo InspectWalTail(byte[] macKey)
    {
        var info = new WalReplayInfo();
        if (!File.Exists(AppPaths.IndexWal)) return info;
        byte[] all;
        try { all = ReadAllBytesWithRetry(AppPaths.IndexWal); }
        catch (Exception ex) { throw new UnauthorizedAccessException("无法读取 index.wal 尾部状态。", ex); }
        info.TotalBytes = all.Length;
        int pos = 0;
        while (pos < all.Length)
        {
            if (all.Length - pos < HeaderFixedSize) { info.HasPartialTail = true; break; }
            var span = all.AsSpan(pos);
            if (!span[..4].SequenceEqual(WalMagic)) { info.Corrupt = true; info.CorruptReason = "魔数不符"; break; }
            int version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
            long gen = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(6, 8));
            int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
            if (version != IndexFormatVersion || length <= 0 || length > MaxPayloadBytes)
            {
                info.Corrupt = true; info.CorruptReason = "头字段非法"; break;
            }
            if (pos + HeaderFixedSize + (long)length > all.Length) { info.HasPartialTail = true; break; }
            var mac = HMACSHA256.HashData(macKey, span[..22]);
            if (!CryptographicOperations.FixedTimeEquals(mac, span.Slice(22, 32)))
            {
                info.Corrupt = true; info.CorruptReason = "头 MAC 失败"; break;
            }
            if (gen > info.LastGeneration) info.LastGeneration = gen;
            pos += HeaderFixedSize + length;
            info.ValidPrefixBytes = pos;
            info.RecordCount++;
        }
        return info;
    }

    /// <summary>快照已成功落盘后轮换残尾 WAL：保留一份现场副本供诊断，活跃 WAL 清空。</summary>
    private static void ArchiveTornWal()
    {
        try
        {
            if (!File.Exists(AppPaths.IndexWal)) return;
            string archive = AppPaths.IndexWal + ".torn";
            File.Move(AppPaths.IndexWal, archive, true); // 先覆盖单份旧归档，随后删除活跃 WAL
        }
        catch (Exception ex)
        {
            // 移动失败时快照已包含有效前缀与本次变更，旧记录代际低于快照会被跳过；尽力删除
            Audit.Log("index", "wal-archive-fail|" + ex.GetType().Name);
            TryDeleteWal();
        }
    }

    private static IndexDelta BuildDelta(List<VaultItem> previous, List<VaultItem> next)
    {
        var delta = new IndexDelta();
        var before = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in previous) before[item.Id] = item;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in next)
        {
            seen.Add(item.Id);
            if (!before.TryGetValue(item.Id, out var old) || !SameItem(old, item))
                delta.Upserts.Add(item);
        }

        foreach (var id in before.Keys)
            if (!seen.Contains(id)) delta.Removes.Add(id);

        return delta;
    }

    private static bool SameItem(VaultItem a, VaultItem b) =>
        a.Name == b.Name && a.OriginalPath == b.OriginalPath && a.IsDirectory == b.IsDirectory &&
        a.Size == b.Size && a.HiddenAt == b.HiddenAt && a.ContainerPath == b.ContainerPath &&
        a.Sha256 == b.Sha256 && a.PayloadSha256 == b.PayloadSha256 && a.ManifestHash == b.ManifestHash &&
        a.Protected == b.Protected && a.PendingPath == b.PendingPath && a.Note == b.Note;

    private static int EstimateDeltaBytes(IndexDelta delta)
    {
        int sum = 0;
        foreach (var item in delta.Upserts)
        {
            sum += item.Name.Length + item.OriginalPath.Length + item.ContainerPath.Length +
                   item.Note.Length + item.PendingPath.Length + 160;
            if (sum > WalCompactDeltaBytes) return sum;
        }
        foreach (var id in delta.Removes) sum += id.Length + 8;
        return sum;
    }

    /// <summary>所有已有索引/增量里的最大代际（只读头，不解密）。</summary>
    private static long PeekMaxGeneration(byte[] macKey)
    {
        long max = 0;
        foreach (var path in new[] { AppPaths.IndexFile, AppPaths.IndexBackup })
        {
            long g = PeekGeneration(path, macKey);
            if (g > max) max = g;
        }
        return Math.Max(max, PeekWalLastGeneration(macKey));
    }

    private static long PeekWalLastGeneration(byte[] macKey) => ScanWal(macKey, out _, out _).LastGeneration;

    /// <summary>WAL 里已落盘的记录数；只读头，不解密。</summary>
    public static int WalRecordCount(byte[] macKey)
    {
        ScanWal(macKey, out int records, out _);
        return records;
    }

    private static (long LastGeneration, long Bytes) ScanWal(byte[] macKey, out int recordCount, out long bytes)
    {
        recordCount = 0;
        bytes = 0;
        if (!File.Exists(AppPaths.IndexWal)) return (0, 0);

        try
        {
            byte[] all = ReadAllBytesWithRetry(AppPaths.IndexWal);
            bytes = all.Length;
            int pos = 0;
            long last = 0;
            int records = 0;
            while (pos + HeaderFixedSize <= all.Length)
            {
                var span = all.AsSpan(pos);
                if (!span[..4].SequenceEqual(WalMagic)) break;
                int version = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(4, 2));
                long generation = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(6, 8));
                int length = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(18, 4));
                if (version != IndexFormatVersion || length <= 0 || length > MaxPayloadBytes) break;
                if (pos + HeaderFixedSize + length > all.Length) break;
                var mac = HMACSHA256.HashData(macKey, span[..22]);
                if (!CryptographicOperations.FixedTimeEquals(mac, span.Slice(22, 32))) break;
                if (generation > last) last = generation;
                pos += HeaderFixedSize + length;
                records++;
            }

            recordCount = records;
            return (last, all.Length);
        }
        catch (Exception) { return (0, 0); }
    }

    private static void TryDeleteWal()
    {
        try
        {
            if (File.Exists(AppPaths.IndexWal)) File.Delete(AppPaths.IndexWal);
        }
        catch (Exception ex)
        {
            // 删不掉也不影响正确性：下次读会跳过"已包含在快照里"的旧记录
            Audit.Log("index", "wal-delete-fail|" + ex.GetType().Name);
        }
    }

    // ---------- 原子写 ----------

    /// <summary>
    /// 同卷唯一临时文件 → 写透到磁盘 → 原子替换。替换失败必须中止并保留临时文件，
    /// 绝不退化成 File.Copy 原地覆盖。
    /// </summary>
    public static void WriteAtomic(string path, byte[] bytes)
    {
        if (Directory.Exists(path))
            throw new IOException("目标路径是目录，无法原子写入：" + Path.GetFileName(path));

        string dir = Path.GetDirectoryName(path) ?? throw new IOException("目标路径无效。");
        Directory.CreateDirectory(dir);

        string tmp = Path.Combine(dir,
            "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }

            if (File.Exists(path))
                ReplaceWithRetry(tmp, path, null);
            else
                MoveWithRetry(tmp, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保留 tmp 供诊断/恢复；调用方决定如何回滚
            throw new IOException("无法安全替换文件：" + Path.GetFileName(path) + "（" + ex.Message + "）", ex);
        }
    }

    internal static void ReplaceFileWithRetry(string source, string destination) =>
        ReplaceWithRetry(source, destination, null);

    internal static void MoveFileWithRetry(string source, string destination) =>
        MoveWithRetry(source, destination);

    private static void ReplaceWithRetry(string source, string destination, string? backup)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(source, destination, backup, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10) throw;
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    private static void MoveWithRetry(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(source, destination);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10) throw;
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    internal static byte[] ReadAllBytesWithRetry(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 8) throw;
                Thread.Sleep(40 * (attempt + 1));
            }
        }
    }

    /// <summary>清理崩溃后遗留的原子写临时文件（不碰仍可能被其他进程使用的近期文件）。</summary>
    public static void CleanupStaleTempFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in new[] { AppPaths.Root, AppPaths.JournalDir, AppPaths.TempRoot })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "*.tmp", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
    }

    public static void HideFolderAttributes(string dir)
    {
        try { File.SetAttributes(dir, FileAttributes.Hidden | FileAttributes.System); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---------- 进程身份 ----------

    public static long CurrentProcessStartTicks()
    {
        try { return Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks; }
        catch (Exception) { return 0; }
    }

    public static bool IsProcessAlive(int pid, long startTicks)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            if (startTicks <= 0) return true;
            return p.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------- 容器临时文件（Q-08：写明属主，才能安全判活） ----------

    /// <summary>容器写入中的临时文件：&lt;container&gt;.part.&lt;pid&gt;.&lt;启动Ticks&gt;.&lt;rand&gt;。</summary>
    public static string NewPartPath(string container) =>
        container + ".part." +
        Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "." +
        CurrentProcessStartTicks().ToString(CultureInfo.InvariantCulture) + "." +
        Guid.NewGuid().ToString("N")[..6];

    /// <summary>解析 part 文件名里的属主；旧格式（无 pid/ticks）返回 false。</summary>
    public static bool TryParsePartOwner(string fileName, out int pid, out long startTicks)
    {
        pid = 0;
        startTicks = 0;
        int i = fileName.LastIndexOf(".part.", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;

        string[] tail = fileName[(i + ".part.".Length)..].Split('.');
        if (tail.Length < 3) return false;
        if (!int.TryParse(tail[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return false;
        if (!long.TryParse(tail[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out startTicks))
        {
            pid = 0;
            return false;
        }
        return pid > 0;
    }
}
