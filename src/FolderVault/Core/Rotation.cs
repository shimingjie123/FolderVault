using System.Security.Cryptography;
using System.Text.Json;

namespace FolderVault;

/// <summary>
/// 口令轮换中间状态。改密时先生成新数据密钥，再把所有容器从旧密钥重加密到新密钥；
/// 中途崩溃后，可用旧密码解开这里的“新密钥副本”继续完成剩余容器。
/// </summary>
internal sealed class RotationManifest
{
    public int Version { get; set; } = 1;
    public string NewSalt { get; set; } = "";
    public string NewWrappedKey { get; set; } = "";
    /// <summary>新数据密钥用旧密钥包裹，供崩溃后用旧密码续做。</summary>
    public string NewDataKeyWrappedByOld { get; set; } = "";
    public int NewKdfIterations { get; set; } = Crypto.DefaultIterations;
    public string NewConfigId { get; set; } = "";
    public DateTime Started { get; set; } = DateTime.Now;
    /// <summary>轮换已完成；该墓碑不包含任何可用密钥，只等待删除。</summary>
    public bool Completed { get; set; }

    // 密保问题数据随轮换一起更新：恢复秘密不变，但要用新数据密钥重新包裹
    public string QaSalt { get; set; } = "";
    public int QaKdfIterations { get; set; }
    public List<int> QaQuestionIds { get; set; } = new();
    public string QaWrappedSecret { get; set; } = "";
    public string SecretWrappedByDataKey { get; set; } = "";
    public string DataKeyWrappedBySecret { get; set; } = "";

    // A-03：恢复密钥设置随轮换一起带过去；它包裹的是同一个恢复秘密，不随数据密钥变化
    public string RkSalt { get; set; } = "";
    public int RkKdfIterations { get; set; }
    public string RkWrappedSecret { get; set; } = "";

    /// <summary>Q-02：用户明确放弃轮换的容器数量（只留痕，不记录明文路径）。</summary>
    public int AbandonedCount { get; set; }

