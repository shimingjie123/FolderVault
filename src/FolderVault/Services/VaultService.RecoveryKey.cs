using System.Security.Cryptography;

namespace FolderVault;

/// <summary>
/// A-03：恢复密钥的设置与找回。
///
/// 与密保问题共用同一个"恢复秘密"（64 字节）：秘密由数据密钥包裹一份（SecretWrappedByDataKey），
/// 数据密钥又由秘密包裹一份（DataKeyWrappedBySecret）。密保答案、恢复密钥各自再包裹这个秘密。
/// 因此两者可以并存、互不覆盖；改密时只需用新数据密钥重新包裹同一份秘密。
/// </summary>
internal sealed partial class VaultService
{
    /// <summary>配置里是否设置了可用的恢复密钥。</summary>
    private static bool HasRecoveryKey(VaultConfig? cfg) =>
        cfg != null &&
        !string.IsNullOrEmpty(cfg.RkSalt) &&
        !string.IsNullOrEmpty(cfg.RkWrappedSecret) &&
        cfg.RkKdfIterations > 0;

    /// <summary>是否已有恢复秘密（密保问题或恢复密钥任一即可）。</summary>
    private static bool HasRecoverySecret(VaultConfig? cfg) =>
        HasSecurityQuestions(cfg) || HasRecoveryKey(cfg);

    /// <summary>未解锁时查询"是否设置过恢复密钥"（只读配置，不需要密码）。</summary>
#if FOLDERVAULT_TESTHOOK
    public static int RecoveryKeyConfigReadCount = 0;
#endif

    public static bool TryGetRecoveryKeyConfigured()
    {
#if FOLDERVAULT_TESTHOOK
        RecoveryKeyConfigReadCount++;
#endif
        try { return HasRecoveryKey(Store.LoadConfig(out _)); }
        catch (Exception) { return false; }
    }

    /// <summary>生成一张新的恢复密钥草稿（不落盘）。用户确认抄写后再调用 <see cref="ApplyRecoveryKey"/>。</summary>
    public static string CreateRecoveryKeyDraft() => RecoveryKey.Generate();

