using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;

namespace FolderVault;

internal sealed class HideResult
{
    public string Path { get; init; } = "";
    public bool Ok { get; init; }
    public string Message { get; init; } = "";
    public List<string> Warnings { get; init; } = new();
}

internal sealed class RestoreResult
{
    public string Path { get; init; } = "";
    public List<string> Warnings { get; init; } = new();
}

internal sealed class RecoveryReport
{
    public int Recovered { get; set; }
    public int Conflicts { get; set; }
    public List<string> Messages { get; } = new();
    public List<string> Corrupt { get; } = new();
    public bool AnyActivity => Recovered > 0 || Conflicts > 0 || Corrupt.Count > 0;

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
}

internal sealed class RebuildResult
{
    public int Scanned { get; set; }
    public int Added { get; set; }
    public int Skipped { get; set; }
    public int Corrupt { get; set; }
    public bool Persisted { get; set; } = true;
}

internal sealed partial class VaultService
{
#if FOLDERVAULT_TESTHOOK
    /// <summary>测试钩子：隐藏流程校验源快照之前调用（参数为暂存路径）。</summary>
    public static Action<string>? BeforeSourceVerify = null;
    /// <summary>测试钩子：索引首次提交之后、删除暂存之前调用（参数为暂存路径）。</summary>
    public static Action<string>? AfterIndexCommit = null;
    /// <summary>测试钩子：恢复到最终目标之前调用（参数为计划目标路径）。</summary>
    public static Action<string>? BeforeCommitMove = null;
#endif

    public byte[] EncKey { get; private set; }
    public byte[] MacKey { get; private set; }
    public List<VaultItem> Items { get; }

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
    public string ConfigId { get; private set; } = "";

    private bool _forceIndexRewrite;
    private readonly Dictionary<string, VaultItem> _dirty = new();
    private readonly HashSet<string> _removed = new();

    private VaultService(byte[] encKey, byte[] macKey, List<VaultItem> items)
    {
        EncKey = encKey;
        MacKey = macKey;
        Items = items;
    }

    // ---------- 初始化 / 解锁 ----------

    public static bool IsInitialized =>
        File.Exists(AppPaths.ConfigFile) || File.Exists(AppPaths.ConfigBackup);

    /// <summary>
    /// 没有配置文件但发现既有索引/日志/容器时，禁止把它当成首次运行重新初始化。
    /// </summary>
    public static bool CanInitialize(out string reason)
    {
        reason = "";
        try
        {
            if (File.Exists(AppPaths.ConfigFile) || File.Exists(AppPaths.ConfigBackup) ||
                File.Exists(AppPaths.IndexFile) || File.Exists(AppPaths.IndexBackup))
            {
                reason = "检测到既有保险箱索引或配置，但配置文件当前不可读。请勿重新初始化，" +
                         "先恢复 %LOCALAPPDATA%\\FolderVault 下的 config.json 或其备份。";
                return false;
            }

            if (Directory.Exists(AppPaths.JournalDir) &&
                Directory.EnumerateFiles(AppPaths.JournalDir, "*.bin").Any())
            {
                reason = "检测到未完成的隐藏/恢复日志，但配置文件缺失。请先恢复配置，避免把既有数据当成新库存。";
                return false;
            }

            if (File.Exists(Path.Combine(AppPaths.Root, "journal.json")))
            {
                reason = "检测到未完成的隐藏日志，但配置文件缺失。请先恢复配置，避免把既有数据当成新库存。";
                return false;
            }

            foreach (var dir in EnumerateAllVaultDirsForInit())
            {
                try
                {
                    if (Directory.EnumerateFiles(dir, "*.fv").Any())
                    {
                        reason = "在 " + dir + " 检测到既有加密容器，但配置文件缺失。" +
                                 "重新初始化会生成新密钥，导致这些容器永久无法解密。";
                        return false;
                    }
                }
                catch (Exception)
                {
                    reason = "无法读取保险箱目录 " + dir + "，无法确认是否已有容器；" +
                             "为避免覆盖旧数据，已拒绝初始化。";
                    return false;
                }
            }
        }
        catch (Exception)
        {
            reason = "无法确认是否已有保险箱数据；为避免覆盖旧数据，已拒绝初始化。";
            return false;
        }

        return true;
    }

    public static VaultService Create(string password)
    {
        VaultService? svc = null;
        Store.WithGlobalLock(() =>
        {
            VaultConfig? existing = null;
            try { existing = Store.LoadConfig(out _); }
            catch (InvalidDataException ex)
            {
                throw new InvalidOperationException(
                    "检测到已损坏的配置文件。为避免覆盖旧数据，已拒绝重新初始化；请先恢复配置备份。", ex);
            }

            if (existing != null)
                throw new InvalidOperationException("保险箱已完成初始化，请重新启动并用主密码解锁。");

            if (!CanInitialize(out string reason))
                throw new InvalidOperationException(reason);

            var salt = Crypto.NewSalt();
            var (kekEnc, kekMac) = Crypto.DeriveKeys(password, salt, Crypto.DefaultIterations);

            byte[] dataKey = RandomNumberGenerator.GetBytes(64);
            try
            {
                byte[] wrapped = Crypto.EncryptBytes(dataKey, kekEnc, kekMac);

                var cfg = new VaultConfig
                {
                    Version = 4,
                    Salt = Convert.ToBase64String(salt),
                    WrappedKey = Convert.ToBase64String(wrapped),
                    KdfIterations = Crypto.DefaultIterations,
                    ConfigId = Guid.NewGuid().ToString("N"),
                    CreatedAt = DateTime.Now
                };

                try
                {
                    Store.SaveConfig(cfg);
                    Store.SaveIndex(new List<VaultItem>(), dataKey[..32], dataKey[32..]);
                }
                catch (Exception)
                {
                    try { File.Delete(AppPaths.ConfigFile); } catch (Exception) { }
                    try { File.Delete(AppPaths.ConfigBackup); } catch (Exception) { }
                    throw;
                }

                svc = new VaultService(dataKey[..32], dataKey[32..], new List<VaultItem>())
                {
                    ConfigId = cfg.ConfigId
                };
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kekEnc);
                CryptographicOperations.ZeroMemory(kekMac);
                CryptographicOperations.ZeroMemory(dataKey);
            }
        });