    /// <summary>固定应处理集合（Required/Abandoned 路径列表），用新数据密钥加密后 Base64，绝不落明文路径。</summary>
    public string ProgressEncrypted { get; set; } = "";
    /// <summary>已用新数据密钥封好的防误删锁台账字节（Base64），与配置切换在同一事务中应用。</summary>
    public string LockLedgerNew { get; set; } = "";
    public bool HasLockLedger { get; set; }

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };
    public static string FilePath => Path.Combine(AppPaths.Root, "rotate.json");

    public static RotationManifest? Load()
    {
        if (!File.Exists(FilePath)) return null;
        var m = JsonSerializer.Deserialize<RotationManifest>(Store.ReadAllBytesWithRetry(FilePath), Opts)
                ?? throw new InvalidDataException("口令轮换清单为空。");

        Validate(m);
        return m;
    }

    private static void Validate(RotationManifest m)
    {
        if (m.Version != 1) throw new InvalidDataException("不支持的口令轮换清单版本。");
        if (m.Completed) return;
        if (m.NewKdfIterations < 100_000 || m.NewKdfIterations > 10_000_000)
            throw new InvalidDataException("轮换清单中的 KDF 参数非法。");
        if (!Guid.TryParseExact(m.NewConfigId, "N", out _))
            throw new InvalidDataException("轮换清单中的配置代际非法。");

        try
        {
            if (Convert.FromBase64String(m.NewSalt).Length != 16)
                throw new InvalidDataException("轮换清单中的 Salt 长度非法。");
            if (Convert.FromBase64String(m.NewWrappedKey).Length < 64)
                throw new InvalidDataException("轮换清单中的新密钥长度非法。");
            if (Convert.FromBase64String(m.NewDataKeyWrappedByOld).Length < 64)
                throw new InvalidDataException("轮换清单中的旧密钥包裹副本长度非法。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("轮换清单包含非法 Base64。");
        }

        ValidateQaFields(m);
        ValidateRkFields(m);
        ValidateSharedSecretFields(m);
    }

    /// <summary>
    /// A-03：密保问题与恢复密钥共用同一个恢复秘密，"数据密钥 ↔ 恢复秘密"两条通路是共用的，
    /// 只要清单里带了任意一种找回方式，就必须带齐这两条通路。
    /// </summary>
    private static void ValidateSharedSecretFields(RotationManifest m)
    {
        if (string.IsNullOrEmpty(m.QaSalt) && (m.QaQuestionIds?.Count ?? 0) == 0 &&
            string.IsNullOrEmpty(m.RkSalt))
            return;

        try
        {
            foreach (var s in new[] { m.SecretWrappedByDataKey, m.DataKeyWrappedBySecret })
            {
                if (string.IsNullOrEmpty(s) ||
                    Convert.FromBase64String(s).Length < Crypto.Magic.Length + 16 + 32)
                    throw new InvalidDataException("轮换清单中的找回秘密包裹数据不完整。");
            }
        }
        catch (FormatException)
        {
            throw new InvalidDataException("轮换清单中的找回秘密数据包含非法 Base64。");
        }
    }

    /// <summary>A-03：恢复密钥字段要么全空，要么完整合法。</summary>
    private static void ValidateRkFields(RotationManifest m)
    {
        bool any = !string.IsNullOrEmpty(m.RkSalt) ||
                   !string.IsNullOrEmpty(m.RkWrappedSecret) ||
                   m.RkKdfIterations != 0;
        if (!any) return;

        if (m.RkKdfIterations < 100_000 || m.RkKdfIterations > 10_000_000)
            throw new InvalidDataException("轮换清单中的恢复密钥 KDF 参数非法。");

        try
        {
            if (Convert.FromBase64String(m.RkSalt).Length != 16)
                throw new InvalidDataException("轮换清单中的恢复密钥 Salt 长度非法。");
            if (string.IsNullOrEmpty(m.RkWrappedSecret) ||
                Convert.FromBase64String(m.RkWrappedSecret).Length < Crypto.Magic.Length + 16 + 32)
                throw new InvalidDataException("轮换清单中的恢复密钥包裹数据不完整。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("轮换清单中的恢复密钥数据包含非法 Base64。");
        }

        if (string.IsNullOrEmpty(m.SecretWrappedByDataKey) ||
            string.IsNullOrEmpty(m.DataKeyWrappedBySecret))
            throw new InvalidDataException("轮换清单中的恢复密钥缺少数据密钥包裹记录。");
    }

    /// <summary>密保字段要么全空，要么完整合法。</summary>
    private static void ValidateQaFields(RotationManifest m)
    {
        bool any = !string.IsNullOrEmpty(m.QaSalt) ||
                   !string.IsNullOrEmpty(m.QaWrappedSecret) ||
                   (m.QaQuestionIds?.Count ?? 0) > 0 ||
                   m.QaKdfIterations != 0;
        if (!any) return;

        if (!SecurityQuestions.AreValidQuestionIds(m.QaQuestionIds))
            throw new InvalidDataException("轮换清单中的密保问题选择非法。");
        if (m.QaKdfIterations < 100_000 || m.QaKdfIterations > 10_000_000)
            throw new InvalidDataException("轮换清单中的密保问题 KDF 参数非法。");

        try
        {
            if (Convert.FromBase64String(m.QaSalt).Length != 16)
                throw new InvalidDataException("轮换清单中的密保问题 Salt 长度非法。");

            if (string.IsNullOrEmpty(m.QaWrappedSecret) ||
                Convert.FromBase64String(m.QaWrappedSecret).Length < Crypto.Magic.Length + 16 + 32)
                throw new InvalidDataException("轮换清单中的密保问题包裹数据不完整。");
        }
        catch (FormatException)
        {
            throw new InvalidDataException("轮换清单中的密保问题数据包含非法 Base64。");
        }
    }

    public static void Save(RotationManifest m)
    {
        AppPaths.EnsureRoot();
        Validate(m);
        Store.WriteAtomic(FilePath, JsonSerializer.SerializeToUtf8Bytes(m, Opts));
    }

    /// <summary>
    /// 轮换成功后先写入不含密钥的墓碑，再删除文件。
    /// 即使删除失败，旧密码也无法从残留清单恢复新数据密钥。
    /// </summary>
    public static bool Finish()
    {
        try
        {
            var tombstone = new RotationManifest { Completed = true };
            Store.WriteAtomic(FilePath, JsonSerializer.SerializeToUtf8Bytes(tombstone, Opts));
        }
        catch (Exception)
        {
            Audit.Log("rotate", "tombstone-fail");
        }
        return Delete();
    }

    public static bool Delete()
    {
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (!File.Exists(FilePath)) return true;
                File.Delete(FilePath);
                return !File.Exists(FilePath);
            }
            catch (Exception)
            {
                Thread.Sleep(40 * (attempt + 1));
            }
        }
        return !File.Exists(FilePath);
    }

    /// <summary>配置文件已经是轮换后的版本（崩溃发生在保存配置之后、删除清单之前）。</summary>
    public static bool IsComplete(RotationManifest m, VaultConfig cfg) =>
        m.Completed ||
        cfg.Version >= 4 &&
        cfg.KdfIterations == m.NewKdfIterations &&
        string.Equals(cfg.Salt, m.NewSalt, StringComparison.Ordinal) &&
        string.Equals(cfg.WrappedKey, m.NewWrappedKey, StringComparison.Ordinal);

    public VaultConfig ToConfig(VaultConfig previous)
    {
        var cfg = new VaultConfig
        {
            Version = 4,
            Salt = NewSalt,
            WrappedKey = NewWrappedKey,
            KdfIterations = NewKdfIterations,
            ConfigId = NewConfigId,
            KnownVolumes = previous.KnownVolumes ?? new List<string>(),
            ProtectedContainers = previous.ProtectedContainers == null
                ? new List<ProtectedEntry>()
                : previous.ProtectedContainers
                    .Select(x => new ProtectedEntry { Id = x.Id, Path = x.Path })
                    .ToList(),
            QaSalt = QaSalt,
            QaKdfIterations = QaKdfIterations,
            QaQuestionIds = QaQuestionIds == null ? new List<int>() : new List<int>(QaQuestionIds),
            QaWrappedSecret = QaWrappedSecret,
            SecretWrappedByDataKey = SecretWrappedByDataKey,
            DataKeyWrappedBySecret = DataKeyWrappedBySecret,
            RkSalt = RkSalt,
            RkKdfIterations = RkKdfIterations,
            RkWrappedSecret = RkWrappedSecret,
            RkCreatedAt = previous.RkCreatedAt,
            CreatedAt = previous.CreatedAt
        };
        Store.CopyLocationFields(previous, cfg);
        return cfg;
    }

    internal sealed class ProgressSet
    {
        public List<string> Required { get; set; } = new();
        public List<string> Abandoned { get; set; } = new();
    }

    public void SetProgress(ProgressSet set, byte[] encKey, byte[] macKey)
    {
        ProgressEncrypted = Convert.ToBase64String(Crypto.EncryptBytes(
            JsonSerializer.SerializeToUtf8Bytes(set), encKey, macKey));
    }

    public ProgressSet GetProgress(byte[] encKey, byte[] macKey)
    {
        if (string.IsNullOrEmpty(ProgressEncrypted)) return new ProgressSet();
        byte[] json = Crypto.DecryptBytes(Convert.FromBase64String(ProgressEncrypted), encKey, macKey);
        return JsonSerializer.Deserialize<ProgressSet>(json) ?? new ProgressSet();
    }

    /// <summary>
    /// C3：清单是否携带“固定的应处理集合”。旧版（极早期）清单完全没有 ProgressEncrypted 字段，只能重新清点；
    /// 新版即使保险箱为空也会持久化一个明确的空集合（ProgressEncrypted 非空、Required.Count == 0）。
    /// 续做前的覆盖检查与实际执行阶段必须使用这同一个判断，绝不能把明确的空集合当成缺省格式跳过检查。
    /// </summary>
    public static bool HasFixedContainerSet(RotationManifest manifest) =>
        !string.IsNullOrEmpty(manifest.ProgressEncrypted);
}