    /// <summary>
    /// 把恢复密钥写入配置。已有密保问题/恢复密钥时复用同一份恢复秘密，只替换"用密钥包裹秘密"这一层；
    /// 都没有时新建秘密，并同时建立"秘密 ↔ 数据密钥"的双向包裹。
    /// </summary>
    public void ApplyRecoveryKey(string code)
    {
        string normalized = RecoveryKey.Normalize(code);
        if (normalized.Length != RecoveryKey.Length)
            throw new InvalidOperationException("恢复密钥格式不正确：应为 12 位（可带分隔符）。");

        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            var cfg = LoadConfigWithLedger();

            bool newSecret = !HasRecoverySecret(cfg);
            byte[] salt = Crypto.NewSalt();
            byte[] key = RecoveryKey.DeriveKey(normalized, salt, Crypto.DefaultIterations);
            byte[]? secret = null;
            byte[]? dataKey = null;
            try
            {
                secret = newSecret
                    ? RandomNumberGenerator.GetBytes(64)
                    : UnwrapSecretByData(cfg, EncKey, MacKey);

                byte[] wrapped = Crypto.EncryptBytes(secret, key[..32], key[32..]);

                cfg.RkSalt = Convert.ToBase64String(salt);
                cfg.RkKdfIterations = Crypto.DefaultIterations;
                cfg.RkWrappedSecret = Convert.ToBase64String(wrapped);
                cfg.RkCreatedAt = DateTime.Now;

                if (newSecret)
                {
                    dataKey = Concat(EncKey, MacKey);
                    cfg.SecretWrappedByDataKey =
                        Convert.ToBase64String(Crypto.EncryptBytes(secret, EncKey, MacKey));
                    cfg.DataKeyWrappedBySecret =
                        Convert.ToBase64String(Crypto.EncryptBytes(dataKey, secret[..32], secret[32..]));
                }

                SaveConfigSealed(cfg);
            }
            finally
            {
                if (dataKey != null) CryptographicOperations.ZeroMemory(dataKey);
                if (secret != null) CryptographicOperations.ZeroMemory(secret);
                CryptographicOperations.ZeroMemory(key);
            }
        });

        Audit.Log("rk", "configured");
    }

    /// <summary>
    /// 用恢复密钥重置主密码。密钥正确时用原数据密钥重新包裹新密码；容器不重加密，
    /// 因此旧密码的旧配置副本仍可能解密旧容器，建议随后再执行一次「修改主密码」。
    /// 返回 false 表示密钥不正确；未设置/数据损坏等致命问题抛异常。
    /// </summary>
    public static bool TryRecoverWithRecoveryKey(string code, string newPassword,
        out VaultService? svc, out string error)
    {
        svc = null;
        error = "";
        bool wrongCode = false;
        VaultService? result = null;

        Store.WithGlobalLock(() =>
        {
            var cfg = Store.LoadConfig(out _)
                      ?? throw new InvalidDataException("配置文件缺失，无法使用恢复密钥找回。");
            if (!HasRecoveryKey(cfg))
                throw new InvalidDataException("此保险箱没有设置恢复密钥，无法使用该方式找回。");

            var rotation = RotationManifest.Load();
            if (rotation != null && !RotationManifest.IsComplete(rotation, cfg))
                throw new InvalidDataException(
                    "检测到未完成的主密码轮换，请先使用原主密码重启完成收尾，再使用恢复密钥找回。");

            byte[]? secret = TryUnwrapSecretByCode(cfg, code, out wrongCode);
            if (secret == null) return;

            try
            {
                byte[] dataKey;
                try
                {
                    dataKey = Crypto.DecryptBytes(
                        Convert.FromBase64String(cfg.DataKeyWrappedBySecret), secret[..32], secret[32..]);
                }
                catch (Exception ex) when (ex is CryptographicException || ex is FormatException ||
                                            ex is InvalidDataException)
                {
                    throw new InvalidDataException(
                        "恢复密钥对应的数据已损坏。请用主密码解锁后，在「工具 → 设置恢复密钥」中重新生成。", ex);
                }

                try
                {
                    if (dataKey.Length != 64)
                        throw new InvalidDataException("恢复密钥对应的数据密钥长度非法。");

                    result = RewrapWithNewPassword(cfg, dataKey, newPassword);
                    Audit.Log("recover-password", "rk|ok");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(dataKey);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        });

        svc = result;
        if (wrongCode) error = "恢复密钥不正确。";
        return result != null;
    }

    private static byte[]? TryUnwrapSecretByCode(VaultConfig cfg, string code, out bool wrongCode)
    {
        wrongCode = false;
        if (RecoveryKey.Normalize(code).Length != RecoveryKey.Length)
        {
            wrongCode = true;
            return null;
        }

        byte[] salt;
        byte[] wrapped;
        try
        {
            salt = Convert.FromBase64String(cfg.RkSalt);
            wrapped = Convert.FromBase64String(cfg.RkWrappedSecret);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("配置中的恢复密钥数据损坏。", ex);
        }

        if (salt.Length != 16)
            throw new InvalidDataException("配置中的恢复密钥参数损坏。");

        byte[] key = RecoveryKey.DeriveKey(code, salt, cfg.RkKdfIterations);
        try
        {
            byte[] secret;
            try
            {
                secret = Crypto.DecryptBytes(wrapped, key[..32], key[32..]);
            }
            catch (Exception ex) when (ex is CryptographicException || ex is InvalidDataException ||
                                        ex is FormatException)
            {
                wrongCode = true;
                return null;
            }

            if (secret.Length != 64)
            {
                CryptographicOperations.ZeroMemory(secret);
                throw new InvalidDataException("配置中的恢复秘密长度非法。");
            }
            return secret;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// 用新主密码包裹同一个数据密钥，写回配置并复用正常解锁流程。
    /// 密保问题、恢复密钥、台账等字段原样带过去——它们不依赖主密码，只依赖数据密钥与恢复秘密。
    /// </summary>
    private static VaultService RewrapWithNewPassword(VaultConfig cfg, byte[] dataKey, string newPassword)
    {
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
            // 换一个新的配置代际：其他已解锁实例会因此停止用旧密钥写数据
            ConfigId = Guid.NewGuid().ToString("N"),
            KnownVolumes = cfg.KnownVolumes ?? new List<string>(),
            ProtectedLedger = cfg.ProtectedLedger,
            LegacyProtectedContainers = cfg.LegacyProtectedContainers,
            ProtectedContainers = cfg.ProtectedContainers == null
                ? new List<ProtectedEntry>()
                : cfg.ProtectedContainers
                    .Select(x => new ProtectedEntry { Id = x.Id, Path = x.Path }).ToList(),
            QaSalt = cfg.QaSalt,
            QaKdfIterations = cfg.QaKdfIterations,
            QaQuestionIds = cfg.QaQuestionIds == null
                ? new List<int>()
                : new List<int>(cfg.QaQuestionIds),
            QaWrappedSecret = cfg.QaWrappedSecret,
            SecretWrappedByDataKey = cfg.SecretWrappedByDataKey,
            DataKeyWrappedBySecret = cfg.DataKeyWrappedBySecret,
            RkSalt = cfg.RkSalt,
            RkKdfIterations = cfg.RkKdfIterations,
            RkWrappedSecret = cfg.RkWrappedSecret,
            RkCreatedAt = cfg.RkCreatedAt,
            CreatedAt = cfg.CreatedAt
        };
        Store.CopyLocationFields(cfg, updated);
        Store.SaveConfig(updated);

        return TryUnlockCore(newPassword)
               ?? throw new InvalidDataException("密码已重置，但无法解锁，请检查配置文件。");
    }
}