        Audit.Log("init", "ok");
        return svc!;
    }

    public static VaultService? TryUnlock(string password)
    {
        VaultService? svc = null;
        Store.WithGlobalLock(() => svc = TryUnlockCore(password));
        return svc;
    }

    private static VaultService? TryUnlockCore(string password)
    {
        bool cfgFromBackup;
        var cfg = Store.LoadConfig(out cfgFromBackup);
        if (cfg == null) return null;

        byte[] salt;
        try { salt = Convert.FromBase64String(cfg.Salt); }
        catch (FormatException) { throw new InvalidDataException("配置中的 Salt 不是合法 Base64。"); }

        int iterations = cfg.Version >= 4 ? cfg.KdfIterations : Crypto.LegacyIterations;
        var (kekEnc, kekMac) = Crypto.DeriveKeys(password, salt, iterations);

        byte[] dataKey;
        try
        {
            dataKey = Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), kekEnc, kekMac);
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException)
        {
            // 轮换未完成时，用户可能误用了“新密码”；给出明确指引而不是笼统的密码错误
            if (MatchesPendingRotationNewPassword(password))
                throw new InvalidDataException(
                    "检测到未完成的主密码轮换。请使用轮换前的主密码解锁，程序会自动完成剩余收尾。", ex);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kekEnc);
            CryptographicOperations.ZeroMemory(kekMac);
        }
        if (dataKey.Length != 64)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            return null;
        }

        byte[] curEnc = dataKey[..32];
        byte[] curMac = dataKey[32..];
        CryptographicOperations.ZeroMemory(dataKey);

        if (cfgFromBackup)
        {
            try { Store.SaveConfig(cfg); }
            catch (Exception) { Audit.Log("config", "restore-backup-fail"); }
        }
        else if (!Store.ConfigBackupMatches(cfg))
        {
            // 主配置有效但备份损坏/过期时修复备份，避免主配置日后损坏却回退到旧密钥
            try { Store.SaveConfig(cfg); }
            catch (Exception) { Audit.Log("config", "backup-repair-fail"); }
        }

        List<VaultItem> items;
        bool fromBackup = false;
        bool damaged = false;
        bool unreadable = false;
        bool indexMissing = !File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup);
        try
        {
            items = Store.LoadIndex(curEnc, curMac, out fromBackup);
        }
        catch (UnauthorizedAccessException)
        {
            // 权限/占用类故障不等于索引损坏：稍后重试一次，仍失败则暂停写入而不是误重建
            try
            {
                Thread.Sleep(150);
                items = Store.LoadIndex(curEnc, curMac, out fromBackup);
            }
            catch (Exception)
            {
                items = new List<VaultItem>();
                unreadable = true;
            }
        }
        catch (Exception)
        {
            items = new List<VaultItem>();
            damaged = true;
        }

        var svc = new VaultService(curEnc, curMac, items)
        {
            IndexRestoredFromBackup = fromBackup,
            IndexDamaged = damaged,
            IndexUnreadable = unreadable,
            IndexMissing = indexMissing,
            ConfigRestoredFromBackup = cfgFromBackup,
            SecurityQuestionsConfigured = HasSecurityQuestions(cfg),
            _forceIndexRewrite = damaged,
            ConfigId = cfg.ConfigId
        };

        if (fromBackup)
        {
            int dropped = 0;
            var fresh = new List<VaultItem>(items.Count);
            foreach (var it in items)
            {
                bool pendingExists = !string.IsNullOrEmpty(it.PendingPath) &&
                                     (File.Exists(it.PendingPath) || Directory.Exists(it.PendingPath));
                if (!File.Exists(it.ContainerPath) && !pendingExists)
                {
                    // 容器所在卷当前不可用（如移动盘/网络盘离线）时保留记录，不能当成已删除
                    if (!IsVolumeReady(it.ContainerPath)) { fresh.Add(it); continue; }
                    dropped++;
                    svc._removed.Add(it.Id); // 防止 Persist 又把磁盘上的旧记录合并回来
                    continue;
                }
                fresh.Add(it);
            }
            if (dropped > 0)
            {
                svc.Items.Clear();
                svc.Items.AddRange(fresh);
                svc.IndexReconciled = dropped;
                Audit.Log("index", "reconciled=" + dropped);
            }
        }

        // 未完成的口令轮换：必须先用旧密码恢复出新高密钥，再完成剩余容器
        var rotation = RotationManifest.Load();
        if (rotation != null)
        {
            if (RotationManifest.IsComplete(rotation, cfg))
            {
                if (!RotationManifest.Finish())
                {
                    Audit.Log("rotate", "manifest-cleanup-fail");
                    svc.RotationManifestCleanupFailed = true;
                }
            }
            else
            {
                svc.RecoverAllCore();
                if (HasJournalFiles())
                    throw new InvalidDataException(
                        "检测到未完成的主密码轮换，且有无法自动处理的恢复日志。请先保留现场并联系维护者，勿删除任何 .fv 容器。");

                byte[] newDataKey;
                try
                {
                    newDataKey = Crypto.DecryptBytes(
                        Convert.FromBase64String(rotation.NewDataKeyWrappedByOld), curEnc, curMac);
                }
                catch (Exception ex)
                {
                    throw new InvalidDataException(
                        "检测到未完成的主密码轮换，但当前密码无法继续。请使用轮换前的主密码解锁以完成收尾。", ex);
                }

                if (newDataKey.Length != 64)
                {
                    CryptographicOperations.ZeroMemory(newDataKey);
                    throw new InvalidDataException("轮换清单中的数据密钥长度非法。");
                }

                byte[] newEnc = newDataKey[..32];
                byte[] newMac = newDataKey[32..];

                try
                {
                    // 若崩溃发生在“索引已用新密钥保存、配置还是旧密码”之间，用新密钥把索引读回来
                    if (svc.IndexDamaged)
                    {
                        try
                        {
                            var newItems = Store.LoadIndex(newEnc, newMac, out bool newFromBackup);
                            svc.ReplaceItems(newItems);
                            svc.IndexDamaged = false;
                            svc.IndexRestoredFromBackup = newFromBackup;
                            svc.IndexReconciled = 0;
                        }
                        catch (Exception) { }
                    }

                    svc.RotateAllContainers(curEnc, curMac, newEnc, newMac, null);
                    Store.WithIndexLock(() => Store.SaveIndex(svc.Items, newEnc, newMac));
                    Store.SaveConfig(rotation.ToConfig(cfg));
                    if (!RotationManifest.Finish())
                    {
                        Audit.Log("rotate", "manifest-cleanup-fail");
                        svc.RotationManifestCleanupFailed = true;
                    }
                    svc.AdoptKeys(newDataKey);
                    svc.ConfigId = rotation.NewConfigId;
                    svc._forceIndexRewrite = false;
                    svc.IndexRestoredFromBackup = false;
                    cfg = rotation.ToConfig(cfg);
                    Audit.Log("rotate", "resumed|ok");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(newEnc);
                    CryptographicOperations.ZeroMemory(newMac);
                    CryptographicOperations.ZeroMemory(newDataKey);
                }
            }
        }

        if (string.IsNullOrEmpty(svc.ConfigId))
        {
            cfg.ConfigId = Guid.NewGuid().ToString("N");
            svc.ConfigId = cfg.ConfigId;
            try { Store.SaveConfig(cfg); }
            catch (Exception) { Audit.Log("config", "config-id-save-fail"); }
        }

        if (cfg.Version < 4 || cfg.KdfIterations < Crypto.DefaultIterations)
            svc.MigrateKdf(password, cfg);

        // 每次成功解锁都重写一份与主索引同代际的备份（索引很小）；
        // 主索引缺失时不能写空索引，否则会把“可重建”变成“看起来没数据”。
        if (!damaged && !unreadable && !svc.IndexMissing)
        {
            try { svc.Persist(); }
            catch (Exception) { svc.IndexRepairFailed = true; }
        }

        return svc;
    }

    private static bool MatchesPendingRotationNewPassword(string password)
    {
        try
        {
            var manifest = RotationManifest.Load();
            if (manifest == null) return false;
            byte[] salt = Convert.FromBase64String(manifest.NewSalt);
            var (kekEnc, kekMac) = Crypto.DeriveKeys(password, salt, manifest.NewKdfIterations);
            try
            {
                Crypto.DecryptBytes(Convert.FromBase64String(manifest.NewWrappedKey), kekEnc, kekMac);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kekEnc);
                CryptographicOperations.ZeroMemory(kekMac);
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void MigrateKdf(string password, VaultConfig cfg)
    {
        try
        {
            var salt = Crypto.NewSalt();
            var (kekEnc, kekMac) = Crypto.DeriveKeys(password, salt, Crypto.DefaultIterations);
            byte[] plainKey = Concat(EncKey, MacKey);
            try
            {
                byte[] wrapped = Crypto.EncryptBytes(plainKey, kekEnc, kekMac);

                var upgraded = new VaultConfig
                {
                    Version = 4,
                    Salt = Convert.ToBase64String(salt),
                    WrappedKey = Convert.ToBase64String(wrapped),
                    KdfIterations = Crypto.DefaultIterations,
                    ConfigId = string.IsNullOrEmpty(cfg.ConfigId) ? ConfigId : cfg.ConfigId,
                    KnownVolumes = cfg.KnownVolumes ?? new List<string>(),
                    QaSalt = cfg.QaSalt,
                    QaKdfIterations = cfg.QaKdfIterations,
                    QaQuestionIds = cfg.QaQuestionIds == null
                        ? new List<int>()
                        : new List<int>(cfg.QaQuestionIds),
                    QaWrappedSecret = cfg.QaWrappedSecret,
                    SecretWrappedByDataKey = cfg.SecretWrappedByDataKey,
                    DataKeyWrappedBySecret = cfg.DataKeyWrappedBySecret,
                    CreatedAt = cfg.CreatedAt
                };
                Store.SaveConfig(upgraded);
                Audit.Log("kdf", "upgraded=" + Crypto.DefaultIterations);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainKey);
                CryptographicOperations.ZeroMemory(kekEnc);
                CryptographicOperations.ZeroMemory(kekMac);
            }
        }
        catch (Exception)
        {
            // 旧参数仍可正常解锁，下次解锁会自动重试；UI 会在启动时提示
            KdfUpgradeFailed = true;
            Audit.Log("kdf", "upgrade-fail");
        }
    }

    // ---------- 密保问题（可选找回方式） ----------

    private static bool HasSecurityQuestions(VaultConfig? cfg) =>
        cfg != null &&
        !string.IsNullOrEmpty(cfg.QaWrappedSecret) &&
        SecurityQuestions.AreValidQuestionIds(cfg.QaQuestionIds);

    /// <summary>读取当前配置的密保问题；未设置或配置损坏时返回 false。</summary>
    public static bool TryGetSecurityQuestionIds(out int[] ids)
    {
        ids = Array.Empty<int>();
        try
        {
            var cfg = Store.LoadConfig(out _);
            if (!HasSecurityQuestions(cfg)) return false;
            ids = cfg!.QaQuestionIds.ToArray();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 设置或更新密保问题。旧答案会立即失效；数据密钥与容器不受影响。
    /// 答案经 PBKDF2 派生密钥包裹随机恢复秘密，不落盘明文。
    /// </summary>
    public void ConfigureSecurityQuestions(IReadOnlyList<int> questionIds, IReadOnlyList<string> answers)
    {
        if (!SecurityQuestions.AreValidQuestionIds(questionIds))
            throw new InvalidOperationException("请选择 3 个不重复的密保问题。");
        if (answers == null || answers.Count != SecurityQuestions.Count ||
            answers.Any(a => !SecurityQuestions.IsValidAnswer(a)))
            throw new InvalidOperationException("每个密保答案至少需要 2 个字符（忽略空白）。");

        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var cfg = Store.LoadConfig(out _)
                      ?? throw new InvalidOperationException("配置文件已丢失，无法设置密保问题。");

            byte[] salt = Crypto.NewSalt();
            byte[] secret = RandomNumberGenerator.GetBytes(64);
            byte[] answerKey = SecurityQuestions.DeriveAnswerKey(questionIds, answers, salt,
                Crypto.DefaultIterations);
            byte[]? dataKey = null;
            try
            {
                byte[] qaWrapped = Crypto.EncryptBytes(secret, answerKey[..32], answerKey[32..]);
                byte[] secretByData = Crypto.EncryptBytes(secret, EncKey, MacKey);
                dataKey = Concat(EncKey, MacKey);
                byte[] dataBySecret = Crypto.EncryptBytes(dataKey, secret[..32], secret[32..]);

                cfg.QaSalt = Convert.ToBase64String(salt);
                cfg.QaKdfIterations = Crypto.DefaultIterations;
                cfg.QaQuestionIds = questionIds.ToList();
                cfg.QaWrappedSecret = Convert.ToBase64String(qaWrapped);
                cfg.SecretWrappedByDataKey = Convert.ToBase64String(secretByData);
                cfg.DataKeyWrappedBySecret = Convert.ToBase64String(dataBySecret);
                Store.SaveConfig(cfg);
                SecurityQuestionsConfigured = true;
            }
            finally
            {
                if (dataKey != null) CryptographicOperations.ZeroMemory(dataKey);
                CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(answerKey);
            }
        });

        Audit.Log("qa", "configured");
    }

    /// <summary>
    /// 用密保答案重置主密码。答案正确时用原数据密钥重新包裹新密码；
    /// 容器不重加密，因此旧密码的旧配置副本仍可能解密旧容器，建议随后再执行一次改密。
    /// 返回 false 表示答案错误；未设置/数据损坏等致命问题抛异常。
    /// </summary>
    public static bool TryRecoverWithSecurityAnswers(IReadOnlyList<string> answers, string newPassword,
        out VaultService? svc, out string error)
    {
        svc = null;
        error = "";
        bool wrongAnswers = false;
        VaultService? result = null;

        Store.WithGlobalLock(() =>
        {
            var cfg = Store.LoadConfig(out _)
                      ?? throw new InvalidDataException("配置文件缺失，无法使用密保问题找回。");
            if (!HasSecurityQuestions(cfg))
                throw new InvalidDataException("此保险箱未设置密保问题，无法使用该方式找回。");

            var rotation = RotationManifest.Load();
            if (rotation != null && !RotationManifest.IsComplete(rotation, cfg))
                throw new InvalidDataException(
                    "检测到未完成的主密码轮换，请先使用原主密码重启完成收尾，再使用密保找回。");

            byte[]? secret = TryUnwrapSecretByAnswers(cfg, answers, out wrongAnswers);
            if (secret == null) return;

            try
            {
                byte[]? dataKey = null;
                try
                {
                    try
                    {
                        dataKey = Crypto.DecryptBytes(
                            Convert.FromBase64String(cfg.DataKeyWrappedBySecret), secret[..32], secret[32..]);
                    }
                    catch (Exception ex) when (ex is CryptographicException || ex is FormatException ||
                                                ex is InvalidDataException)
                    {
                        throw new InvalidDataException(
                            "密保恢复数据已损坏。请用主密码解锁后，在「工具 → 设置/更新密保问题」中重新设置。", ex);
                    }

                    if (dataKey.Length != 64)
                        throw new InvalidDataException("密保恢复的数据密钥长度非法。");

                    var newSalt = Crypto.NewSalt();
                    var (kekEnc, kekMac) = Crypto.DeriveKeys(newPassword, newSalt, Crypto.DefaultIterations);
                    byte[] wrapped;
                    try
                    {
                        wrapped = Crypto.EncryptBytes(dataKey, kekEnc, kekMac);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(kekEnc);
                        CryptographicOperations.ZeroMemory(kekMac);
                    }

                    var updated = new VaultConfig
                    {
                        Version = 4,
                        Salt = Convert.ToBase64String(newSalt),
                        WrappedKey = Convert.ToBase64String(wrapped),
                        KdfIterations = Crypto.DefaultIterations,
                        ConfigId = Guid.NewGuid().ToString("N"),
                        KnownVolumes = cfg.KnownVolumes ?? new List<string>(),
                        QaSalt = cfg.QaSalt,
                        QaKdfIterations = cfg.QaKdfIterations,
                        QaQuestionIds = cfg.QaQuestionIds == null
                            ? new List<int>()
                            : new List<int>(cfg.QaQuestionIds),
                        QaWrappedSecret = cfg.QaWrappedSecret,
                        SecretWrappedByDataKey = cfg.SecretWrappedByDataKey,
                        DataKeyWrappedBySecret = cfg.DataKeyWrappedBySecret,
                        CreatedAt = cfg.CreatedAt
                    };
                    Store.SaveConfig(updated);
                }
                finally
                {
                    if (dataKey != null) CryptographicOperations.ZeroMemory(dataKey);
                }

                // 配置已切到新密码；复用正常解锁流程加载索引与状态
                result = TryUnlockCore(newPassword)
                         ?? throw new InvalidDataException("密码已重置，但无法解锁，请检查配置文件。");
                Audit.Log("recover-password", "qa|ok");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        });

        svc = result;
        if (wrongAnswers) error = "密保答案不正确。";
        return result != null;
    }

    private static byte[]? TryUnwrapSecretByAnswers(VaultConfig cfg, IReadOnlyList<string> answers,
        out bool wrongAnswers)
    {
        wrongAnswers = false;
        byte[] wrapped;
        byte[] salt;
        try
        {
            salt = Convert.FromBase64String(cfg.QaSalt);
            wrapped = Convert.FromBase64String(cfg.QaWrappedSecret);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("配置中的密保问题数据损坏。", ex);
        }

        byte[] answerKey = SecurityQuestions.DeriveAnswerKey(cfg.QaQuestionIds, answers, salt,
            cfg.QaKdfIterations);
        try
        {
            byte[] secret;
            try
            {
                secret = Crypto.DecryptBytes(wrapped, answerKey[..32], answerKey[32..]);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is InvalidDataException ||
                                        ex is FormatException)
            {
                wrongAnswers = true;
                return null;
            }

            if (secret.Length != 64)
            {
                CryptographicOperations.ZeroMemory(secret);
                throw new InvalidDataException("配置中的密保恢复秘密长度非法。");
            }
            return secret;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(answerKey);
        }
    }

    /// <summary>用当前数据密钥解出恢复秘密；改密时用它重新包裹新数据密钥。</summary>
    private static byte[] UnwrapSecretByData(VaultConfig cfg, byte[] encKey, byte[] macKey)
    {
        try
        {
            byte[] secret = Crypto.DecryptBytes(Convert.FromBase64String(cfg.SecretWrappedByDataKey),
                encKey, macKey);
            if (secret.Length != 64)
            {
                CryptographicOperations.ZeroMemory(secret);
                throw new InvalidDataException("密保恢复秘密长度非法。");
            }
            return secret;
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException ||
                                    ex is InvalidDataException)
        {
            throw new InvalidOperationException(
                "密保问题恢复数据已损坏。请先在「工具 → 设置/更新密保问题」中重新设置，再修改主密码。", ex);
        }
    }

    private void EnsureCurrentConfig()
    {
        var cfg = Store.LoadConfig(out _);
        if (cfg == null) throw new InvalidOperationException("配置文件已丢失，无法继续操作。");
        if (!string.Equals(cfg.ConfigId, ConfigId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("主密码已在另一个 FolderVault 实例中修改，请重新启动并解锁。");
    }

    /// <summary>索引文件整体缺失时，必须先重建，否则任何写入都会把旧记录变成孤儿容器。</summary>
    private void EnsureIndexUsable()
    {
        if (IndexMissing)
            throw new InvalidOperationException(
                "索引文件缺失。请先使用「工具 → 从容器重建索引」恢复列表，再进行隐藏/恢复/删除或改密。");
        if (IndexUnreadable)
            throw new InvalidOperationException(
                "索引文件当前无法读取（权限不足或被其他程序占用）。请检查数据目录权限、关闭占用程序后重新启动，" +
                "再进行隐藏/恢复/删除或改密，以免覆盖既有记录。");
        if (IndexDamaged)
            throw new InvalidOperationException(
                "索引文件已损坏且没有可用备份。请先使用「工具 → 从容器重建索引」恢复列表，再进行隐藏/恢复/删除或改密。");
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }

    private void AddItem(VaultItem item)
    {
        Items.Add(item);
        _removed.Remove(item.Id);
        _dirty[item.Id] = item;
    }

    private void TouchItem(VaultItem item)
    {
        _dirty[item.Id] = item;
    }

    private void RemoveItem(VaultItem item)
    {
        Items.Remove(item);
        _dirty.Remove(item.Id);
        _removed.Add(item.Id);
    }

    private void ReplaceItems(List<VaultItem> items)
    {
        Items.Clear();
        Items.AddRange(items);
        _dirty.Clear();
        _removed.Clear();
    }

    /// <summary>
    /// 读-改-写：在互斥区内重新读取磁盘索引，叠加本进程的变更后再落盘。
    /// 直接整份覆盖会让并发实例互相覆盖对方的记录（丢记录 = 容器成孤儿）。
    /// </summary>
    private void Persist(bool allowCreateMissing = false)
    {
        if (IndexUnreadable)
            throw new InvalidOperationException(
                "索引文件当前无法读取（权限不足或被占用），已拒绝写入以免覆盖既有记录。");
        Store.WithIndexLock(() =>
        {
            bool filesMissing = !File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup);
            if (filesMissing && !allowCreateMissing && !IndexMissing)
            {
                // 会话期间索引被外部删除：此时写盘只会保存本次变更，旧记录会变成孤儿容器
                IndexMissing = true;
                throw new InvalidOperationException(
                    "索引文件在操作期间被删除。请使用「工具 → 从容器重建索引」恢复后再试。");
            }

            var disk = _forceIndexRewrite ? new List<VaultItem>() : Store.LoadIndex(EncKey, MacKey);
            var merged = MergeWithDisk(disk);
            Store.SaveIndex(merged, EncKey, MacKey);

            Items.Clear();
            Items.AddRange(merged);
            _dirty.Clear();
            _removed.Clear();
            _forceIndexRewrite = false;
            IndexMissing = false;
            IndexDamaged = false;
        });
    }

    /// <summary>磁盘索引 + 本次会话变更（先剔已删除，再叠加脏记录），保持隐藏时间顺序。</summary>
    private List<VaultItem> MergeWithDisk(List<VaultItem> disk)
    {
        var byId = new Dictionary<string, VaultItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in disk)
        {
            if (_removed.Contains(it.Id)) continue;
            byId[it.Id] = it;
        }
        foreach (var kv in _dirty) byId[kv.Key] = kv.Value;
        return byId.Values.OrderBy(x => x.HiddenAt).ToList();
    }

    /// <summary>
    /// 改密/轮换收尾会用新密钥整体重写索引。重写前必须把盘上记录并进来：
    /// 解锁后其他实例（例如资源管理器拉起的 --hide 进程）可能已新增记录，
    /// 直接写内存快照会让这些记录消失，容器变成孤儿。
    /// 调用方必须已持有全局操作锁，且已确认索引可读。
    /// </summary>
    private void MergeDiskIndexForRewrite()
    {
        if (_forceIndexRewrite) return;
        var merged = MergeWithDisk(Store.LoadIndex(EncKey, MacKey));
        Items.Clear();
        Items.AddRange(merged);
        _dirty.Clear();
        _removed.Clear();
    }

    /// <summary>刷新按钮：在索引锁内重新读盘，能看到其他进程刚提交的记录。</summary>
    public bool RefreshFromDisk()
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();
        // UI 线程上同步执行：锁等待上限压到 3 秒，宁可提示"稍后重试"也别假死十几秒
        Store.WithIndexLock(TimeSpan.FromSeconds(3), () =>
        {
            if (!File.Exists(AppPaths.IndexFile) && !File.Exists(AppPaths.IndexBackup))
            {
                IndexMissing = true;
                throw new InvalidOperationException(
                    "索引文件已被删除。请使用「工具 → 从容器重建索引」恢复列表。");
            }

            var merged = MergeWithDisk(Store.LoadIndex(EncKey, MacKey));
            Items.Clear();
            Items.AddRange(merged);
        });
        return true;
    }

    // ---------- 隐藏 ----------

    public HideResult Hide(string path, CancellationToken ct = default) =>
        HideInternal(path, false, ct);

    /// <summary>在原位置加密为“原名.fvlock”，文件仍留在原目录，不进入 .fvaulthide。</summary>
    public HideResult ProtectInPlace(string path, CancellationToken ct = default) =>
        HideInternal(path, true, ct);

    private HideResult HideInternal(string path, bool protectInPlace, CancellationToken ct)
    {
        HideResult? result = null;
        try
        {
            Store.WithGlobalLock(() => result = HideCore(path, protectInPlace, ct));
        }
        catch (Exception ex)
        {
            Audit.Log(protectInPlace ? "protect" : "hide",
                Path.GetFileName(path) + "|lock-fail|" + ex.GetType().Name);
            return new HideResult { Path = path, Ok = false, Message = ErrorGuide.Short(ex) };
        }
        return result!;
    }

    private HideResult HideCore(string path, bool protectInPlace, CancellationToken ct)
    {
        string op = protectInPlace ? "protect" : "hide";
        EnsureCurrentConfig();
        EnsureIndexUsable();

        string? full = null;
        string? pending = null;
        string? container = null;
        string? part = null;
        VaultItem? item = null;
        RecoveryRecord? rec = null;
        bool committed = false;
        bool containerInstalled = false;
        var sourceWarnings = new List<string>();

        try
        {
            full = Normalize(path);
            full = Validate(full);
            RememberVolume(full);

            bool isDir = Directory.Exists(full);
            SourceSnapshot source = CaptureSource(full, isDir, true, sourceWarnings, ct);
            long size = source.TotalSize;

            string id = Guid.NewGuid().ToString("N");
            string parent = Path.GetDirectoryName(full) ?? throw new IOException("无法识别上级目录。");

            if (protectInPlace)
            {
                if (full.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("不能对 .fvlock 文件再次加密。");
                container = full + ".fvlock";
                if (File.Exists(container) || Directory.Exists(container))
                    throw new InvalidOperationException(
                        "同目录下已经有 " + Path.GetFileName(container) + "。\n" +
                        "如果这个文件之前加密过：右键那个 .fvlock →「恢复原文件」即可取回，不需要重复加密；\n" +
                        "如果是另一个同名文件：请先改名或移走它再试。");
            }
            else
            {
                string vaultDir = AppPaths.VaultDirFor(full);
                Directory.CreateDirectory(vaultDir);
                Store.HideFolderAttributes(vaultDir);
                container = Path.Combine(vaultDir, id + ".fv");
            }

            part = container + ".part." + Guid.NewGuid().ToString("N")[..8];
            pending = Path.Combine(parent, "~fv~" + id + ".pending");

            // 崩溃锚点：先把"要做的动作"落盘，再开始任何破坏性操作
            rec = new RecoveryRecord
            {
                Kind = Journal.KindHide,
                Phase = "planned",
                Id = id,
                Original = full,
                Pending = pending,
                Container = container,
                Name = Path.GetFileName(full),
                IsDirectory = isDir,
                Size = size,
                Protected = protectInPlace,
                HiddenAt = DateTime.Now
            };
            Journal.Save(rec, EncKey, MacKey);

            // 同卷原子改名：这一步之前数据从未被删除，失败可直接放弃
            MoveTo(full, pending, isDir);
            rec.Phase = "staged";
            Journal.Save(rec, EncKey, MacKey);

            var meta = new ContainerMeta
            {
                Id = id,
                Name = rec.Name,
                OriginalPath = full,
                IsDirectory = isDir,
                Size = size,
                HiddenAt = rec.HiddenAt,
                SecurityRoot = source.Security.RootSddl,
                SecurityEntries = source.Security.Entries
            };

            byte[] hash = EncryptPathToContainer(pending, part, meta, isDir, ct);
            VerifyContainer(part, hash, id, full, isDir, ct);

#if FOLDERVAULT_TESTHOOK
            BeforeSourceVerify?.Invoke(pending);
#endif
            // 容器 HMAC 正确只证明容器内部一致；必须再确认源项目在打包期间没有变化
            VerifySourceUnchanged(source, pending, isDir, ct);

            // 校验通过后才把临时容器原子改名为正式容器
            Store.MoveFileWithRetry(part, container);
            part = null;
            containerInstalled = true;

            // 容器已校验通过，把哈希补进日志：此后若崩溃，恢复逻辑可以放心"完成提交"
            rec.Sha256 = Convert.ToBase64String(hash);
            rec.Phase = "encrypted";
            Journal.Save(rec, EncKey, MacKey);

            item = new VaultItem
            {
                Id = id,
                Name = rec.Name,
                OriginalPath = full,
                IsDirectory = isDir,
                Size = size,
                HiddenAt = rec.HiddenAt,
                ContainerPath = container,
                Sha256 = rec.Sha256,
                Protected = protectInPlace,
                PendingPath = pending
            };

            AddItem(item);
            Persist(); // ① 索引先落盘；失败则回滚，原件还完整地躺在 pending

#if FOLDERVAULT_TESTHOOK
            AfterIndexCommit?.Invoke(pending);
#endif
            // ② 提交后、删除暂存前再复核一次；若源又变化，撤销索引并还原，绝不丢新数据
            try
            {
                VerifySourceUnchanged(source, pending, isDir, ct);
            }
            catch (Exception ex)
            {
                RemoveItem(item);
                bool rolledBack;
                try { Persist(); rolledBack = true; }
                catch (Exception) { rolledBack = false; }

                if (rolledBack)
                {
                    TryDeleteFile(container);
                    DeleteContainerParts(container);
                    bool restored = true;
                    try
                    {
                        if (File.Exists(pending) || Directory.Exists(pending))
                            MoveTo(pending, full, isDir);
                    }
                    catch (Exception)
                    {
                        restored = false;
                    }
                    if (restored) Journal.Clear(rec);
                    Audit.Log(op, Path.GetFileName(path) + "|post-commit-change|rollback");
                    string suffix = restored
                        ? (protectInPlace ? " 已撤销本次保护并还原原项目。" : " 已撤销本次隐藏并还原原项目。")
                        : " 索引已回滚，但暂存副本未能放回原位：" + pending;
                    return new HideResult
                    {
                        Path = full,
                        Ok = false,
                        Message = ex.Message + suffix,
                        Warnings = sourceWarnings
                    };
                }

                // 索引回滚失败：保留容器与暂存，写入冲突标记，等待人工处理
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                Audit.Log(op, Path.GetFileName(path) + "|post-commit-change|rollback-fail");
                return new HideResult
                {
                    Path = full,
                    Ok = false,
                    Message = ex.Message + "；索引回滚失败，容器与暂存副本均已保留，请勿手动删除。" +
                              "暂存路径：" + pending,
                    Warnings = sourceWarnings
                };
            }

            committed = true;

            // ② 索引已提交，才清理暂存。失败不致命：数据已在容器中，启动时按 PendingPath 重试
            try
            {
                rec.Phase = "indexed";
                Journal.Save(rec, EncKey, MacKey);
            }
            catch (Exception) { }

            if (TryDeletePath(pending, isDir))
            {
                item.PendingPath = "";
                TouchItem(item);
                try { Persist(); }
                catch (Exception) { /* 磁盘索引保留 PendingPath，下次启动会清掉不存在的暂存 */ }
                pending = null;
                Journal.Clear(rec);
            }
            else
            {
                Audit.Log(op, rec.Name + "|pending-left|" + id[..8]);
            }

            Audit.Log(op, rec.Name + "|ok|" + id[..8]);
            var warnings = new List<string>(sourceWarnings);
            if (pending != null) warnings.Add("暂存副本暂未清理，将在下次启动时重试：" + pending);
            return new HideResult
            {
                Path = full,
                Ok = true,
                Message = protectInPlace ? "已加密保护" : "已隐藏",
                Warnings = warnings
            };
        }
        catch (Exception ex)
        {
            if (committed)
            {
                // 索引与容器都已提交，数据安全；后续清理失败不能回滚成"丢数据"
                Audit.Log(op, Path.GetFileName(path) + "|commit-warn|" + ex.GetType().Name);
                return new HideResult
                {
                    Path = full ?? path,
                    Ok = true,
                    Message = (protectInPlace ? "已加密保护" : "已隐藏") + "（收尾步骤有告警，数据已在容器中）",
                    Warnings = new List<string> { ex.Message }
                };
            }

            // 回滚：撤索引 → 删容器 → 把原件改回去。顺序不能颠倒，否则可能先丢原件
            bool indexRolledBack = true;
            if (item != null)
            {
                RemoveItem(item);
                try { Persist(); }
                catch (Exception)
                {
                    // 磁盘索引里可能仍留着指向即将删除容器的记录，日志必须保留给下次启动收尾
                    indexRolledBack = false;
                }
            }
            if (part != null) TryDeleteFile(part);
            if (container != null)
            {
                DeleteContainerParts(container);
                if (containerInstalled) TryDeleteFile(container);
            }

            string note = "";
            bool pendingStillThere = pending != null &&
                                     (File.Exists(pending) || Directory.Exists(pending));
            bool conflict = false;

            if (pendingStillThere && rec != null)
            {
                if (File.Exists(rec.Original) || Directory.Exists(rec.Original))
                {
                    conflict = true;
                    note = "；原位置在回滚前出现了同名项目，暂存副本保留在 " + pending + "，请手动处理";
                    Audit.Log(op, Path.GetFileName(path) + "|rollback-conflict");
                }
                else
                {
                    try
                    {
                        MoveTo(pending!, rec.Original, rec.IsDirectory);
                        pendingStillThere = false;
                        pending = null;
                    }
                    catch (Exception mex)
                    {
                        note = "；原项目已暂存于 " + pending + "，重启程序会自动还原（" + mex.Message + "）";
                    }
                }
            }

            // 冲突现场必须显式标记，避免下次启动把仍含新写入的暂存副本当成垃圾清掉
            if (rec != null && conflict)
            {
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                note += "；索引可能仍保留该记录，可在主界面用「移除失效记录」清理";
            }
            // 索引回滚失败时日志必须留下：下次启动据 rollback-pending 继续撤记录、清容器
            else if (rec != null && !indexRolledBack && !pendingStillThere)
            {
                try
                {
                    rec.Phase = "rollback-pending";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                note += "；索引回滚未能落盘，已保留恢复日志，下次启动会自动继续收尾";
            }

            // 暂存已不存在且没有冲突 = 没有需要恢复的中途状态，日志可以安全清除
            if (rec != null && indexRolledBack && !pendingStillThere && !conflict) Journal.Clear(rec);

            Audit.Log(op, Path.GetFileName(path) + (ex is OperationCanceledException ? "|canceled" : "|fail|" + ex.GetType().Name));
            return new HideResult
            {
                Path = path,
                Ok = false,
                Message = ErrorGuide.Short(ex) + note,
                Warnings = sourceWarnings
            };
        }
    }

    // ---------- 恢复 ----------

    public RestoreResult Restore(VaultItem item, CancellationToken ct = default)
    {
        try
        {
            RestoreResult? result = null;
            Store.WithGlobalLock(() => result = RestoreCore(item, ct));
            return result!;
        }
        catch (Exception ex)
        {
            Audit.Log("restore", item.Name + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private RestoreResult RestoreCore(VaultItem item, CancellationToken ct, bool fromIndex = true)
    {
        EnsureCurrentConfig();
        if (fromIndex) EnsureIndexUsable();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        byte[] expected = ExpectedHash(item);
        string target = MakeUniquePath(item.OriginalPath, item.IsDirectory);
        string targetDir = Path.GetDirectoryName(target) ?? throw new IOException("目标路径无效。");
        // 原盘没接回来时，CreateDirectory 只会抛一句英文“找不到路径”，用户不知道要接盘。
        if (!IsVolumeReady(target))
            throw new InvalidOperationException(
                "原路径所在磁盘当前不可用：" + (Path.GetPathRoot(target) ?? target) +
                "。请接回该磁盘后再恢复；也可以把 .fvlock 文件复制到有该磁盘的机器上恢复。");
        Directory.CreateDirectory(targetDir);

        // 工作目录必须与目标同卷，才能用改名完成落盘（跨卷 Move 会失败）
        string work = Path.Combine(targetDir,
            ".fv_restore_" + item.Id[..8] + "_" + Guid.NewGuid().ToString("N")[..6]);

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "start",
            Id = item.Id,
            Original = item.OriginalPath,
            Pending = "",
            Container = item.ContainerPath,
            Name = item.Name,
            Sha256 = item.Sha256,
            IsDirectory = item.IsDirectory,
            Size = item.Size,
            Protected = item.Protected,
            HiddenAt = item.HiddenAt,
            Target = target,
            WorkDir = work
        };
        Journal.Save(rec, EncKey, MacKey);

        var warnings = new List<string>();
        bool moved = false;

        try
        {
            Directory.CreateDirectory(work);
            // 私有 ACL 是临时明文的唯一访问控制；设置失败必须中止，而不是带着宽松继承继续解密
            if (!SecurityUtil.SecurePrivateDirectory(work))
            {
                TryDeleteDirectory(work);
                Journal.Clear(rec);
                throw new UnauthorizedAccessException(
                    "无法为恢复工作目录设置“仅当前用户”ACL，已中止本次恢复，避免明文按父目录继承权限暴露。" +
                    "请检查目标目录的权限设置后重试。");
            }

            // 先只做认证，确认容器完整后才落任何明文字节
            VerifyContainer(item.ContainerPath, expected, item.Id, item.OriginalPath, item.IsDirectory, ct);

            ContainerMeta? meta;
            if (item.IsDirectory)
            {
                string tar = Path.Combine(work, "data.tar");
                meta = DecryptToFile(item.ContainerPath, tar, expected, item.Id, item.OriginalPath, true, ct);

                string extractDir = Path.Combine(work, "x");
                Directory.CreateDirectory(extractDir);
                using (var fs = new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
                {
                    TarFile.ExtractToDirectory(fs, extractDir, true);
                }

                // 目录分支必须先在私有工作目录里套用原 ACL 再整体改名落地：
                // 否则整棵明文树会先按目标父目录（可能是共享/宽松目录）继承权限，形成暴露窗口
                var snap = BuildSecuritySnapshot(meta, warnings);
                string extractPrivateSddl = SecurityUtil.GetSddl(extractDir, true);
                bool preApplied = false;
                if (snap != null)
                {
                    int aclFailed = SecurityUtil.ApplySnapshot(extractDir, true, snap, warnings);
                    preApplied = aclFailed == 0;
                    if (!preApplied)
                    {
                        warnings.Add("部分安全描述符未能提前恢复。");
                        if (SecurityUtil.SecurePrivateDirectory(extractDir))
                            warnings.Add("已先把还原目录收紧为仅当前用户可访问；落地后会再次尝试恢复原 ACL，请核对。");
                        else
                            warnings.Add("无法收紧还原目录权限，请落地后立即核对权限。");
                    }
                }

#if FOLDERVAULT_TESTHOOK
                BeforeCommitMove?.Invoke(target);
#endif
                try
                {
                    target = MoveDirectoryNoClobber(extractDir, target);
                }
                catch (IOException) when (preApplied && !string.IsNullOrEmpty(extractPrivateSddl))
                {
                    // 原 ACL 可能禁止改名所需的 DELETE 权限：恢复私有 ACL 后改名，再在目标上套用
                    SecurityUtil.ApplySddl(extractDir, true, extractPrivateSddl, out _);
                    preApplied = false;
                    target = MoveDirectoryNoClobber(extractDir, target);
                }
                moved = true;
                SaveRestorePhase(rec, "moved", target);
                if (snap != null && !preApplied) ApplyRestoredSecurity(meta, target, true, warnings);
            }
            else
            {
                string tmp = Path.Combine(work, "data.bin");
                meta = DecryptToFile(item.ContainerPath, tmp, expected, item.Id, item.OriginalPath, false, ct);

                // 文件可在移入目标前先套用原 ACL，避免在目标目录出现短暂的“继承宽松权限”窗口
                bool preApplied = false;
                string privateSddl = "";
                if (meta != null && !string.IsNullOrEmpty(meta.SecurityRoot))
                {
                    privateSddl = SecurityUtil.GetSddl(tmp, false);
                    string? aclWarning = null;
                    if (!string.IsNullOrEmpty(privateSddl) &&
                        SecurityUtil.ApplySddl(tmp, false, meta.SecurityRoot, out aclWarning))
                        preApplied = true;
                    if (aclWarning != null) warnings.Add(aclWarning);
                }

#if FOLDERVAULT_TESTHOOK
                BeforeCommitMove?.Invoke(target);
#endif
                try
                {
                    target = MoveFileNoClobber(tmp, target);
                }
                catch (IOException) when (preApplied && !string.IsNullOrEmpty(privateSddl))
                {
                    // 原 ACL 可能禁止改名所需的 DELETE 权限：恢复私有 ACL 后改名，再在目标上套用
                    SecurityUtil.ApplySddl(tmp, false, privateSddl, out _);
                    preApplied = false;
                    target = MoveFileNoClobber(tmp, target);
                }
                moved = true;
                SaveRestorePhase(rec, "moved", target);
                if (!preApplied) ApplyRestoredSecurity(meta, target, false, warnings);
            }

            bool containerDeleted = TryDeleteFile(item.ContainerPath);
            if (fromIndex)
            {
                RemoveItem(item);
                Persist();
            }
            else
            {
                // 直接按 .fvlock 恢复：索引里可能没有记录，存在时顺手清掉
                var existing = Items.FirstOrDefault(x =>
                    string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    RemoveItem(existing);
                    try { Persist(); }
                    catch (Exception ex) { warnings.Add("明文已恢复，但索引记录未能清理：" + ex.Message); }
                }
            }

            if (containerDeleted)
            {
                Journal.Clear(rec);
            }
            else
            {
                SaveRestorePhase(rec, "delete-pending", target);
                warnings.Add("明文已恢复，但容器未能删除，将在下次启动时重试：" + item.ContainerPath);
                Audit.Log("restore", item.Name + "|container-delete-fail");
            }

            Audit.Log("restore", item.Name + "|ok|" + item.Id[..8]);
            return new RestoreResult { Path = target, Warnings = warnings };
        }
        catch (Exception)
        {
            if (!moved)
            {
                // 还没落地明文：容器和索引保持原样，清掉工作目录即可
                TryDeleteDirectory(work);
                Journal.Clear(rec);
            }
            throw;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private void SaveRestorePhase(RecoveryRecord rec, string phase, string target)
    {
        try
        {
            rec.Phase = phase;
            rec.Target = target;
            Journal.Save(rec, EncKey, MacKey);
        }
        catch (Exception)
        {
            // 阶段标记失败不影响已经落地的明文；恢复扫描会把该日志当作冲突上报
        }
    }

    private void ApplyRestoredSecurity(ContainerMeta? meta, string target, bool isDir, List<string> warnings)
    {
        var snap = BuildSecuritySnapshot(meta, warnings);
        if (snap == null) return;

        int failed = SecurityUtil.ApplySnapshot(target, isDir, snap, warnings);
        if (failed > 0) warnings.Add("部分安全描述符未能恢复，请手动核对权限。");
    }

    private static SecuritySnapshot? BuildSecuritySnapshot(ContainerMeta? meta, List<string> warnings)
    {
        if (meta == null || string.IsNullOrEmpty(meta.SecurityRoot))
        {
            warnings.Add("该容器未保存原 ACL/所有者（旧版本或文件系统不支持），还原后权限按目标目录继承。");
            return null;
        }

        var snap = new SecuritySnapshot { RootSddl = meta.SecurityRoot };
        foreach (var kv in meta.SecurityEntries) snap.Entries[kv.Key] = kv.Value;
        return snap;
    }

    // ---------- 彻底删除 ----------

    public void DeleteForever(VaultItem item)
    {
        try
        {
            Store.WithGlobalLock(() => DeleteForeverCore(item));
        }
        catch (Exception ex)
        {
            Audit.Log("delete", item.Name + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private void DeleteForeverCore(VaultItem item)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindDelete,
            Phase = "start",
            Id = item.Id,
            Original = item.OriginalPath,
            Pending = "",
            Container = item.ContainerPath,
            Name = item.Name,
            Sha256 = item.Sha256,
            IsDirectory = item.IsDirectory,
            Size = item.Size,
            Protected = item.Protected,
            HiddenAt = item.HiddenAt
        };
        Journal.Save(rec, EncKey, MacKey);

        // 回收站失败/被用户中止/容器仍在原处时，一律不删索引
        if (!ShellNative.Recycle(item.ContainerPath) || File.Exists(item.ContainerPath))
        {
            Journal.Clear(rec);
            throw new IOException("无法把容器送入回收站（可能被中止、超过配额或仍被占用）。" +
                                  "为安全起见本次未删除索引；如确认要永久删除，请手动删除该容器文件：\n" +
                                  item.ContainerPath);
        }

        SaveRestorePhase(rec, "recycled", "");
        RemoveItem(item);
        Persist();
        Journal.Clear(rec);
        Audit.Log("delete", item.Name + "|ok|" + item.Id[..8]);
    }

    // ---------- 打开（解到临时目录后用默认程序） ----------

    /// <summary>
    /// 移除"容器已确认丢失"的失效索引记录。仅当所在卷就绪、容器与暂存都不存在时允许；
    /// 走全局锁 + 删除日志 + Persist，与恢复扫描使用同一条收尾路径。
    /// </summary>
    public void PurgeMissing(VaultItem item)
    {
        try
        {
            Store.WithGlobalLock(() => PurgeMissingCore(item));
        }
        catch (Exception ex)
        {
            Audit.Log("purge", item.Name + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private void PurgeMissingCore(VaultItem item)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();

        if (!IsVolumeReady(item.ContainerPath))
            throw new InvalidOperationException(
                "容器所在磁盘当前不可用，无法确认容器是否真的丢失。请接回该磁盘后再移除记录。");
        if (File.Exists(item.ContainerPath))
            throw new InvalidOperationException("容器文件仍然存在，已拒绝移除索引记录。");
        if (!string.IsNullOrEmpty(item.PendingPath) &&
            (File.Exists(item.PendingPath) || Directory.Exists(item.PendingPath)))
            throw new InvalidOperationException("该项目的暂存副本仍然存在，请先重启程序让它自动还原后再试。");

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindDelete,
            Phase = "start",
            Id = item.Id,
            Original = item.OriginalPath,
            Pending = "",
            Container = item.ContainerPath,
            Name = item.Name,
            Sha256 = item.Sha256,
            IsDirectory = item.IsDirectory,
            Size = item.Size,
            Protected = item.Protected,
            HiddenAt = item.HiddenAt
        };
        Journal.Save(rec, EncKey, MacKey);

        RemoveItem(item);
        Persist();
        Journal.Clear(rec);

        // 失效的隐藏日志会反复报"容器已损坏且无暂存"，容器确认不存在后一并清掉
        try
        {
            var hideRec = Journal.Load(item.Id, Journal.KindHide, EncKey, MacKey);
            if (hideRec != null &&
                !File.Exists(hideRec.Pending) && !Directory.Exists(hideRec.Pending))
                Journal.Clear(hideRec);
        }
        catch (Exception) { }

        Audit.Log("purge", item.Name + "|ok|" + item.Id[..8]);
    }

    public string Open(VaultItem item, out bool isDirectory, CancellationToken ct = default)
    {
        EnsureCurrentConfig();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        string ownerTag = Environment.ProcessId + "_" + Store.CurrentProcessStartTicks();
        string work = Path.Combine(AppPaths.TempRoot,
            "open_" + ownerTag + "_" + item.Id[..8] + "_" + Guid.NewGuid().ToString("N")[..6]);

        if (!EnsureTempRoot())
        {
            Audit.Log("open", "temp-root-acl-fail");
            throw new UnauthorizedAccessException(
                "无法为临时目录设置“仅当前用户”ACL，已中止打开，避免明文按继承权限暴露。请检查 %TEMP% 的权限设置。");
        }
        Directory.CreateDirectory(work);
        if (!SecurityUtil.SecurePrivateDirectory(work))
        {
            TryDeleteDirectory(work);
            Audit.Log("open", "work-acl-fail");
            throw new UnauthorizedAccessException(
                "无法为临时明文目录设置“仅当前用户”ACL，已中止打开，避免明文按继承权限暴露。请检查 %TEMP% 的权限设置。");
        }
        RegisterPendingCleanup(work);

        byte[] expected = ExpectedHash(item);
        isDirectory = item.IsDirectory;

        try
        {
            // 先认证再落盘：失败时下面 catch 会把半截明文清掉
            VerifyContainer(item.ContainerPath, expected, item.Id, item.OriginalPath, item.IsDirectory, ct);

            if (item.IsDirectory)
            {
                string tar = Path.Combine(work, "data.tar");
                DecryptToFile(item.ContainerPath, tar, expected, item.Id, item.OriginalPath, true, ct);
                string extractDir = Path.Combine(work, "content");
                Directory.CreateDirectory(extractDir);
                using (var fs = new FileStream(tar, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
                {
                    TarFile.ExtractToDirectory(fs, extractDir, true);
                }
                TryDeleteFile(tar);
                MarkPendingDecrypted(work);
                Audit.Log("open", item.Name + "|ok|" + item.Id[..8]);
                return extractDir;
            }

            string safeName = SafeLeafName(item.Name);
            string dest = Path.Combine(work, safeName);
            DecryptToFile(item.ContainerPath, dest, expected, item.Id, item.OriginalPath, false, ct);
            MarkPendingDecrypted(work);
            Audit.Log("open", item.Name + "|ok|" + item.Id[..8]);
            return dest;
        }
        catch (Exception ex)
        {
            // 未认证明文不留在磁盘上
            TryDeleteDirectory(work);
            Audit.Log("open", item.Name + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    /// <summary>直接按 .fvlock 文件打开：不依赖索引，先读容器元数据再解密到临时目录。</summary>
    public string OpenProtectedContainer(string containerPath, out bool isDirectory,
        CancellationToken ct = default)
    {
        EnsureCurrentConfig();
        VaultItem item = BuildProtectedItem(containerPath, ct);
        return Open(item, out isDirectory, ct);
    }

    /// <summary>直接按 .fvlock 文件恢复到元数据记录的原路径；不依赖索引。</summary>
    public RestoreResult RestoreProtectedContainer(string containerPath, CancellationToken ct = default)
    {
        EnsureCurrentConfig();
        VaultItem item = BuildProtectedItem(containerPath, ct);
        RestoreResult? result = null;
        try
        {
            Store.WithGlobalLock(() => result = RestoreCore(item, ct, false));
            return result!;
        }
        catch (Exception ex)
        {
            Audit.Log("restore", item.Name + "|direct-fail|" + ex.GetType().Name);
            throw;
        }
    }

    private VaultItem BuildProtectedItem(string containerPath, CancellationToken ct)
    {
        string full = Normalize(containerPath);
        if (!File.Exists(full))
            throw new FileNotFoundException("找不到密码保护文件：" + full);
        if (!full.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不是 FolderVault 的 .fvlock 密码保护文件。");

        using var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        using var sink = new FrameStripStream(Stream.Null);
        Crypto.DecryptStream(input, sink, EncKey, MacKey, out byte[] hash, ct);

        ContainerMeta meta = sink.Meta ?? throw new CryptographicException("容器元数据缺失或损坏。");
        // 后续流程会用 Id 的前 8 位构造临时目录名；这里必须先确认它是合法 GUID，
        // 否则损坏/旧格式容器会抛 ArgumentOutOfRangeException 而不是可读的错误。
        if (!Guid.TryParseExact(meta.Id, "N", out _))
            throw new CryptographicException("容器元数据中的操作 ID 非法，无法打开或恢复。");
        if (string.IsNullOrWhiteSpace(meta.Name) || !Path.IsPathFullyQualified(meta.OriginalPath))
            throw new CryptographicException("容器缺少可用的原文件名或原路径。");

        return new VaultItem
        {
            Id = meta.Id,
            Name = meta.Name,
            OriginalPath = meta.OriginalPath,
            IsDirectory = meta.IsDirectory,
            Size = meta.Size,
            HiddenAt = meta.HiddenAt,
            ContainerPath = full,
            Sha256 = Convert.ToBase64String(hash),
            Protected = true
        };
    }

    public void Launch(string target, bool isDirectory)
    {
        if (isDirectory)
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + target + "\"", UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
    }

    private static readonly string[] ReservedDeviceNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static string SafeLeafName(string name)
    {
        string leaf = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(leaf)) leaf = "item";
        foreach (char c in Path.GetInvalidFileNameChars())
            leaf = leaf.Replace(c, '_');

        // Windows 保留设备名（CON/NUL/COM1…）即使带扩展名也不能作为普通文件名
        string stem = leaf.Split('.')[0].TrimEnd(' ', '.');
        if (ReservedDeviceNames.Any(x => string.Equals(x, stem, StringComparison.OrdinalIgnoreCase)))
            leaf = "_" + leaf;

        leaf = leaf.TrimEnd(' ', '.');
        return leaf.Length == 0 ? "item" : leaf;
    }

    // ---------- 临时目录清理 ----------

    /// <summary>用户选择"保留临时副本"时写入的标记；带标记的目录不再被自动清理。</summary>
    public const string KeepMarker = "keep-open.txt";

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
                if (File.Exists(Path.Combine(dir, KeepMarker))) continue;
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
                File.WriteAllText(Path.Combine(p, KeepMarker),
                    "保留的临时明文副本。删除本文件后，下次启动 FolderVault 会重新尝试清理。" +
                    Environment.NewLine);
                kept.Add(p);
                Audit.Log("cleanup", "user-keep|" + Path.GetFileName(p));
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

            if (File.Exists(Path.Combine(e.Path, KeepMarker)))
            {
                Audit.Log("cleanup", "skip-kept|" + Path.GetFileName(e.Path));
                continue;
            }

            // 解密后被外部编辑过的副本默认保留：里面可能有用户尚未保存的新内容
            if (LooksEdited(e.Path, e))
            {
                failed++;
                keep.Add(e);
                Audit.Log("cleanup", "keep-edited|" + Path.GetFileName(e.Path));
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
                Audit.Log("cleanup", "fail|" + Path.GetFileName(e.Path));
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

                if (File.Exists(Path.Combine(dir, KeepMarker)))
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

    /// <summary>锁定时把密钥从内存里抹掉。</summary>
    public void Forget()
    {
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

    // ---------- 底层工具 ----------

    private static string Normalize(string path)
    {
        string full = Path.GetFullPath(path.Trim().Trim('"'));
        // 8.3 短名（如 PROGRA~1）不展开就能绕过系统目录黑名单
        full = PathSafety.ExpandLongPath(full);
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static readonly string[] BlockedTrees =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    };

    /// <summary>把卷根记进配置：改密时据此发现"曾用过但当前离线"的磁盘，避免漏掉未入索引的容器。</summary>
    private static void RememberVolume(string fullPath)
    {
        try
        {
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return;

            var cfg = Store.LoadConfig(out _);
            if (cfg == null) return;
            cfg.KnownVolumes ??= new List<string>();
            if (cfg.KnownVolumes.Any(x => string.Equals(x, root, StringComparison.OrdinalIgnoreCase))) return;

            cfg.KnownVolumes.Add(root);
            Store.SaveConfig(cfg);
        }
        catch (Exception)
        {
            // 记录失败不阻塞隐藏；改密守卫仍有索引检查兜底
            Audit.Log("hide", "volume-ledger-fail");
        }
    }

    private static string Validate(string full)
    {
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("找不到该项目：" + full);

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("不支持网络路径。");

        // 符号链接/联接点会绕过路径黑名单，也会让打包过程冲进目标目录（甚至成环）。
        // 必须在解析最终路径之前检查，否则最终组件会被悄悄解析成目标而失去拒绝语义。
        PathSafety.EnsureNoReparsePoint(full);

        // 取得真实最终路径后统一做黑名单与同卷判断，防止中间目录联接或 8.3 短名绕过
        if (PathSafety.TryGetFinalPath(full, out string realPath))
        {
            realPath = realPath.Trim();
            if (realPath.Length > 3)
                realPath = realPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (realPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("不支持网络路径。");
            if (Path.IsPathFullyQualified(realPath))
            {
                PathSafety.EnsureNoReparsePoint(realPath);
                full = realPath;
            }
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(root.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏磁盘根目录。");

        // 只支持本机固定磁盘；映射网络盘、可移动盘与重建扫描范围保持一致
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            throw new InvalidOperationException("仅支持隐藏本机固定磁盘上的项目（当前为 " +
                                                drive.DriveType + "）。");

        if (string.Equals(full, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏用户主目录本身。");

        if (IsUserLibraryRoot(full))
            throw new InvalidOperationException(
                "这是 Windows 的用户库目录（" + Path.GetFileName(full) + "）。整个藏起来会让桌面或资源管理器" +
                "突然空掉，其他程序也可能找不到默认保存位置。请改为隐藏其中的具体文件或子文件夹。");

        foreach (var tree in BlockedTrees)
        {
            if (string.IsNullOrEmpty(tree)) continue;
            var t = tree.TrimEnd('\\');
            if (full.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, t, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("系统目录不允许隐藏：" + tree);
        }

        if (full.IndexOf(Path.DirectorySeparatorChar + AppPaths.VaultDirName, StringComparison.OrdinalIgnoreCase) >= 0 ||
            Path.GetFileName(full).Equals(AppPaths.VaultDirName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏保险箱自身的数据目录。");

        // 不能把程序自己所在的目录（或它的上级）藏起来：运行中的 exe 会被移走，
        // 快捷方式、右键菜单和本次会话立刻失效，而且现场很难自救。
        string exeDir = (AppContext.BaseDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        if (exeDir.Length > 0 &&
            (string.Equals(full, exeDir, StringComparison.OrdinalIgnoreCase) ||
             exeDir.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                "不能隐藏 FolderVault 自己所在的目录（或它的上级目录）：" + exeDir +
                "。请先把程序移到别的位置，或只隐藏该目录下的具体文件。");

        string leaf = Path.GetFileName(full);
        if (leaf.StartsWith("~fv~", StringComparison.OrdinalIgnoreCase) ||
            leaf.StartsWith(".fv_restore_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏 FolderVault 自身的暂存项目。");
        if (leaf.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("这是密码保护文件，请直接打开或恢复，不要再次隐藏/加密。");

        return full;
    }

    /// <summary>
    /// 桌面、文档、下载、图片、音乐、视频、收藏夹、OneDrive 这些"用户库"的根目录不参与隐藏：
    /// 一次误操作就会让整个桌面/资源管理器空掉，且很多程序依赖这些默认路径。
    /// </summary>
    private static bool IsUserLibraryRoot(string full)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) return false;

        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.Desktop,
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic,
                     Environment.SpecialFolder.MyVideos,
                     Environment.SpecialFolder.Favorites
                 })
        {
            string path;
            try { path = Environment.GetFolderPath(folder); }
            catch (Exception) { continue; }
            if (string.IsNullOrEmpty(path)) continue;
            if (string.Equals(full, path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return true;
        }

        foreach (string name in new[] { "Downloads", "OneDrive" })
        {
            string path = Path.Combine(profile, name).TrimEnd('\\');
            if (string.Equals(full, path, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private byte[] EncryptPathToContainer(string srcPath, string containerPath, ContainerMeta meta, bool isDir,
        CancellationToken ct)
    {
        byte[] frame = ContainerMeta.BuildFrame(meta);

        using var output = new FileStream(containerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.WriteThrough);
        using (var writer = new CryptoContainerWriter(output, EncKey, MacKey, ct))
        {
            writer.Write(frame, 0, frame.Length);

            if (isDir)
            {
                // tar 直接写进加密流：磁盘上不再出现明文中间文件
                WriteDirectoryToTar(srcPath, writer, ct);
            }
            else
            {
                using var input = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
                byte[] buf = new byte[81920];
                int n;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.Write(buf, 0, n);
                }
            }

            writer.Finish();
            output.Flush(true);

            if (writer.PlainHash.Length != 32) throw new CryptographicException("无法计算明文哈希。");
            return writer.PlainHash;
        }
    }

    /// <summary>
    /// 自行递归打包：文件与目录都检查重解析点/EFS，访问失败或超过上限直接中止，
    /// 不再用 TarFile.CreateFromDirectory 的静默跳过语义。
    /// </summary>
    private static void WriteDirectoryToTar(string root, Stream destination, CancellationToken ct)
    {
        using var tar = new TarWriter(destination, TarEntryFormat.Pax, true);

        var stack = new Stack<(string Full, string Rel)>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            stack.Push((entry, Path.GetFileName(entry)));

        int guard = 0;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (full, rel) = stack.Pop();
            if (++guard > 200_000)
                throw new InvalidOperationException("目录条目超过 200000 个，已中止隐藏。");

            FileAttributes attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("目录内含符号链接/联接点，无法安全打包：" + full +
                                                    PathSafety.ReparseAdvice);
            if ((attrs & FileAttributes.Encrypted) != 0)
                throw new NotSupportedException("不支持 EFS 加密项目，请先解密：" + full);

            if ((attrs & FileAttributes.Directory) != 0)
            {
                var dirEntry = new PaxTarEntry(TarEntryType.Directory, rel + "/")
                {
                    ModificationTime = Directory.GetLastWriteTimeUtc(full)
                };
                tar.WriteEntry(dirEntry);
                foreach (var child in Directory.EnumerateFileSystemEntries(full))
                    stack.Push((child, rel + "/" + Path.GetFileName(child)));
            }
            else
            {
                tar.WriteEntry(full, rel);
            }
        }
    }

    private void VerifyContainer(string container, byte[] expectedHash, string? expectedId = null,
        string? expectedOriginal = null, bool? expectedIsDir = null, CancellationToken ct = default)
    {
        using var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        using var sink = new FrameStripStream(Stream.Null);
        Crypto.DecryptStream(input, sink, EncKey, MacKey, out var hash, ct);

        ValidateMetaBinding(sink.Meta, expectedId, expectedOriginal, expectedIsDir);
        if (expectedHash.Length > 0 && !CryptographicOperations.FixedTimeEquals(hash, expectedHash))
            throw new CryptographicException("数据校验失败，文件可能已损坏。");
    }

    private ContainerMeta? DecryptToFile(string container, string dest, byte[] expectedHash,
        string? expectedId = null, string? expectedOriginal = null, bool? expectedIsDir = null,
        CancellationToken ct = default)
    {
        try
        {
            using (var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
            using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            using (var strip = new FrameStripStream(output))
            {
                Crypto.DecryptStream(input, strip, EncKey, MacKey, out var hash, ct);
                strip.Flush();
                output.Flush(true);

                ValidateMetaBinding(strip.Meta, expectedId, expectedOriginal, expectedIsDir);
                if (expectedHash.Length > 0 && !CryptographicOperations.FixedTimeEquals(hash, expectedHash))
                    throw new CryptographicException("数据校验失败，文件可能已损坏。");
                return strip.Meta;
            }
        }
        catch
        {
            // 流式解密会在 HMAC 校验通过前写出明文字节：失败时这里必须删掉半截明文。
            // 句柄已在 using 块退出时关闭，所以此时删得掉；调用方还会删除整个工作目录，这是第二道保险。
            TryDeleteFile(dest);
            throw;
        }
    }

    private static void ValidateMetaBinding(ContainerMeta? meta, string? expectedId,
        string? expectedOriginal, bool? expectedIsDir)
    {
        if (meta == null) throw new CryptographicException("容器元数据缺失或损坏。");
        if (expectedId != null && !string.Equals(meta.Id, expectedId, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("容器与索引记录不匹配。");
        if (expectedOriginal != null &&
            !string.Equals(Path.GetFullPath(meta.OriginalPath), Path.GetFullPath(expectedOriginal),
                StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("容器与原路径记录不匹配。");
        if (expectedIsDir.HasValue && meta.IsDirectory != expectedIsDir.Value)
            throw new CryptographicException("容器类型与索引记录不匹配。");
    }

    private static bool IsVolumeReady(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return false;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            return new DriveInfo(root).IsReady;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static byte[] ExpectedHash(VaultItem item)
    {
        if (string.IsNullOrEmpty(item.Sha256)) return Array.Empty<byte>();
        byte[] hash;
        try { hash = Convert.FromBase64String(item.Sha256); }
        catch (FormatException) { throw new InvalidDataException("索引中的哈希字段损坏，请从容器重建索引。"); }
        if (hash.Length != 32) throw new InvalidDataException("索引中的哈希长度非法，请从容器重建索引。");
        return hash;
    }

    // ---------- 源快照 ----------

    private sealed record EntryState(bool IsDirectory, long Length, DateTime LastWriteUtc);

    private sealed class SourceSnapshot
    {
        public bool IsDirectory;
        public long Length;
        public DateTime LastWriteUtc;
        public long TotalSize;
        public Dictionary<string, EntryState> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SecuritySnapshot Security { get; } = new();
    }

    private static SourceSnapshot CaptureSource(string root, bool isDir, bool captureSecurity,
        List<string> warnings, CancellationToken ct = default)
    {
        var snap = new SourceSnapshot { IsDirectory = isDir };

        FileAttributes rootAttrs = File.GetAttributes(root);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("不支持符号链接或目录联接，请先处理成真实文件/目录。" +
                                                PathSafety.ReparseAdvice);
        if ((rootAttrs & FileAttributes.Encrypted) != 0)
            throw new NotSupportedException("不支持 EFS 加密项目，请先解密后再隐藏。");

        if (captureSecurity)
        {
            snap.Security.RootSddl = SecurityUtil.GetSddl(root, isDir);
            if (string.IsNullOrEmpty(snap.Security.RootSddl))
                warnings.Add("未能读取原项目的安全描述符，还原后将按目标目录继承权限。");
        }

        if (!isDir)
        {
            var fi = new FileInfo(root);
            snap.Length = fi.Length;
            snap.LastWriteUtc = fi.LastWriteTimeUtc;
            snap.TotalSize = fi.Length;
            return snap;
        }

        int guard = 0;
        int securityMissing = 0;
        var stack = new Stack<(string Full, string Rel)>();
        foreach (var entry in EnumerateDirectory(root))
            stack.Push((entry, Path.GetFileName(entry)));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (full, rel) = stack.Pop();
            if (++guard > 200_000)
                throw new InvalidOperationException("目录条目超过 200000 个，已中止隐藏。");

            FileAttributes attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("目录内含符号链接/联接点，无法安全打包：" + full +
                                                    PathSafety.ReparseAdvice);
            if ((attrs & FileAttributes.Encrypted) != 0)
                throw new NotSupportedException("不支持 EFS 加密项目，请先解密：" + full);

            bool d = (attrs & FileAttributes.Directory) != 0;
            if (d)
            {
                snap.Entries[rel] = new EntryState(true, 0, Directory.GetLastWriteTimeUtc(full));
                foreach (var child in EnumerateDirectory(full))
                    stack.Push((child, rel + "/" + Path.GetFileName(child)));
            }
            else
            {
                var fi = new FileInfo(full);
                snap.Entries[rel] = new EntryState(false, fi.Length, fi.LastWriteTimeUtc);
                snap.TotalSize += fi.Length;
            }

            if (captureSecurity)
            {
                string sddl = SecurityUtil.GetSddl(full, d);
                if (string.IsNullOrEmpty(sddl)) securityMissing++;
                else snap.Security.Entries[rel] = sddl;
            }
        }

        if (captureSecurity && securityMissing > 0)
            warnings.Add(securityMissing + " 个子项未能读取安全描述符，还原后这些子项将按父目录继承权限。");

        return snap;
    }

    private static IEnumerable<string> EnumerateDirectory(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).ToList();
        }
        catch (Exception ex)
        {
            throw new IOException("无法读取目录（可能权限不足或设备未就绪）：" + dir, ex);
        }
    }

    private static void VerifySourceUnchanged(SourceSnapshot before, string pending, bool isDir,
        CancellationToken ct = default)
    {
        var dummy = new List<string>();
        SourceSnapshot after = CaptureSource(pending, isDir, false, dummy, ct);

        if (!isDir)
        {
            if (after.Length != before.Length || after.LastWriteUtc != before.LastWriteUtc)
                throw new IOException("源文件在隐藏过程中被修改，已取消本次隐藏并保留原文件。");
            return;
        }

        if (after.Entries.Count != before.Entries.Count)
            throw new IOException("源目录在隐藏过程中有文件新增或删除，已取消本次隐藏并保留原目录。");

        foreach (var kv in before.Entries)
        {
            if (!after.Entries.TryGetValue(kv.Key, out var now))
                throw new IOException("源目录在隐藏过程中有文件被删除，已取消本次隐藏并保留原目录。");
            if (now.IsDirectory != kv.Value.IsDirectory ||
                now.Length != kv.Value.Length ||
                now.LastWriteUtc != kv.Value.LastWriteUtc)
                throw new IOException("源目录在隐藏过程中被修改（" + kv.Key + "），已取消本次隐藏并保留原目录。");
        }
    }

    // ---------- 崩溃恢复 ----------

    public RecoveryReport RecoverAll()
    {
        RecoveryReport? report = null;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            report = RecoverAllCore();
        });
        return report!;
    }

    /// <summary>兼容旧调用：返回是否执行了至少一项恢复动作。</summary>
    public bool RecoverJournal() => RecoverAll().Recovered > 0;

    private RecoveryReport RecoverAllCore()
    {
        var report = new RecoveryReport();
        var records = Journal.LoadAll(EncKey, MacKey, out var corrupt);
        report.Corrupt.AddRange(corrupt);
        foreach (var c in corrupt)
            Audit.Log("recover", "corrupt-journal|" + c);

        var legacy = Journal.LoadLegacy();
        if (legacy != null)
        {
            try
            {
                // 先迁移到加密的独立日志，再删除明文旧日志；迁移失败则保留旧日志并报告
                Journal.Save(legacy, EncKey, MacKey);
                Journal.DeleteLegacy();
                records.Add(legacy);
            }
            catch (Exception)
            {
                report.AddConflict("检测到旧格式恢复日志，但无法迁移为加密日志，已原样保留：" +
                                   Path.Combine(AppPaths.Root, "journal.json"));
                Audit.Log("recover", "legacy-journal-migrate-fail");
            }
        }
        else if (File.Exists(Path.Combine(AppPaths.Root, "journal.json")))
        {
            report.AddConflict("旧格式恢复日志存在但无法解析，已原样保留：" +
                               Path.Combine(AppPaths.Root, "journal.json"));
            Audit.Log("recover", "legacy-journal-corrupt");
        }

        foreach (var rec in records)
        {
            try
            {
                // 另一进程仍在执行的操作绝不碰
                if (rec.OwnerPid != Environment.ProcessId && Journal.IsOwnerAlive(rec))
                {
                    report.AddConflict("另一个 FolderVault 实例正在处理 " + rec.Name + "，已跳过。");
                    continue;
                }

                switch (rec.Kind)
                {
                    case Journal.KindHide:
                        RecoverHide(rec, report);
                        break;
                    case Journal.KindRestore:
                        RecoverRestore(rec, report);
                        break;
                    case Journal.KindDelete:
                        RecoverDelete(rec, report);
                        break;
                    default:
                        report.AddConflict("未知的恢复日志类型：" + rec.Kind);
                        break;
                }
            }
            catch (Exception ex)
            {
                report.AddConflict("恢复 " + rec.Name + " 时失败：" + ex.Message);
                Audit.Log("recover", "exception|" + rec.Kind + "|" + ex.GetType().Name);
            }
        }

        CleanupContainerParts();
        return report;
    }

    private void RecoverHide(RecoveryRecord rec, RecoveryReport report)
    {
        if (!BindHideRecord(rec, out string reason))
        {
            report.AddConflict("隐藏日志与容器/暂存路径不匹配，已保留现场：" + reason);
            Audit.Log("recover", "hide|bind-fail");
            return;
        }

        if (rec.Phase == "conflict")
        {
            report.AddConflict("上次隐藏在提交后检测到源项目继续变化，容器与暂存副本均已保留：" +
                               "原路径 " + rec.Original + "；暂存 " + rec.Pending);
            Audit.Log("recover", rec.Name + "|conflict-hold");
            return;
        }

        if (rec.Phase == "rollback-pending" && TryRecoverRollbackPending(rec, report))
            return;

        bool pendingExists = File.Exists(rec.Pending) || Directory.Exists(rec.Pending);
        byte[]? actualHash = null;
        ContainerMeta? meta = null;

        if (File.Exists(rec.Container))
        {
            try
            {
                using var input = new FileStream(rec.Container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
                using var sink = new FrameStripStream(Stream.Null);
                Crypto.DecryptStream(input, sink, EncKey, MacKey, out var actual);
                actualHash = actual;
                meta = sink.Meta;
            }
            catch (Exception)
            {
                actualHash = null;
            }
        }

        bool hashOk = actualHash != null;
        if (hashOk && !string.IsNullOrEmpty(rec.Sha256))
        {
            try
            {
                byte[] expected = Convert.FromBase64String(rec.Sha256);
                hashOk = expected.Length == 32 && CryptographicOperations.FixedTimeEquals(actualHash!, expected);
            }
            catch (FormatException) { hashOk = false; }
        }

        bool metaOk = meta != null &&
                      string.Equals(meta.Id, rec.Id, StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(Path.GetFullPath(meta.OriginalPath), Path.GetFullPath(rec.Original),
                          StringComparison.OrdinalIgnoreCase) &&
                      meta.IsDirectory == rec.IsDirectory;

        if (hashOk)
        {
            if (!metaOk)
            {
                // 容器本身能通过 HMAC，但元数据与日志不一致：可能是日志/容器错配，
                // 绝不能把它当成“容器损坏”去删除或回滚，必须保留现场。
                report.AddConflict("恢复日志与容器元数据不匹配，已保留容器和暂存项目：" + rec.Name);
                Audit.Log("recover", rec.Name + "|meta-mismatch");
                return;
            }

            var item = Items.FirstOrDefault(x => string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
            if (item == null)
            {
                item = new VaultItem
                {
                    Id = rec.Id,
                    Name = rec.Name,
                    OriginalPath = rec.Original,
                    IsDirectory = rec.IsDirectory,
                    Size = rec.Size,
                    HiddenAt = rec.HiddenAt,
                    ContainerPath = rec.Container,
                    Sha256 = Convert.ToBase64String(actualHash!),
                    Protected = rec.Protected,
                    PendingPath = pendingExists ? rec.Pending : ""
                };
                AddItem(item);
                Persist();
            }

            if (pendingExists)
            {
                if (TryDeletePath(rec.Pending, rec.IsDirectory))
                {
                    item.PendingPath = "";
                    TouchItem(item);
                    Persist();
                }
                else
                {
                    report.AddConflict("容器完好但暂存副本无法删除，已保留索引记录：" + rec.Pending);
                }
            }

            Journal.Clear(rec);
            report.RecoveredOne("已完成隐藏提交：" + rec.Name);
            Audit.Log("recover", rec.Name + "|commit");
            return;
        }

        // 容器不可用：还原原件，绝不覆盖已存在的同名项目
        if (pendingExists)
        {
            if (!IsVolumeReady(rec.Container))
            {
                report.AddConflict("容器所在磁盘当前不可用，已保留暂存副本与索引，请接回磁盘后再启动恢复：" + rec.Name);
                Audit.Log("recover", rec.Name + "|rollback-volume-offline");
                return;
            }

            if (File.Exists(rec.Original) || Directory.Exists(rec.Original))
            {
                report.AddConflict("容器不可用，且原位置已有同名项目。暂存副本保留在：" + rec.Pending +
                                   "；原路径：" + rec.Original);
                Audit.Log("recover", rec.Name + "|conflict");
                return;
            }

            try
            {
                MoveTo(rec.Pending, rec.Original, rec.IsDirectory);
                TryDeleteFile(rec.Container);
                DeleteContainerParts(rec.Container);
                DropStaleIndexRecord(rec);
                Journal.Clear(rec);
                report.RecoveredOne("已把未完成隐藏的原项目放回：" + rec.Name);
                Audit.Log("recover", rec.Name + "|rollback");
            }
            catch (Exception ex)
            {
                report.AddConflict("无法把暂存项目放回原位置：" + rec.Pending + "（" + ex.Message + "）");
                Audit.Log("recover", rec.Name + "|rollback-fail");
            }
            return;
        }

        // 容器缺失、暂存不存在、原项目已在原位：回滚其实已经完成，只剩索引孤儿记录。
        // 必须确认卷已就绪，否则"磁盘没接回"会被误判成容器丢失并删掉索引。
        if (!File.Exists(rec.Container) && IsVolumeReady(rec.Container) &&
            (File.Exists(rec.Original) || Directory.Exists(rec.Original)))
        {
            try
            {
                DropStaleIndexRecord(rec);
                DeleteContainerParts(rec.Container);
                Journal.Clear(rec);
                report.RecoveredOne("已清理失效索引记录（原项目已在原位）：" + rec.Name);
                Audit.Log("recover", rec.Name + "|stale-index-cleared");
                return;
            }
            catch (Exception ex)
            {
                report.AddConflict("清理失效索引记录失败：" + rec.Name + "（" + ex.Message + "）");
                Audit.Log("recover", rec.Name + "|stale-index-clear-fail");
                return;
            }
        }

        // 暂存不存在、容器也无效：没有可自动安全恢复的动作，必须报告
        report.AddConflict("容器已损坏且暂存项目不存在，无法自动恢复：" + rec.Name);
        Audit.Log("recover", rec.Name + "|lost");
    }

    /// <summary>回滚失败后重启：原项目已回位时，删掉可能残留的容器与失效索引记录。</summary>
    private bool TryRecoverRollbackPending(RecoveryRecord rec, RecoveryReport report)
    {
        bool originalExists = File.Exists(rec.Original) || Directory.Exists(rec.Original);
        bool pendingExists = File.Exists(rec.Pending) || Directory.Exists(rec.Pending);

        if (!originalExists && pendingExists)
        {
            try
            {
                MoveTo(rec.Pending, rec.Original, rec.IsDirectory);
                pendingExists = false;
                originalExists = true;
            }
            catch (Exception ex)
            {
                report.AddConflict("无法把暂存项目放回原位置：" + rec.Pending + "（" + ex.Message + "）");
                Audit.Log("recover", rec.Name + "|rollback-pending-move-fail");
                return true;
            }
        }

        // 原项目状态不明时交给通用逻辑判断，避免误删仅存的容器
        if (!originalExists) return false;

        // 卷离线时不能把"读不到容器"当成"容器已删除"
        if (!IsVolumeReady(rec.Container))
        {
            report.AddConflict("容器所在磁盘当前不可用，已保留索引与恢复日志，请接回磁盘后再启动：" + rec.Name);
            Audit.Log("recover", rec.Name + "|rollback-pending-volume-offline");
            return true;
        }

        TryDeleteFile(rec.Container);
        DeleteContainerParts(rec.Container);
        DropStaleIndexRecord(rec);

        if (pendingExists)
        {
            report.AddConflict("索引回滚已收尾，但原位置与暂存同时存在，请人工核对：" + rec.Pending);
            Audit.Log("recover", rec.Name + "|rollback-pending-leftover");
            return true;
        }

        Journal.Clear(rec);
        report.RecoveredOne("已完成隐藏失败回滚的索引收尾：" + rec.Name);
        Audit.Log("recover", rec.Name + "|rollback-pending");
        return true;
    }

    /// <summary>撤掉磁盘索引中指向已删除容器的记录；没有记录时不写盘。</summary>
    private void DropStaleIndexRecord(RecoveryRecord rec)
    {
        var stale = Items.FirstOrDefault(x => string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
        if (stale == null) return;
        RemoveItem(stale);
        Persist();
    }

    private static bool BindHideRecord(RecoveryRecord rec, out string reason)
    {
        reason = "";
        if (!Guid.TryParseExact(rec.Id, "N", out _)) { reason = "操作 ID 非法"; return false; }

        string expectedPendingName = "~fv~" + rec.Id + ".pending";
        if (!string.Equals(Path.GetFileName(rec.Pending), expectedPendingName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "暂存文件名与 ID 不匹配";
            return false;
        }
        if (!string.Equals(Path.GetDirectoryName(rec.Pending), Path.GetDirectoryName(rec.Original),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "暂存路径与原路径不在同一目录";
            return false;
        }

        string expectedContainer = rec.Protected
            ? rec.Original + ".fvlock"
            : Path.Combine(AppPaths.VaultDirFor(rec.Original), rec.Id + ".fv");
        if (!string.Equals(Path.GetFullPath(rec.Container), Path.GetFullPath(expectedContainer),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "容器路径与 ID/磁盘不匹配";
            return false;
        }

        return true;
    }

    private void RecoverRestore(RecoveryRecord rec, RecoveryReport report)
    {
        if (!ValidateStoredContainer(rec, out string containerReason))
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复日志的容器路径非法，已保留现场：" + containerReason);
            Audit.Log("recover", rec.Name + "|restore-bind-fail");
            return;
        }

        if (string.IsNullOrEmpty(rec.Target) || !Path.IsPathFullyQualified(rec.Target))
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复日志缺少合法的目标路径，已保留现场：" + rec.Name);
            Audit.Log("recover", rec.Name + "|restore-target-invalid");
            return;
        }

        if (!string.IsNullOrEmpty(rec.WorkDir))
        {
            string? workParent = Path.GetDirectoryName(rec.WorkDir);
            string? targetParent = Path.GetDirectoryName(rec.Target);
            bool safeWork = string.Equals(workParent, targetParent, StringComparison.OrdinalIgnoreCase) &&
                            Path.GetFileName(rec.WorkDir).Contains(".fv_restore_", StringComparison.OrdinalIgnoreCase);
            if (!safeWork)
            {
                report.AddConflict("恢复日志的工作目录不在目标目录内，已拒绝删除：" + rec.WorkDir);
                Audit.Log("recover", rec.Name + "|restore-work-invalid");
                return;
            }
        }

        bool targetExists = File.Exists(rec.Target) || Directory.Exists(rec.Target);

        if (rec.Phase == "conflict")
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("上次恢复在收尾时发现目标内容与容器记录不一致，已保留容器与索引：" + rec.Target);
            Audit.Log("recover", rec.Name + "|restore-conflict-hold");
            return;
        }

        if (rec.Phase is "moved" or "delete-pending")
        {
            if (!targetExists)
            {
                DeleteRestoreWork(rec.WorkDir);
                report.AddConflict("恢复日志显示明文已落地，但目标不存在：" + rec.Target);
                Audit.Log("recover", rec.Name + "|restore-target-missing");
                return;
            }

            // 目标可能已被用户移走/替换成无关项目：核对不上就保留容器，绝不按"已完成"收尾
            if (!TargetMatchesRecord(rec))
            {
                DeleteRestoreWork(rec.WorkDir);
                try
                {
                    rec.Phase = "conflict";
                    Journal.Save(rec, EncKey, MacKey);
                }
                catch (Exception) { }
                report.AddConflict("恢复目标内容与容器记录不一致（可能被移动或替换），已保留容器与索引：" + rec.Target);
                Audit.Log("recover", rec.Name + "|restore-target-mismatch");
                return;
            }

            // 明文已在目标，工作目录里的 tar/临时副本不再需要；先删掉再动索引
            DeleteRestoreWork(rec.WorkDir);

            if (File.Exists(rec.Container))
            {
                if (!TryDeleteFile(rec.Container))
                {
                    report.AddConflict("明文已恢复，但容器仍无法删除：" + rec.Container);
                    return;
                }
            }

            var item = Items.FirstOrDefault(x => string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                RemoveItem(item);
                Persist();
            }

            Journal.Clear(rec);
            report.RecoveredOne("已完成恢复收尾：" + rec.Name);
            Audit.Log("recover", rec.Name + "|restore-commit");
            return;
        }

        // start 阶段：目标已出现说明可能已经完成移动，但无法与无关同名文件区分，保留现场
        if (targetExists)
        {
            DeleteRestoreWork(rec.WorkDir);
            report.AddConflict("恢复操作在提交前中断，目标位置已有项目，无法判断是否为本程序所写：" + rec.Target);
            Audit.Log("recover", rec.Name + "|restore-conflict");
            return;
        }

        DeleteRestoreWork(rec.WorkDir);
        Journal.Clear(rec);
        report.RecoveredOne("已清除未完成的恢复工作目录：" + rec.Name);
        Audit.Log("recover", rec.Name + "|restore-rollback");
    }

    /// <summary>
    /// 校验目标位置的内容是否确实是本程序恢复出来的：文件用大小 + SHA256，
    /// 目录用文件总大小。不一致时保留容器，避免把唯一副本当垃圾收尾。
    /// </summary>
    private static bool TargetMatchesRecord(RecoveryRecord rec)
    {
        if (rec.IsDirectory)
        {
            if (!Directory.Exists(rec.Target)) return false;
            long total = 0;
            int guard = 0;
            try
            {
                var stack = new Stack<string>();
                stack.Push(rec.Target);
                while (stack.Count > 0)
                {
                    string dir = stack.Pop();
                    foreach (var f in Directory.EnumerateFiles(dir))
                    {
                        if (++guard > 200_000) return false;
                        total += new FileInfo(f).Length;
                    }
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        stack.Push(d);
                }
            }
            catch (Exception)
            {
                return false;
            }
            return total == rec.Size;
        }

        if (!File.Exists(rec.Target)) return false;
        var fi = new FileInfo(rec.Target);
        if (fi.Length != rec.Size) return false;
        if (string.IsNullOrEmpty(rec.Sha256)) return true;

        try
        {
            byte[] expected = Convert.FromBase64String(rec.Sha256);
            if (expected.Length != 32) return false;
            using var fs = File.OpenRead(rec.Target);
            byte[] actual = SHA256.HashData(fs);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void DeleteRestoreWork(string work)
    {
        if (string.IsNullOrEmpty(work)) return;
        try
        {
            string name = Path.GetFileName(work);
            if (!name.Contains(".fv_restore_", StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(work))
            {
                ClearReadOnly(work);
                Directory.Delete(work, true);
            }
        }
        catch (Exception) { }
    }

    private void RecoverDelete(RecoveryRecord rec, RecoveryReport report)
    {
        if (!ValidateStoredContainer(rec, out string containerReason))
        {
            report.AddConflict("删除日志的容器路径非法，已保留现场：" + containerReason);
            Audit.Log("recover", rec.Name + "|delete-bind-fail");
            return;
        }

        if (!File.Exists(rec.Container))
        {
            if (!IsVolumeReady(rec.Container))
            {
                report.AddConflict("容器所在磁盘当前不可用，已保留索引与删除日志，请接回磁盘后再启动：" + rec.Name);
                Audit.Log("recover", rec.Name + "|delete-volume-offline");
                return;
            }

            var item = Items.FirstOrDefault(x => string.Equals(x.Id, rec.Id, StringComparison.OrdinalIgnoreCase));
            if (item != null)
            {
                RemoveItem(item);
                Persist();
            }
            Journal.Clear(rec);
            report.RecoveredOne("已完成删除收尾：" + rec.Name);
            Audit.Log("recover", rec.Name + "|delete-commit");
            return;
        }

        if (rec.Phase == "recycled")
        {
            report.AddConflict("删除日志标记为已回收，但容器仍在原位置：" + rec.Container);
            Audit.Log("recover", rec.Name + "|delete-conflict");
            return;
        }

        // 还没真正删除：保留索引，清掉未执行的日志
        Journal.Clear(rec);
        report.RecoveredOne("已取消未执行的彻底删除：" + rec.Name);
        Audit.Log("recover", rec.Name + "|delete-cancel");
    }

    private static bool ValidateStoredContainer(RecoveryRecord rec, out string reason)
    {
        reason = "";
        if (!Path.IsPathFullyQualified(rec.Container))
        {
            reason = "容器路径不是完整路径";
            return false;
        }
        if (!rec.Protected &&
            !string.Equals(Path.GetFileName(rec.Container), rec.Id + ".fv", StringComparison.OrdinalIgnoreCase))
        {
            reason = "容器文件名与操作 ID 不匹配";
            return false;
        }
        if (rec.Protected &&
            !string.Equals(Path.GetFullPath(rec.Container), Path.GetFullPath(rec.Original + ".fvlock"),
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "原位保护容器路径与原路径不匹配";
            return false;
        }
        string? parent = Path.GetDirectoryName(Path.GetFullPath(rec.Container));
        if (!rec.Protected &&
            (parent == null || !string.Equals(Path.GetFileName(parent), AppPaths.VaultDirName,
                StringComparison.OrdinalIgnoreCase) &&
            !IsTestVaultDir(parent)))
        {
            reason = "容器不在保险箱目录内";
            return false;
        }
        if (rec.Protected &&
            (parent == null ||
             !string.Equals(parent, Path.GetDirectoryName(Path.GetFullPath(rec.Original)),
                 StringComparison.OrdinalIgnoreCase)))
        {
            reason = "原位保护容器不在原目录内";
            return false;
        }
        return true;
    }

    private static bool IsTestVaultDir(string dir)
    {
#if FOLDERVAULT_TESTHOOK
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            string expected = Path.GetFullPath(Path.Combine(testRoot!, "vault"));
            return string.Equals(Path.GetFullPath(dir), expected, StringComparison.OrdinalIgnoreCase);
        }
#endif
        return false;
    }

    /// <summary>清理"已提交但没删干净"的历史暂存残留。</summary>
    public void SweepPending(out int failed)
    {
        int failCount = 0;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            bool changed = false;
            foreach (var it in Items.ToList())
            {
                if (string.IsNullOrEmpty(it.PendingPath)) continue;

                try
                {
                    var journal = Journal.Load(it.Id, Journal.KindHide, EncKey, MacKey);
                    if (journal?.Phase == "conflict")
                    {
                        failCount++;
                        Audit.Log("sweep", "conflict-hold|" + it.Id[..8]);
                        continue;
                    }
                }
                catch (Exception)
                {
                    failCount++;
                    Audit.Log("sweep", "journal-unreadable|" + it.Id[..8]);
                    continue;
                }

                if (!File.Exists(it.ContainerPath))
                {
                    failCount++;
                    Audit.Log("sweep", "container-missing|" + it.Id[..8]);
                    continue;
                }

                try
                {
                    byte[] expected = ExpectedHash(it);
                    VerifyContainer(it.ContainerPath, expected, it.Id, it.OriginalPath, it.IsDirectory);
                }
                catch (Exception)
                {
                    failCount++;
                    Audit.Log("sweep", "container-invalid|" + it.Id[..8]);
                    continue;
                }

                if (TryDeletePath(it.PendingPath, it.IsDirectory))
                {
                    it.PendingPath = "";
                    TouchItem(it);
                    changed = true;
                }
                else
                {
                    failCount++;
                    Audit.Log("sweep", "pending-fail|" + it.Id[..8]);
                }
            }

            if (changed)
            {
                try { Persist(); }
                catch (Exception) { failCount++; }
            }
        });
        failed = failCount;
    }

    public void SweepPending()
    {
        SweepPending(out _);
    }

    // ---------- 重建 ----------

    /// <summary>索引丢失时的兜底：扫描各固定磁盘的保险箱目录，从容器头重建记录。</summary>
    public RebuildResult RebuildFromContainers(CancellationToken ct = default,
        IProgress<string>? progress = null)
    {
        RebuildResult? result = null;
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var r = new RebuildResult();

            try
            {
                foreach (var dir in EnumerateVaultDirs())
                {
                    ct.ThrowIfCancellationRequested();

                    List<string> files;
                    try { files = Directory.EnumerateFiles(dir, "*.fv").ToList(); }
                    catch (Exception) { continue; }

                    foreach (var f in files)
                    {
                        ct.ThrowIfCancellationRequested();
                        r.Scanned++;
                        if (r.Scanned % 10 == 0) progress?.Report("已扫描 " + r.Scanned + " 个容器…");

                        var meta = ContainerMeta.Read(f, EncKey, MacKey);
                        if (!IsValidContainerMeta(meta, f))
                        {
                            r.Corrupt++;
                            Audit.Log("rebuild", "corrupt-container");
                            continue;
                        }

                        if (Items.Any(x => string.Equals(x.Id, meta!.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            r.Skipped++;
                            continue;
                        }

                        AddItem(new VaultItem
                        {
                            Id = meta!.Id,
                            Name = meta.Name,
                            OriginalPath = meta.OriginalPath,
                            IsDirectory = meta.IsDirectory,
                            Size = meta.Size,
                            HiddenAt = meta.HiddenAt,
                            ContainerPath = f,
                            Sha256 = "",
                            PendingPath = ""
                        });
                        r.Added++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 取消时把已经扫描出的有效记录安全落盘，避免 UI 显示未提交的“幽灵记录”
                if (r.Added > 0)
                {
                    try { Persist(allowCreateMissing: true); }
                    catch (Exception) { r.Persisted = false; }
                }
                result = r;
                throw;
            }

            if (r.Added > 0 || IndexMissing)
            {
                try { Persist(allowCreateMissing: true); }
                catch (Exception)
                {
                    r.Persisted = false;
                    result = r;
                    throw;
                }
            }

            result = r;
            Audit.Log("rebuild", "scanned=" + r.Scanned + "|added=" + r.Added + "|corrupt=" + r.Corrupt);
        });
        return result!;
    }

    public int RebuildFromContainers(out int scanned)
    {
        var r = RebuildFromContainers();
        scanned = r.Scanned;
        return r.Added;
    }

    private static bool IsValidContainerMeta(ContainerMeta? meta, string containerPath)
    {
        if (meta == null) return false;
        if (!Guid.TryParseExact(meta.Id, "N", out _)) return false;
        if (string.IsNullOrWhiteSpace(meta.Name)) return false;
        if (string.IsNullOrWhiteSpace(meta.OriginalPath) || !Path.IsPathFullyQualified(meta.OriginalPath)) return false;
        if (meta.Size < 0) return false;
        if (!string.Equals(Path.GetFileName(containerPath), meta.Id + ".fv", StringComparison.OrdinalIgnoreCase))
            return false;

        string expectedDir = AppPaths.VaultDirFor(meta.OriginalPath);
        return string.Equals(Path.GetDirectoryName(Path.GetFullPath(containerPath)),
            Path.GetFullPath(expectedDir), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateVaultDirs()
    {
#if FOLDERVAULT_TESTHOOK
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            string testDir = Path.Combine(testRoot!, "vault");
            if (Directory.Exists(testDir)) yield return testDir;
            yield break;
        }
#endif

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception) { yield break; }

        foreach (var drive in drives)
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
            string dir;
            try { dir = Path.Combine(drive.RootDirectory.FullName, AppPaths.VaultDirName); }
            catch (Exception) { continue; }
            if (Directory.Exists(dir)) yield return dir;
        }
    }

    /// <summary>初始化防误覆盖需要看所有已就绪磁盘（含可移动盘上的旧容器）。</summary>
    private static IEnumerable<string> EnumerateAllVaultDirsForInit()
    {
#if FOLDERVAULT_TESTHOOK
        string? testRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        if (!string.IsNullOrWhiteSpace(testRoot))
        {
            string testDir = Path.Combine(testRoot!, "vault");
            if (Directory.Exists(testDir)) yield return testDir;
            yield break;
        }
#endif

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception) { yield break; }

        foreach (var drive in drives)
        {
            DriveType type;
            bool ready;
            string root;
            try
            {
                type = drive.DriveType;
                ready = drive.IsReady;
                root = drive.RootDirectory.FullName;
            }
            catch (Exception) { continue; }

            if (!ready || type is DriveType.Network or DriveType.NoRootDirectory) continue;
            string dir;
            try { dir = Path.Combine(root, AppPaths.VaultDirName); }
            catch (Exception) { continue; }
            if (Directory.Exists(dir)) yield return dir;
        }
    }

    private static void CleanupContainerParts()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (var dir in EnumerateAllVaultDirsForInit())
            {
                IEnumerable<string> parts;
                try { parts = Directory.EnumerateFiles(dir, "*.fv.part.*").ToList(); }
                catch (Exception) { continue; }

                foreach (var f in parts)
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

    private static void DeleteContainerParts(string container)
    {
        try
        {
            string dir = Path.GetDirectoryName(container) ?? "";
            if (dir.Length == 0) return;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(container) + ".part.*"))
                TryDeleteFile(f);
        }
        catch (Exception) { }
    }

    private static bool HasJournalFiles()
    {
        try
        {
            if (File.Exists(Path.Combine(AppPaths.Root, "journal.json"))) return true;
            return Directory.Exists(AppPaths.JournalDir) &&
                   Directory.EnumerateFiles(AppPaths.JournalDir, "*.bin").Any();
        }
        catch (Exception)
        {
            return true;
        }
    }

    // ---------- 文件操作 ----------

    private static void MoveTo(string from, string to, bool isDir)
    {
        if (isDir) Directory.Move(from, to);
        else File.Move(from, to, false);
    }

    private static string MoveFileNoClobber(string source, string plannedTarget)
    {
        string target = plannedTarget;
        string original = plannedTarget;
        for (int i = 0; i < 1000; i++)
        {
            try
            {
                File.Move(source, target, false);
                return target;
            }
            catch (IOException)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    target = MakeUniquePath(original, false);
                    continue;
                }

                if (i < 10)
                {
                    Thread.Sleep(50 * (i + 1));
                    continue;
                }
                throw;
            }
        }
        throw new IOException("目标位置不断出现同名文件，恢复已中止；容器仍完整保留。");
    }

    private static string MoveDirectoryNoClobber(string source, string plannedTarget)
    {
        string target = plannedTarget;
        string original = plannedTarget;
        for (int i = 0; i < 1000; i++)
        {
            try
            {
                Directory.Move(source, target);
                return target;
            }
            catch (IOException)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    target = MakeUniquePath(original, true);
                    continue;
                }

                // 杀软/索引器可能短暂持有新解出的目录句柄；有限重试后仍失败才放弃
                if (i < 10)
                {
                    Thread.Sleep(50 * (i + 1));
                    continue;
                }
                throw;
            }
        }
        throw new IOException("目标位置不断出现同名目录，恢复已中止；容器仍完整保留。");
    }

    private static string MakeUniquePath(string target, bool isDir)
    {
        if (!File.Exists(target) && !Directory.Exists(target)) return target;

        string dir = Path.GetDirectoryName(target) ?? "";
        string name = isDir ? Path.GetFileName(target) : Path.GetFileNameWithoutExtension(target);
        string ext = isDir ? "" : Path.GetExtension(target);

        for (int i = 2; i < 1000; i++)
        {
            string cand = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(cand) && !Directory.Exists(cand)) return cand;
        }

        string fallback = Path.Combine(dir, name + " (" + Guid.NewGuid().ToString("N")[..8] + ")" + ext);
        return fallback;
    }

    private static bool TryDeletePath(string path, bool isDir)
    {
        try
        {
            if (isDir)
            {
                if (Directory.Exists(path)) { ClearReadOnly(path); Directory.Delete(path, true); }
            }
            else if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            return isDir ? !Directory.Exists(path) : !File.Exists(path);
        }
        catch (Exception)
        {
            return isDir ? !Directory.Exists(path) : !File.Exists(path);
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            return !File.Exists(path);
        }
        catch (Exception)
        {
            return !File.Exists(path);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                ClearReadOnly(path);
                Directory.Delete(path, true);
            }
        }
        catch (Exception) { }
    }

    private static void ClearReadOnly(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var a = File.GetAttributes(f);
                    if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }
}