/// <summary>Q-02：改密预检结果（只读，不改动任何数据）。</summary>
internal sealed class RotationPreflight
{
    /// <summary>现有阻断项（缺容器、离线卷、离线 .fvlock），沿用 GetPasswordChangeBlockers。</summary>
    public List<string> Blockers { get; } = new();
    /// <summary>存在但当前主密码解不开的容器：改密后永久无法打开，必须用户显式放弃。</summary>
    public List<string> Undecryptable { get; } = new();
    public List<string> Warnings { get; } = new();
    public int Rotatable { get; set; }
    public bool HasUndecryptable => Undecryptable.Count > 0;
}

/// <summary>改密被"解不开的容器"阻断；调用方必须让用户逐项确认放弃后重试。</summary>
internal sealed class UndecryptableContainersException : InvalidOperationException
{
    public List<string> Paths { get; }

    public UndecryptableContainersException(List<string> paths)
        : base("以下容器无法用当前主密码解开，改密后它们将永久无法打开：\n\n" +
               string.Join("\n", paths.Take(10)) +
               (paths.Count > 10 ? "\n…共 " + paths.Count + " 个" : "") +
               "\n\n常见原因：从旧备份恢复回来的容器、上一代密钥的遗留容器、已损坏的文件，" +
               "或其他账户放在同一保险箱目录里的容器。\n" +
               "如果确认这些数据不再需要，请明确选择「放弃它们」后再改密；本次改密未改动任何数据。")
    {
        Paths = paths;
    }
}

internal sealed partial class VaultService
{
#if FOLDERVAULT_TESTHOOK
    /// <summary>测试钩子：每个容器轮换成功后调用（参数为容器路径）。</summary>
    public static Action<string>? RotationContainerDone = null;
    /// <summary>测试钩子：改密清单落盘后、轮换开始前调用（参数为已保存的清单）。</summary>
    public static Action<RotationManifest>? RotationManifestSaved = null;
#endif

    /// <summary>
    /// 改密：轮换数据密钥并重加密全部容器，使旧密码连同旧配置副本一起失效。
    /// abandoned：用户已明确确认放弃的容器（存在但当前密钥解不开）；不在其中的解不开容器会阻断改密。
    /// </summary>
    public List<string> ChangePassword(string newPassword, IProgress<string>? progress = null,
        IEnumerable<string>? abandoned = null, CancellationToken ct = default)
    {
        List<string>? warnings = null;
        Store.WithGlobalLock(() => warnings = ChangePasswordCore(newPassword, progress, abandoned, ct));
        return warnings!;
    }

    private List<string> ChangePasswordCore(string newPassword, IProgress<string>? progress,
        IEnumerable<string>? abandoned, CancellationToken ct)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();

        if (IndexDamaged)
            throw new InvalidOperationException("索引已损坏，尚未从容器重建。请先执行「从容器重建索引」，再修改主密码。");

        // 改密会用新密钥整体重写索引：先把盘上记录并进内存。
        // 解锁后其他实例（右键 --hide 进程）可能已新增记录，裸写内存快照会让它们消失。
        MergeDiskIndexForRewrite();

