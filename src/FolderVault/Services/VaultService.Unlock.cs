using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：创建 / 解锁 / 密保问题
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
                File.Exists(AppPaths.IndexFile) || File.Exists(AppPaths.IndexBackup) ||
                File.Exists(AppPaths.IndexWal))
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

            foreach (var scope in EnumerateVaultDirScopes(true))
            {
                try
                {
                    // A-04：旧共用目录里可能有其他账户的容器；它们不属于“我的既有数据”，不能因此拒绝初始化
                    bool hasOwn = Directory.EnumerateFiles(scope.Path, "*.fv")
                        .Where(IsContainerFile)
                        .Any(f => BelongsToCurrentUser(scope, f));
                    if (hasOwn)
                    {
                        reason = "在 " + scope.Path + " 检测到既有加密容器，但配置文件缺失。" +
                                 "重新初始化会生成新密钥，导致这些容器永久无法解密。";
                        return false;
                    }
                }
                catch (Exception)
                {
                    // 旧共用目录可能已被其他账户收紧为私有；读不到说明里面不是我的数据，跳过即可
                    if (scope.Legacy) continue;
                    reason = "无法读取保险箱目录 " + scope.Path + "，无法确认是否已有容器；" +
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
                    // 初始化前 CanInitialize 已确认没有既有索引；清掉本次半成品，避免下次误判“已有保险箱”。
                    TryDeleteFile(AppPaths.IndexFile);
                    TryDeleteFile(AppPaths.IndexBackup);
                    TryDeleteFile(AppPaths.IndexWal);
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

        // A-11：以正式配置为准同步"数据放在哪"，覆盖启动时那次宽松读取的结果
        AppPaths.SetCustomRoot(cfg.VaultRoot, cfg.VaultRoots);

        byte[] salt;
        try { salt = Convert.FromBase64String(cfg.Salt); }
        catch (FormatException) { throw new InvalidDataException("配置中的 Salt 不是合法 Base64。"); }

        int iterations = cfg.Version >= 4 ? cfg.KdfIterations : Crypto.LegacyIterations;
        var (kekEnc, kekMac) = Crypto.DeriveKeys(password, salt, iterations);

        byte[] dataKey;
        bool needsNfcRewrap = false;
        try
        {
            dataKey = Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), kekEnc, kekMac);
        }
        catch (Exception ex) when (ex is CryptographicException || ex is FormatException)
        {
            // Q-04：兼容用旧版（未做 NFC 规范化）派生的历史配置：只有规范化真的改变了字节才回退
            string normalized = Crypto.Normalize(password);
            if (!string.Equals(normalized, password, StringComparison.Ordinal))
            {
                var (lEnc, lMac) = Crypto.DeriveKeysLegacy(password, salt, iterations);
                try
                {
                    dataKey = Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), lEnc, lMac);
                    needsNfcRewrap = true;
                }
                catch (Exception inner) when (inner is CryptographicException || inner is FormatException)
                {
                    if (MatchesPendingRotationNewPassword(password))
                        throw new InvalidDataException(
                            "检测到未完成的主密码轮换。请使用轮换前的主密码解锁，程序会自动完成剩余收尾。", inner);
                    return null;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(lEnc);
                    CryptographicOperations.ZeroMemory(lMac);
                }
            }
            else
            {
                // 轮换未完成时，用户可能误用了“新密码”；给出明确指引而不是笼统的密码错误
                if (MatchesPendingRotationNewPassword(password))
                    throw new InvalidDataException(
                        "检测到未完成的主密码轮换。请使用轮换前的主密码解锁，程序会自动完成剩余收尾。", ex);
                return null;
            }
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

        if (needsNfcRewrap)
        {
            // 用规范化后的 KEK 重新包裹同一把数据密钥；下次解锁走正常路径
            var (nEnc, nMac) = Crypto.DeriveKeys(password, salt, iterations);
            try
            {
                cfg.WrappedKey = Convert.ToBase64String(Crypto.EncryptBytes(dataKey, nEnc, nMac));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(nEnc);
                CryptographicOperations.ZeroMemory(nMac);
            }
        }

        byte[] curEnc = dataKey[..32];
        byte[] curMac = dataKey[32..];
        CryptographicOperations.ZeroMemory(dataKey);

        // Q-03：先把加密台账解开（旧版明文台账在此就地加密）。
        // 解不开时不能当成“没有登记”，否则改密会漏掉 .fvlock。
        bool ledgerOk = TryOpenLedgerCore(cfg, curEnc, curMac, out bool ledgerMigrated);

        if (!ledgerOk)
        {
            // 台账解不开时绝不重写配置：否则会把加密台账覆盖成空表，改密将漏掉全部 .fvlock。
            Audit.Log("config", "ledger-unreadable");
        }
        else if (needsNfcRewrap)
        {
            // Q-04：把旧版未规范化派生的包裹密钥换成规范化版本
            try
            {
                SaveConfigSealed(cfg, curEnc, curMac);
                cfgFromBackup = false;
                Audit.Log("config", "password-normalized");
            }
            catch (Exception) { Audit.Log("config", "password-normalize-save-fail"); }
        }
        else if (cfgFromBackup)
        {
            try
            {
                SaveConfigSealed(cfg, curEnc, curMac);
                if (ledgerMigrated) Audit.Log("config", "ledger-migrated");
            }
            catch (Exception) { Audit.Log("config", "restore-backup-fail"); }
        }
        else if (!Store.ConfigBackupMatches(cfg, curEnc, curMac))
        {
            // 主配置有效但备份损坏/过期时修复备份，避免主配置日后损坏却回退到旧密钥
            try
            {
                SaveConfigSealed(cfg, curEnc, curMac);
                if (ledgerMigrated) Audit.Log("config", "ledger-migrated");
            }
            catch (Exception) { Audit.Log("config", "backup-repair-fail"); }
        }
        else if (ledgerMigrated)
        {
            // 只有台账迁移发生过才需要重写一次（备份已同内容，无需再修）
            try { SaveConfigSealed(cfg, curEnc, curMac); Audit.Log("config", "ledger-migrated"); }
            catch (Exception) { Audit.Log("config", "ledger-migrate-fail"); }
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
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
        {
            // 权限/占用类故障（含 index.wal 暂时不可读）不等于内容损坏：稍后重试一次，仍失败则暂停写入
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
            ConfigId = cfg.ConfigId,
            LedgerDamaged = !ledgerOk,
            LedgerMigrated = ledgerMigrated,
            _sessionVaultRoot = cfg.VaultRoot ?? ""
        };

        // Q-19：加载防误删锁台账，并把命令行进程留下的变更并入
        try { svc.RefreshLockLedger(); }
        catch (Exception ex) { Audit.Log("lock", "ledger-init-fail|" + ex.GetType().Name); }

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

        // 把索引中已有的 .fvlock 补进配置台账，兼容升级前的配置；
        // 必须在轮换之前完成，否则旧索引里的 .fvlock 会漏掉。
        try
        {
            var ledgerCfg = svc.LoadConfigWithLedger();
            if (SyncLedgerFromItems(ledgerCfg, svc.Items))
                svc.SaveConfigSealed(ledgerCfg);
        }
        catch (Exception)
        {
            Audit.Log("protected", "ledger-sync-fail");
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
                if (HasJournalFiles() || MoveJournal.Exists)
                    throw new InvalidDataException(
                        "检测到未完成的主密码轮换，且有无法自动处理的恢复日志或搬迁计划（move.plan）。请先保留现场并完成/处理它们，勿删除任何 .fv 容器。");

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
                    // Q13：续做前核对“当前可见/已登记集合”与“持久化操作清单”完全一致。
                    // 发现中断期间新增的未覆盖容器或清单内缺失项，保留现场并阻止提交，绝不把未处理数据带入新配置。
                    ValidateRotationResumeCoverage(svc, rotation, newEnc, newMac);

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

                    svc.RotateAllContainers(rotation, curEnc, curMac, newEnc, newMac, null, CancellationToken.None);
                    ApplyRotatedLockLedger(rotation, newEnc, newMac, CancellationToken.None);
                    Store.WithIndexLock(() => Store.SaveIndexSnapshot(svc.Items, newEnc, newMac));

                    // 配置切到新密钥：svc 先换密钥，才能用新数据密钥加密配置台账
                    svc.AdoptKeys(newDataKey);
                    svc.ConfigId = rotation.NewConfigId;
                    svc._forceIndexRewrite = false;
                    svc.IndexRestoredFromBackup = false;
                    cfg = rotation.ToConfig(cfg);
                    svc.SaveConfigSealed(cfg);
                    AppPaths.SetCustomRoot(cfg.VaultRoot, cfg.VaultRoots);
                    svc._sessionVaultRoot = cfg.VaultRoot ?? "";

                    // 先结束改密事务再刷新锁台账：Q13 拒绝在 rotate.json 仍存在时写台账，
                    // 续做完成后由这里一次性加载轮换后的 locks.bin 并合并待处理项。
                    if (!RotationManifest.Finish())
                    {
                        Audit.Log("rotate", "manifest-cleanup-fail");
                        svc.RotationManifestCleanupFailed = true;
                    }
                    try { svc.RefreshLockLedger(); }
                    catch (Exception ex) { Audit.Log("lock", "resume-ledger-init-fail|" + ex.GetType().Name); }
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
            try { svc.SaveConfigSealed(cfg); }
            catch (Exception) { Audit.Log("config", "config-id-save-fail"); }
        }

        if (cfg.Version < 4 || cfg.KdfIterations < Crypto.DefaultIterations)
            svc.MigrateKdf(password, cfg);

        // 每次成功解锁都重写一份与主索引同代际的备份（索引很小）；
        // 主索引缺失时不能写空索引，否则会把“可重建”变成“看起来没数据”。
        if (!damaged && !unreadable && !svc.IndexMissing)
        {
            try { svc.Persist(forceSnapshot: true); }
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
            // Q-03：重写配置前必须先解出台账，否则升级会把加密台账覆盖成空表
            if (!TryOpenLedger(cfg, out _))
            {
                Audit.Log("config", "kdf-ledger-unreadable");
                return;
            }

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
                    // A-03：恢复密钥与主密码/KDF 无关，升级配置时必须原样带过去，
                    // 否则旧配置一升级就会静默丢掉用户抄在纸上的恢复密钥。
                    RkSalt = cfg.RkSalt,
                    RkKdfIterations = cfg.RkKdfIterations,
                    RkWrappedSecret = cfg.RkWrappedSecret,
                    RkCreatedAt = cfg.RkCreatedAt,
                    CreatedAt = cfg.CreatedAt
                };
                Store.CopyLocationFields(cfg, upgraded);
                SaveConfigSealed(upgraded);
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
            var cfg = LoadConfigWithLedger();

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
                SaveConfigSealed(cfg);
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

                    // A-03：与恢复密钥共用同一条"新密码包裹数据密钥"的路径，避免两套写法各自漂移
                    result = RewrapWithNewPassword(cfg, dataKey, newPassword);
                }
                finally
                {
                    if (dataKey != null) CryptographicOperations.ZeroMemory(dataKey);
                }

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
                "找回数据（密保问题 / 恢复密钥）已损坏。请先在「工具 → 设置/更新密保问题」或" +
                "「设置恢复密钥」中重新设置，再修改主密码。", ex);
        }
    }

    private void EnsureCurrentConfig()
    {
        if (_forgotten)
            throw new InvalidOperationException(
                "本次解锁会话已结束（可能因闲置自动锁定），请关闭当前窗口并重新解锁后再试。");
        var cfg = Store.LoadConfig(out _);
        if (cfg == null) throw new InvalidOperationException("配置文件已丢失，无法继续操作。");
        if (!string.Equals(cfg.ConfigId, ConfigId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("主密码已在另一个 FolderVault 实例中修改，请重新启动并解锁。");
        // Q13：未完成的改密事务是全局业务状态。其他实例中断后配置代际仍是旧值，
        // 旧会话绝不能继续新增/修改/恢复/清理/改密，否则晚到数据不会进入轮换清单。
        try
        {
            var pendingRotation = RotationManifest.Load();
            if (pendingRotation != null && !pendingRotation.Completed)
                throw new InvalidOperationException(
                    "检测到未完成的主密码修改收尾（rotate.json 仍在）。为避免写入未纳入轮换清单的数据，" +
                    "当前操作已拒绝。请关闭其他 FolderVault 窗口，用原主密码重新启动以自动完成收尾；" +
                    "切勿删除 rotate.json 或任何 .fv 容器。");
        }
        catch (InvalidOperationException) { throw; }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "主密码修改事务状态文件当前无法读取，为保护数据已拒绝本次写入：" + ex.Message);
        }
        if (!string.Equals(_sessionVaultRoot, cfg.VaultRoot ?? "", StringComparison.OrdinalIgnoreCase))
        {
            AppPaths.SetCustomRoot(cfg.VaultRoot, cfg.VaultRoots);
            try { ReplaceItems(Store.LoadIndex(EncKey, MacKey)); }
            catch (Exception) { }
            _sessionVaultRoot = cfg.VaultRoot ?? "";
        }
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

}
