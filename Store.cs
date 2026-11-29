using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    /// <summary>原位密码保护：容器是同目录下的“原名.fvlock”，而不是隐藏到 .fvaulthide。</summary>
    public bool Protected { get; set; }
    /// <summary>已提交但尚未删除干净的暂存路径；启动时重试清理。</summary>
    public string PendingPath { get; set; } = "";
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

    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

internal static class AppPaths
{
    public const string VaultDirName = ".fvaulthide";

    public static string Root
    {
        get
        {
            // 仅供自动化测试重定向数据目录；正式构建不含此分支，环境变量无法劫持
#if FOLDERVAULT_TESTHOOK
            string? custom = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA");
            if (!string.IsNullOrWhiteSpace(custom)) return custom!;
#endif
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FolderVault");
        }
    }

    public static string ConfigFile => Path.Combine(Root, "config.json");
    public static string ConfigBackup => ConfigFile + ".bak";
    public static string IndexFile => Path.Combine(Root, "index.bin");
    public static string IndexBackup => IndexFile + ".bak";
    public static string JournalDir => Path.Combine(Root, "journal");
    public static string GlobalLockFile => Path.Combine(Root, ".lock");
    public static string IndexLockFile => Path.Combine(Root, ".index.lock");
    public static string TempRoot => Path.Combine(Path.GetTempPath(), "FolderVault");
    public static string PendingFile => Path.Combine(TempRoot, "pending.json");