        // 轮换期间不能有未处理的日志：日志是用旧密钥加密的，留到轮换后就读不出来了
        RecoverAllCore();
        if (HasJournalFiles() || MoveJournal.Exists)
            throw new InvalidOperationException(
                "存在未完成的隐藏/恢复日志或数据位置搬迁（move.plan），已拒绝改密。请先完成或处理这些记录，确保现场一致后再改密。");

        var baseCfg = LoadConfigWithLedger();

        // 先把本会话（含其他实例刚提交）的 .fvlock 记录补进台账，再做阻断检查。
        if (SyncLedgerFromItems(baseCfg, Items)) SaveConfigSealed(baseCfg);

        var blockers = GetPasswordChangeBlockers();
        if (blockers.Count > 0)
        {
            string list = string.Join("\n", blockers.Take(10));
            if (blockers.Count > 10) list += "\n…共 " + blockers.Count + " 项";
            throw new InvalidOperationException(
                "改密会销毁旧数据密钥，但以下容器无法轮换。请先接回磁盘/找回容器，" +
                "或用「工具 → 清理离线磁盘/失效登记」明确放弃它们：\n\n" + list);
        }

        // Q-02：存在但旧密钥解不开的容器，改密后永久打不开。
        // 以前只给一行"容器已损坏"警告就继续，等于静默销毁用户数据；现在必须用户显式放弃。
        var abandonedSet = new HashSet<string>(
            (abandoned ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)),
            StringComparer.OrdinalIgnoreCase);
        // 只清点这一次：该精确清单会持久化进轮换清单，预检、执行和崩溃续做共用同一集合（R02）
        var preflightWarnings = new List<string>();
        List<string> requiredContainers = CollectRotationContainers(preflightWarnings);
        var undecryptable = new List<string>();
        foreach (string path in requiredContainers)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                throw new IOException("改密清点过程中容器变得不可用：" + path + "。已中止改密，未改动任何配置。");
            if (!CanOpenWith(path, EncKey, MacKey, ct)) undecryptable.Add(path);
        }
        var unconfirmed = undecryptable.Where(p => !abandonedSet.Contains(p)).ToList();
        if (unconfirmed.Count > 0)
            throw new UndecryptableContainersException(unconfirmed);

        // 新旧密码相同：轮换只会白白重加密全部容器，还会让用户误以为"改过了"
        if (IsCurrentPassword(newPassword, baseCfg))
            throw new InvalidOperationException(
                "新主密码与当前主密码相同，没有必要重新加密全部容器。请换一个不同的密码。");

        // 恢复秘密（密保问题 / 恢复密钥共用）：改密后要用新数据密钥重新包裹它，旧答案与旧密钥才能继续找回
        byte[]? qaSecret = null;
        if (HasRecoverySecret(baseCfg))
            qaSecret = UnwrapSecretByData(baseCfg, EncKey, MacKey);

        byte[] oldEnc = EncKey.ToArray();
        byte[] oldMac = MacKey.ToArray();

        byte[] newSalt = Crypto.NewSalt();
        var (newKekEnc, newKekMac) = Crypto.DeriveKeys(newPassword, newSalt, Crypto.DefaultIterations);
        byte[] newDataKey = RandomNumberGenerator.GetBytes(64);
        byte[] newWrapped;
        byte[] newWrappedByOld;
        try
        {
            newWrapped = Crypto.EncryptBytes(newDataKey, newKekEnc, newKekMac);
            newWrappedByOld = Crypto.EncryptBytes(newDataKey, oldEnc, oldMac);
        }
        catch (Exception)
        {
            CryptographicOperations.ZeroMemory(newDataKey);
            Array.Clear(oldEnc);
            Array.Clear(oldMac);
            if (qaSecret != null) CryptographicOperations.ZeroMemory(qaSecret);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newKekEnc);
            CryptographicOperations.ZeroMemory(newKekMac);
        }

        var manifest = new RotationManifest
        {
            NewSalt = Convert.ToBase64String(newSalt),
            NewWrappedKey = Convert.ToBase64String(newWrapped),
            NewDataKeyWrappedByOld = Convert.ToBase64String(newWrappedByOld),
            NewKdfIterations = Crypto.DefaultIterations,
            NewConfigId = Guid.NewGuid().ToString("N"),
            AbandonedCount = undecryptable.Count(p => abandonedSet.Contains(p)),
            QaSalt = baseCfg.QaSalt,
            QaKdfIterations = baseCfg.QaKdfIterations,
            QaQuestionIds = baseCfg.QaQuestionIds == null
                ? new List<int>()
                : new List<int>(baseCfg.QaQuestionIds),
            QaWrappedSecret = baseCfg.QaWrappedSecret,
            RkSalt = baseCfg.RkSalt,
            RkKdfIterations = baseCfg.RkKdfIterations,
            RkWrappedSecret = baseCfg.RkWrappedSecret
        };

        byte[] newEnc = newDataKey[..32];
        byte[] newMac = newDataKey[32..];

        // 严格加载锁台账：文件存在但解不开时抛异常，绝不带着空台账进入轮换（L01）
        var lockSnapshot = LockLedger.LoadStrict(oldEnc, oldMac);
        manifest.HasLockLedger = lockSnapshot.Count > 0 || File.Exists(LockLedger.FilePath);
        manifest.LockLedgerNew = Convert.ToBase64String(Crypto.EncryptBytes(
            JsonSerializer.SerializeToUtf8Bytes(lockSnapshot), newEnc, newMac));
        manifest.SetProgress(new RotationManifest.ProgressSet
        {
            Required = requiredContainers,
            Abandoned = requiredContainers.Where(p => abandonedSet.Contains(p)).ToList()
        }, newEnc, newMac);

        if (qaSecret != null)
        {
            // 恢复秘密不变：分别用新数据密钥和恢复秘密重新包裹对方
            manifest.SecretWrappedByDataKey =
                Convert.ToBase64String(Crypto.EncryptBytes(qaSecret, newEnc, newMac));
            manifest.DataKeyWrappedBySecret =
                Convert.ToBase64String(Crypto.EncryptBytes(newDataKey, qaSecret[..32], qaSecret[32..]));
        }

        // 先落盘续做清单，再动任何容器
        try
        {
            RotationManifest.Save(manifest);
        }
        catch (Exception)
        {
            CryptographicOperations.ZeroMemory(newDataKey);
            CryptographicOperations.ZeroMemory(newEnc);
            CryptographicOperations.ZeroMemory(newMac);
            Array.Clear(oldEnc);
            Array.Clear(oldMac);
            if (qaSecret != null) CryptographicOperations.ZeroMemory(qaSecret);
            throw;
        }

        try
        {
#if FOLDERVAULT_TESTHOOK
            // C3 回归：清单落盘后、开始轮换前的注入点（可在此模拟取消/断电，空集合也会经过这里）
            RotationManifestSaved?.Invoke(manifest);
#endif
            var rotateWarnings = RotateAllContainers(manifest, oldEnc, oldMac, newEnc, newMac, progress, ct);

            // 容器全部轮换并核验后，同步用新密钥重封锁台账，再用新密钥写主备一致的全量索引快照
            ApplyRotatedLockLedger(manifest, newEnc, newMac, ct);
            Store.WithIndexLock(() => Store.SaveIndexSnapshot(Items, newEnc, newMac));

            // 最后切换配置；SaveConfig 会先写同内容备份，旧包裹密钥不会再留在磁盘上。
            // Q-03：配置已切到新密钥，台账必须用新数据密钥加密（此时 EncKey 还是旧的）。
            SaveConfigSealed(manifest.ToConfig(baseCfg), newEnc, newMac);
            if (!RotationManifest.Finish())
            {
                rotateWarnings.Add("rotate.json 未能清理。请手动删除 " + RotationManifest.FilePath +
                                   "，否则旧密码仍可能从该文件恢复新数据密钥。");
                Audit.Log("rotate", "manifest-cleanup-fail");
            }

            AdoptKeys(newDataKey);
            ConfigId = manifest.NewConfigId;

            Audit.Log("rotate", "ok");
            return rotateWarnings;
        }
        catch (OperationCanceledException)
        {
            Audit.Log("rotate", "canceled");
            throw;
        }
        catch (Exception ex)
        {
            Audit.Log("rotate", "fail|" + ex.GetType().Name);
            throw new IOException(
                "主密码轮换未完成。部分容器可能已用新密钥写入；请使用原主密码重新启动，" +
                "程序会自动从 rotate.json 继续完成收尾。切勿删除 rotate.json 或任何 .fv 容器。", ex);
        }
        finally
        {
            Array.Clear(oldEnc);
            Array.Clear(oldMac);
            CryptographicOperations.ZeroMemory(newEnc);
            CryptographicOperations.ZeroMemory(newMac);
            CryptographicOperations.ZeroMemory(newDataKey);
            if (qaSecret != null) CryptographicOperations.ZeroMemory(qaSecret);
        }
    }

    /// <summary>候选密码能否解开当前配置的包裹密钥（即它是不是当前密码）。</summary>
    private static bool IsCurrentPassword(string candidate, VaultConfig cfg)
    {
        byte[] enc = Array.Empty<byte>();
        byte[] mac = Array.Empty<byte>();
        try
        {
            byte[] salt = Convert.FromBase64String(cfg.Salt);
            int iterations = cfg.Version >= 4 ? cfg.KdfIterations : Crypto.LegacyIterations;
            (enc, mac) = Crypto.DeriveKeys(candidate, salt, iterations);
            byte[] key = Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), enc, mac);
            try { return key.Length == 64; }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        catch (Exception)
        {
            // 解不开就是不同的密码（或配置异常，交给后面的流程报错）
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(enc);
            CryptographicOperations.ZeroMemory(mac);
        }
    }

    private void AdoptKeys(byte[] dataKey)
    {
        // 换用新密钥后把旧密钥数组也清零，避免轮换前的密钥残留在堆上
        CryptographicOperations.ZeroMemory(EncKey);
        CryptographicOperations.ZeroMemory(MacKey);
        EncKey = dataKey[..32];
        MacKey = dataKey[32..];
    }

    /// <summary>
    /// Q-02：改密前预检（只读）。UI 用它决定是否需要用户显式放弃"解不开的容器"。
    /// 2.12 起 v3 容器只需读头部即可判断密钥是否匹配；v2 容器仍要整流读完。
    /// </summary>
    public RotationPreflight PreflightRotation(CancellationToken ct = default)
    {
        var report = new RotationPreflight();
        Store.WithGlobalLock(() =>
        {
            EnsureCurrentConfig();
            report.Blockers.AddRange(GetPasswordChangeBlockers());

            var warnings = new List<string>();
            List<string> containers;
            try
            {
                containers = CollectRotationContainers(warnings);
            }
            catch (Exception ex)
            {
                report.Blockers.Add(ex.Message);
                return;
            }
            report.Warnings.AddRange(warnings);

            foreach (var c in containers)
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(c)) continue;
                if (CanOpenWith(c, EncKey, MacKey, ct)) report.Rotatable++;
                else report.Undecryptable.Add(c);
            }
        });
        return report;
    }

    /// <summary>找出"存在但当前密钥解不开"的容器；缺失/离线已由 GetPasswordChangeBlockers 拦截。</summary>
    private List<string> FindUndecryptableContainers(CancellationToken ct)
    {
        var result = new List<string>();
        var warnings = new List<string>();
        // 清点失败必须抛给调用方阻断改密，不能返回空列表伪装成“没有坏容器”（R02）
        List<string> containers = CollectRotationContainers(warnings);

        foreach (var c in containers)
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(c)) continue;
            if (!CanOpenWith(c, EncKey, MacKey, ct)) result.Add(c);
        }
        return result;
    }

    /// <summary>
    /// 轮换与预检共用的容器集合：索引 + .fvlock 台账里的容器必须存在（缺失/离线直接抛异常），
    /// 再加上所有保险箱目录里的 .fv（可能包含未入索引的孤儿容器）。
    /// </summary>
    private List<string> CollectRotationContainers(List<string> warnings)
    {
        var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var cfg = LoadConfigWithLedger();
        // 索引 + .fvlock 台账都是"必须存在且必须轮换"的容器。
        // 任何缺失都中止，不能跳过——否则旧密钥销毁后它们永久打不开。
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in Items)
        {
            if (string.IsNullOrEmpty(it.ContainerPath)) continue;
            expected[it.ContainerPath] = (it.Protected ? "索引中的 .fvlock：" : "索引中的容器：") + it.Name;
        }
        if (cfg?.ProtectedContainers != null)
        {
            foreach (var e in cfg.ProtectedContainers)
            {
                if (string.IsNullOrEmpty(e.Path)) continue;
                expected[e.Path] = ".fvlock 台账";
            }
        }

        foreach (var kv in expected)
        {
            string path = kv.Key;
            if (File.Exists(path))
            {
                containers.Add(path);
                continue;
            }
            if (!IsVolumeReady(path))
                throw new IOException("容器所在磁盘当前不可用：" + path +
                                      "（" + kv.Value + "）。请接回该磁盘后再修改主密码，" +
                                      "以免把旧密钥容器永久锁死。");
            throw new IOException("容器缺失：" + path + "（" + kv.Value + "）。" +
                                  "改密会销毁旧数据密钥；请先找回容器，或明确放弃这条登记后再试。");
        }

        // A-11 + Q16：对全部已知位置（当前/历史自定义根、配置记录过的卷、就绪的本地卷）做三态探测：
        // 存在→必须完整枚举；确认不存在→允许为空；暂不可判定（卷离线、权限/IO 错误）→阻断改密。
        var scopes = new List<VaultDirScope>();
        var seenScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in CollectKnownVaultRoots(cfg))
        {
            foreach (var scope in ScopesUnderRoot(root))
            {
                var presence = ProbeVaultDirectory(scope.Path, out string reason);
                if (presence == VaultDirPresence.Indeterminate)
                    throw new IOException("保险箱位置 " + scope.Path + " 当前无法确认（" + reason + "）。" +
                                          "请接回该磁盘或恢复目录访问后再修改主密码，以免未入索引的旧密钥容器被永久锁死。");
                if (presence == VaultDirPresence.Present && seenScopes.Add(scope.Path)) scopes.Add(scope);
            }
        }
        foreach (var scope in EnumerateVaultDirScopes(true))
            if (seenScopes.Add(scope.Path)) scopes.Add(scope);

        foreach (var scope in scopes)
        {
            if (!Directory.Exists(scope.Path)) continue; // 探测确认的“存在”目录若此刻消失，按空处理由后续枚举发现
            try
            {
#if FOLDERVAULT_TESTHOOK
                RotationEnumerateHook?.Invoke(scope.Path);
#endif
                foreach (var f in Directory.EnumerateFiles(scope.Path, "*.fv"))
                {
                    if (!string.Equals(Path.GetExtension(f), ".fv", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!BelongsToCurrentUser(scope, f))
                        continue;
                    if (!File.Exists(f))
                        throw new IOException("清点时容器刚消失：" + f);
                    containers.Add(f);
                }
            }
            catch (Exception ex)
            {
                warnings.Add("无法枚举保险箱目录：" + scope.Path);
                throw new IOException("无法完整清点保险箱目录（" + scope.Path + "），已阻止改密，避免漏掉旧密钥容器。请检查目录权限、占用或磁盘状态后重试。", ex);
            }
        }

        var list = containers.ToList();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

#if FOLDERVAULT_TESTHOOK
    public static Action<string>? RotationEnumerateHook = null;
#endif

    /// <summary>
    /// 按清单中持久化的固定集合逐项轮换（续做也是同一集合，不重新扫描猜测完成）。
    /// 已完成（已可用新密钥打开）的容器幂等跳过；任何未放弃容器缺失或轮换失败立即中止，绝不切换配置。
    /// </summary>
    /// <summary>
    /// Q13：改密中断后续做前的一致性核对。持久化清单是改密开始时固定下来的全部容器；
    /// 续做时当前可见目录与已登记记录必须完全被该清单覆盖，缺少的应处理容器也必须仍在原位。
    /// 不一致说明中断期间有晚到数据或异常缺失，必须保留 rotate.json 与现场并阻止错误提交。
    /// </summary>
    private static void ValidateRotationResumeCoverage(VaultService svc, RotationManifest manifest,
        byte[] newEnc, byte[] newMac)
    {
        var set = manifest.GetProgress(newEnc, newMac);
        // C3：只有旧版“缺省无集合”的清单才回退到重新清点（保持历史兼容）；
        // 新版明确记录的空集合同样必须经过完整的当前状态检查：中断期间只要出现原计划未包含的数据，
        // 一律不得宣布完成或切换配置（否则这些仍用旧密钥的容器会在改密完成后无法验证/取回）。
        if (!RotationManifest.HasFixedContainerSet(manifest)) return;

        static string Full(string p)
        {
            try { return Path.GetFullPath(p); } catch (Exception) { return p; }
        }
        var required = new HashSet<string>(set.Required.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Full),
            StringComparer.OrdinalIgnoreCase);
        var abandoned = new HashSet<string>(set.Abandoned.Select(Full), StringComparer.OrdinalIgnoreCase);

        var warnings = new List<string>();
        List<string> current;
        try { current = svc.CollectRotationContainers(warnings); }
        catch (Exception ex)
        {
            throw new InvalidDataException(
                "续做改密前无法完整复核当前容器集合，已保留 rotate.json 与全部现场：" + ex.Message, ex);
        }

        var extras = current.Select(Full).Where(p => !required.Contains(p)).ToList();
        var registeredExtras = svc.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.ContainerPath))
            .Select(i => Full(i.ContainerPath))
            .Where(p => !required.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var allExtras = extras.Concat(registeredExtras)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (allExtras.Count > 0)
        {
            string sample = string.Join("、", allExtras.Take(5).Select(p => Path.GetFileName(p.TrimEnd('\\'))));
            throw new InvalidDataException(
                "检测到改密中断期间新增或未纳入轮换清单的数据（" + allExtras.Count + " 项：" + sample + "）。" +
                "这些内容尚未用新密钥处理，不能直接完成改密。已阻止错误提交并保留 rotate.json、配置与全部容器：" +
                "请将新增数据移回原位置或恢复到改密前的备份，确认无晚到数据后再用原主密码启动续做。");
        }

        var missing = required.Where(p => !abandoned.Contains(p) && !File.Exists(p)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidDataException(
                "轮换清单中有 " + missing.Count + " 个应处理容器当前找不到（" +
                string.Join("、", missing.Take(5).Select(Path.GetFileName)) +
                "）。已阻止提交并保留现场：请接回对应磁盘或找回容器后再用原主密码启动续做，切勿删除 rotate.json。");
        }
    }

    private List<string> RotateAllContainers(RotationManifest manifest,
        byte[] oldEnc, byte[] oldMac, byte[] newEnc, byte[] newMac,
        IProgress<string>? progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        var set = manifest.GetProgress(newEnc, newMac);
        // C3：与续做覆盖检查共用同一个清单判断规则：只有真正缺省的旧格式才重新清点，
        // 新版明确的空集合就是“应处理 0 项”，不能因为为空就退回去重新收集当前目录。
        var containers = RotationManifest.HasFixedContainerSet(manifest)
            ? set.Required
            : CollectRotationContainers(warnings);
        var abandonedSet = new HashSet<string>(set.Abandoned, StringComparer.OrdinalIgnoreCase);

        // 预检之后、动手之前再确认清单非空时全部容器可定位（已用新密钥完成的除外）
        int total = containers.Count;
        int index = 0;
        foreach (var container in containers)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            progress?.Report("正在轮换密钥 " + index + "/" + total + "…");

            if (abandonedSet.Contains(container))
            {
                warnings.Add("已按你的确认放弃轮换（改密后无法再打开）：" + container);
                Audit.Log("rotate", "abandoned-container");
                continue;
            }
            if (!File.Exists(container))
                throw new FileNotFoundException("应轮换容器当前不可见，改密已中止且配置未切换。请恢复容器可访问后重新用原密码启动续做。", container);

            try
            {
                RotateOneContainer(container, oldEnc, oldMac, newEnc, newMac, ct);
#if FOLDERVAULT_TESTHOOK
                RotationContainerDone?.Invoke(container);
#endif
                if (!CanOpenWith(container, newEnc, newMac, ct))
                    throw new CryptographicException("轮换后复核容器新密钥不可读。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Audit.Log("rotate", "container-fail|" + ex.GetType().Name);
                throw new IOException("容器轮换失败（" + Path.GetFileName(container) + "）：" + ex.Message +
                                      "。配置未切换到新密码；请保留 rotate.json，处理该容器后使用原主密码重启续做。", ex);
            }
        }

        // C3：即使应处理集合为空，取消请求也必须在切换配置之前生效（保留清单，交给下次原密码续做）
        ct.ThrowIfCancellationRequested();
        return warnings;
    }

    private static void ApplyRotatedLockLedger(RotationManifest manifest, byte[] newEnc, byte[] newMac,
        CancellationToken ct)
    {
        if (!manifest.HasLockLedger || string.IsNullOrEmpty(manifest.LockLedgerNew)) return;
        ct.ThrowIfCancellationRequested();
        // LockLedgerNew 保存的就是 Crypto.EncryptBytes(JSON) 的结果，与 locks.bin 文件字节格式完全一致
        byte[] sealedFile = Convert.FromBase64String(manifest.LockLedgerNew);
        var expected = JsonSerializer.Deserialize<List<LockEntry>>(
            Crypto.DecryptBytes(sealedFile, newEnc, newMac)) ?? new List<LockEntry>();
        Store.WriteAtomic(LockLedger.FilePath, sealedFile);
        var verify = LockLedger.LoadStrict(newEnc, newMac);
        if (verify.Count != expected.Count)
            throw new IOException("防误删锁台账轮换后复核数量不一致，已暂停切换配置。");
    }

    private static void RotateOneContainer(string container, byte[] oldEnc, byte[] oldMac,
        byte[] newEnc, byte[] newMac, CancellationToken ct)
    {
        // 已经是新密钥就直接跳过（v3 读头部即可判断，不必整流解密）
        if (CanOpenWith(container, newEnc, newMac, ct)) return;

        var meta = ReadMetaStrict(container, oldEnc, oldMac, ct);

        string tmp = Store.NewPartPath(container);
        try
        {
            byte[] frame = ContainerMeta.BuildFrame(meta);
            using (var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            using (var writer = Crypto.CreateContainerWriter(output, newEnc, newMac, frame, ct))
            {
                using (var strip = new FrameStripStream(writer))
                {
                    Crypto.DecryptStream(input, strip, oldEnc, oldMac, out _, ct);
                    strip.Flush();
                }

                writer.Finish();
                output.Flush(true);
            }

            // 替换前再完整验证一次新容器
            if (!CanDecryptWith(tmp, newEnc, newMac, ct))
                throw new CryptographicException("轮换后的容器校验失败。");

            Store.ReplaceFileWithRetry(tmp, container);
        }
        catch (Exception)
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    private static ContainerMeta ReadMetaStrict(string container, byte[] encKey, byte[] macKey,
        CancellationToken ct = default)
    {
        using var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        using var sink = new FrameStripStream(Stream.Null);
        Crypto.DecryptStream(input, sink, encKey, macKey, out _, ct);
        return sink.Meta ?? throw new CryptographicException("容器元数据缺失或损坏。");
    }

    /// <summary>
    /// 判断"能否用这把密钥打开"：v3 只需解头部元数据（KB 级），v2 必须整流解密。
    /// 注意这是"密钥是否匹配"的判断，不保证内容没坏；写盘后的强校验用 CanDecryptWith。
    /// </summary>
    private static bool CanOpenWith(string container, byte[] encKey, byte[] macKey,
        CancellationToken ct = default)
    {
        try
        {
            if (ContainerV3.TryReadHeader(container, encKey, macKey, out _, ct)) return true;
            return CanDecryptWith(container, encKey, macKey, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>严格校验：必须完整解密一遍（内容与尾部哈希都要对得上），用于轮换落盘后的验收。</summary>
    private static bool CanDecryptWith(string container, byte[] encKey, byte[] macKey,
        CancellationToken ct = default)
    {
        try
        {
            using var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
            using var sink = new FrameStripStream(Stream.Null);
            Crypto.DecryptStream(input, sink, encKey, macKey, out _, ct);
            return sink.Meta != null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

#if FOLDERVAULT_TESTHOOK
    /// <summary>测试钩子：直接跑单个容器的轮换（v2/v3 → v3），用于验证迁移不改变哈希。</summary>
    internal static void RotateContainerForTest(string container, byte[] oldEnc, byte[] oldMac,
        byte[] newEnc, byte[] newMac, CancellationToken ct = default) =>
        RotateOneContainer(container, oldEnc, oldMac, newEnc, newMac, ct);
#endif
}