    public static string VaultDirFor(string fullPath)
    {
#if FOLDERVAULT_TESTHOOK
        // 测试时把所有容器收进隔离目录，避免污染真实磁盘根目录
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot)) return Path.Combine(testRoot!, "vault");
#endif
        string root = Path.GetPathRoot(fullPath) ?? throw new IOException("无法识别磁盘根目录。");
        return Path.Combine(root, VaultDirName);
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

    private static VaultConfig ReadConfig(string path)
    {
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
        return cfg;
    }

    /// <summary>密保字段要么全空（未设置），要么必须完整且合法。</summary>
    private static void ValidateQaConfig(VaultConfig cfg)
    {
        bool any = !string.IsNullOrEmpty(cfg.QaSalt) ||
                   !string.IsNullOrEmpty(cfg.QaWrappedSecret) ||
                   !string.IsNullOrEmpty(cfg.SecretWrappedByDataKey) ||
                   !string.IsNullOrEmpty(cfg.DataKeyWrappedBySecret) ||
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

            foreach (var s in new[]
                     {
                         cfg.QaWrappedSecret, cfg.SecretWrappedByDataKey, cfg.DataKeyWrappedBySecret
                     })
            {
                if (string.IsNullOrEmpty(s) ||
                    Convert.FromBase64String(s).Length < Crypto.Magic.Length + 16 + 32)
                    throw new InvalidDataException("配置中的密保问题包裹数据不完整。");
            }
        }
        catch (FormatException)
        {
            throw new InvalidDataException("配置中的密保问题数据包含非法 Base64。");
        }
    }

    public static void SaveConfig(VaultConfig cfg)
    {
        AppPaths.EnsureRoot();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(cfg, JsonOpts);

        // 先写同内容备份，再写主配置：任何一步失败都不会留下“备份仍是旧密钥”的状态
        WriteAtomic(AppPaths.ConfigBackup, bytes);
        WriteAtomic(AppPaths.ConfigFile, bytes);
    }

    /// <summary>备份是否存在且与当前有效配置一致；不一致时应在解锁后重写备份。</summary>
    public static bool ConfigBackupMatches(VaultConfig cfg)
    {
        try
        {
            var backup = ReadConfig(AppPaths.ConfigBackup);
            return backup.Version == cfg.Version &&
                   backup.KdfIterations == cfg.KdfIterations &&
                   string.Equals(backup.Salt, cfg.Salt, StringComparison.Ordinal) &&
                   string.Equals(backup.WrappedKey, cfg.WrappedKey, StringComparison.Ordinal) &&
                   string.Equals(backup.ConfigId, cfg.ConfigId, StringComparison.Ordinal) &&
                   string.Equals(backup.QaSalt, cfg.QaSalt, StringComparison.Ordinal) &&
                   backup.QaKdfIterations == cfg.QaKdfIterations &&
                   SameIds(backup.QaQuestionIds, cfg.QaQuestionIds) &&
                   string.Equals(backup.QaWrappedSecret, cfg.QaWrappedSecret, StringComparison.Ordinal) &&
                   string.Equals(backup.SecretWrappedByDataKey, cfg.SecretWrappedByDataKey,
                       StringComparison.Ordinal) &&
                   string.Equals(backup.DataKeyWrappedBySecret, cfg.DataKeyWrappedBySecret,
                       StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool SameIds(List<int>? a, List<int>? b)
    {
        if (a == null || b == null) return a == b;
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    // ---------- 索引 ----------

    public static List<VaultItem> LoadIndex(byte[] encKey, byte[] macKey) =>
        LoadIndex(encKey, macKey, out _);

    /// <summary>
    /// 读取主索引与备份，取代际较新的一个；主索引损坏时自动回退。
    /// 只有“备份实际读取成功”后才置 usedBackup。
    /// </summary>
    public static List<VaultItem> LoadIndex(byte[] encKey, byte[] macKey, out bool usedBackup)
    {
        usedBackup = false;
        IndexEnvelope? primary = null;
        IndexEnvelope? backup = null;
        Exception? primaryError = null;
        Exception? backupError = null;

        if (File.Exists(AppPaths.IndexFile))
        {
            try { primary = ReadIndex(AppPaths.IndexFile, encKey, macKey); }
            catch (Exception ex) when (IsIndexError(ex)) { primaryError = ex; }
        }

        if (File.Exists(AppPaths.IndexBackup))
        {
            try { backup = ReadIndex(AppPaths.IndexBackup, encKey, macKey); }
            catch (Exception ex) when (IsIndexError(ex)) { backupError = ex; }
        }

        if (primary == null && backup == null)
        {
            if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
                return new List<VaultItem>();

            var cause = primaryError ?? backupError;
            // 只有"读到内容但认证/解析失败"才算损坏；纯权限/占用故障应转成可重试的不可读状态
            bool permanent = IsPermanentIndexError(primaryError) || IsPermanentIndexError(backupError);
            if (!permanent && cause is UnauthorizedAccessException or IOException)
                throw new UnauthorizedAccessException("索引文件当前无法读取（权限不足或被占用）。", cause);

            throw new CryptographicException("索引文件已损坏，且没有可用备份。", cause);
        }

        IndexEnvelope chosen = primary!;
        if (backup != null && (primary == null || backup.Generation > primary.Generation))
        {
            chosen = backup;
            usedBackup = true;
        }

        return chosen.Items;
    }

    private static bool IsIndexError(Exception ex) =>
        ex is CryptographicException || ex is JsonException || ex is IOException ||
        ex is InvalidDataException || ex is FormatException || ex is UnauthorizedAccessException ||
        ex is ArgumentException;

    private static bool IsPermanentIndexError(Exception? ex) =>
        ex is CryptographicException || ex is JsonException || ex is InvalidDataException ||
        ex is FormatException || ex is ArgumentException;

    private static IndexEnvelope ReadIndex(string path, byte[] encKey, byte[] macKey)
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

        int before = env.Items.Count;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var valid = new List<VaultItem>(env.Items.Count);
        foreach (var item in env.Items)
        {
            if (!IsValidItem(item)) continue;
            if (!seen.Add(item.Id)) continue;
            valid.Add(item);
        }
        int dropped = before - valid.Count;
        if (dropped > 0) Audit.Log("index", "dropped=" + dropped);

        env.Items = valid;
        return env;
    }

    private static bool IsValidItem(VaultItem x)
    {
        if (!Guid.TryParseExact(x.Id, "N", out _)) return false;
        if (string.IsNullOrWhiteSpace(x.Name)) return false;
        if (string.IsNullOrWhiteSpace(x.OriginalPath) || !Path.IsPathFullyQualified(x.OriginalPath)) return false;
        if (string.IsNullOrWhiteSpace(x.ContainerPath) || !Path.IsPathFullyQualified(x.ContainerPath)) return false;
        if (x.Size < 0) return false;
        if (!IsValidHash(x.Sha256)) return false;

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

    public static void SaveIndex(List<VaultItem> items, byte[] encKey, byte[] macKey)
    {
        AppPaths.EnsureRoot();
        var env = new IndexEnvelope
        {
            Generation = NextGeneration(encKey, macKey),
            Items = items
        };
        var raw = JsonSerializer.SerializeToUtf8Bytes(env, JsonOpts);
        byte[] encrypted = Crypto.EncryptBytes(raw, encKey, macKey);

        // 先写主索引，再写同内容备份；备份失败时删除旧备份，避免回退到过期记录
        WriteAtomic(AppPaths.IndexFile, encrypted);
        try
        {
            WriteAtomic(AppPaths.IndexBackup, encrypted);
        }
        catch (Exception ex)
        {
            Audit.Log("index", "backup-fail|" + ex.GetType().Name);
            try { File.Delete(AppPaths.IndexBackup); } catch (Exception) { }
        }
    }

    /// <summary>
    /// 代际必须单调递增：用墙钟 Ticks 时，系统时间回拨会让新索引比旧备份"更旧"，
    /// LoadIndex 就会选错备份并触发误对账。
    /// </summary>
    private static long NextGeneration(byte[] encKey, byte[] macKey)
    {
        long max = 0;
        foreach (var path in new[] { AppPaths.IndexFile, AppPaths.IndexBackup })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var raw = Crypto.DecryptBytes(ReadAllBytesWithRetry(path), encKey, macKey);
                var env = JsonSerializer.Deserialize<IndexEnvelope>(raw, JsonOpts);
                if (env != null && env.Generation > max) max = env.Generation;
            }
            catch (Exception)
            {
                // 读不出代际（损坏/旧密钥/旧格式）时忽略，按已知最大值继续
            }
        }
        return max + 1;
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
}
