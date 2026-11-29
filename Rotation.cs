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
    }

    /// <summary>密保字段要么全空，要么完整合法。</summary>
    private static void ValidateQaFields(RotationManifest m)
    {
        bool any = !string.IsNullOrEmpty(m.QaSalt) ||
                   !string.IsNullOrEmpty(m.QaWrappedSecret) ||
                   !string.IsNullOrEmpty(m.SecretWrappedByDataKey) ||
                   !string.IsNullOrEmpty(m.DataKeyWrappedBySecret) ||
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

            foreach (var s in new[]
                     {
                         m.QaWrappedSecret, m.SecretWrappedByDataKey, m.DataKeyWrappedBySecret
                     })
            {
                if (string.IsNullOrEmpty(s) ||
                    Convert.FromBase64String(s).Length < Crypto.Magic.Length + 16 + 32)
                    throw new InvalidDataException("轮换清单中的密保问题包裹数据不完整。");
            }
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

    public VaultConfig ToConfig(VaultConfig previous) => new()
    {
        Version = 4,
        Salt = NewSalt,
        WrappedKey = NewWrappedKey,
        KdfIterations = NewKdfIterations,
        ConfigId = NewConfigId,
        KnownVolumes = previous.KnownVolumes ?? new List<string>(),
        QaSalt = QaSalt,
        QaKdfIterations = QaKdfIterations,
        QaQuestionIds = QaQuestionIds == null ? new List<int>() : new List<int>(QaQuestionIds),
        QaWrappedSecret = QaWrappedSecret,
        SecretWrappedByDataKey = SecretWrappedByDataKey,
        DataKeyWrappedBySecret = DataKeyWrappedBySecret,
        CreatedAt = previous.CreatedAt
    };
}

internal sealed partial class VaultService
{
#if FOLDERVAULT_TESTHOOK
    /// <summary>测试钩子：每个容器轮换成功后调用（参数为容器路径）。</summary>
    public static Action<string>? RotationContainerDone = null;
#endif

    /// <summary>改密：轮换数据密钥并重加密全部容器，使旧密码连同旧配置副本一起失效。</summary>
    public List<string> ChangePassword(string newPassword, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        List<string>? warnings = null;
        Store.WithGlobalLock(() => warnings = ChangePasswordCore(newPassword, progress, ct));
        return warnings!;
    }

    private List<string> ChangePasswordCore(string newPassword, IProgress<string>? progress,
        CancellationToken ct)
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
        if (HasJournalFiles())
            throw new InvalidOperationException(
                "存在无法自动处理的隐藏/恢复日志，已拒绝改密。请先在主界面确认并处理这些记录，以免丢失数据。");

        var baseCfg = Store.LoadConfig(out _) ?? throw new InvalidOperationException("配置文件已丢失，无法改密。");

        // 新旧密码相同：轮换只会白白重加密全部容器，还会让用户误以为"改过了"
        if (IsCurrentPassword(newPassword, baseCfg))
            throw new InvalidOperationException(
                "新主密码与当前主密码相同，没有必要重新加密全部容器。请换一个不同的密码。");

        // 密保问题恢复秘密：改密后要用新数据密钥重新包裹它，旧答案才能继续找回
        byte[]? qaSecret = null;
        if (HasSecurityQuestions(baseCfg))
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
            QaSalt = baseCfg.QaSalt,
            QaKdfIterations = baseCfg.QaKdfIterations,
            QaQuestionIds = baseCfg.QaQuestionIds == null
                ? new List<int>()
                : new List<int>(baseCfg.QaQuestionIds),
            QaWrappedSecret = baseCfg.QaWrappedSecret
        };

        byte[] newEnc = newDataKey[..32];
        byte[] newMac = newDataKey[32..];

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
            var rotateWarnings = RotateAllContainers(oldEnc, oldMac, newEnc, newMac, progress, ct);

            // 容器全部轮换后，再用新密钥重写索引
            Store.WithIndexLock(() => Store.SaveIndex(Items, newEnc, newMac));

            // 最后切换配置；SaveConfig 会先写同内容备份，旧包裹密钥不会再留在磁盘上
            Store.SaveConfig(manifest.ToConfig(baseCfg));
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
            return key.Length == 64;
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

    /// <summary>把所有能找到的容器从旧密钥重加密到新密钥；已在新密钥下的容器自动跳过。</summary>
    private List<string> RotateAllContainers(byte[] oldEnc, byte[] oldMac, byte[] newEnc, byte[] newMac,
        IProgress<string>? progress, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var containers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 配置里记录过"用过保险箱"的卷：离线时其上可能有未入索引的容器，轮换会漏掉并永久锁死
        var cfg = Store.LoadConfig(out _);
        if (cfg?.KnownVolumes != null)
        {
            foreach (var root in cfg.KnownVolumes)
            {
                if (string.IsNullOrEmpty(root)) continue;
                bool ready;
                try { ready = new DriveInfo(root).IsReady; }
                catch (Exception) { ready = false; }
                if (!ready)
                    throw new IOException("磁盘 " + root + " 曾存放过保险箱容器，但当前不可用。" +
                                          "请接回该磁盘后再修改主密码，以免未入索引的旧密钥容器被永久锁死。");
            }
        }

        // 索引里记录的容器若位于当前不可用的磁盘，轮换会把它永久留在旧密钥下，必须中止
        foreach (var it in Items)
        {
            if (string.IsNullOrEmpty(it.ContainerPath)) continue;
            if (!File.Exists(it.ContainerPath) && !IsVolumeReady(it.ContainerPath))
                throw new IOException("容器所在磁盘当前不可用：" + it.ContainerPath +
                                      "。请接回该磁盘后再修改主密码，以免把旧密钥容器永久锁死。");
            containers.Add(it.ContainerPath);
        }

        foreach (var dir in EnumerateAllVaultDirsForInit())
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.fv"))
                    containers.Add(f);
            }
            catch (Exception)
            {
                warnings.Add("无法枚举保险箱目录：" + dir);
            }
        }

        int index = 0;
        foreach (var container in containers)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            progress?.Report("正在轮换密钥 " + index + "/" + containers.Count + "…");
            if (!File.Exists(container)) continue;

            try
            {
                RotateOneContainer(container, oldEnc, oldMac, newEnc, newMac, ct);
#if FOLDERVAULT_TESTHOOK
                RotationContainerDone?.Invoke(container);
#endif
            }
            catch (CryptographicException)
            {
                // 两边都解不开 = 容器本身已损坏；不阻塞改密，但必须报告
                warnings.Add("容器已损坏，未能轮换：" + container);
                Audit.Log("rotate", "corrupt-container");
            }
        }

        return warnings;
    }

    private static void RotateOneContainer(string container, byte[] oldEnc, byte[] oldMac,
        byte[] newEnc, byte[] newMac, CancellationToken ct)
    {
        // 已经是新密钥就直接跳过
        if (CanDecryptWith(container, newEnc, newMac, ct)) return;

        var meta = ReadMetaStrict(container, oldEnc, oldMac, ct);

        string tmp = container + ".part." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            byte[] frame = ContainerMeta.BuildFrame(meta);
            using (var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            using (var writer = new CryptoContainerWriter(output, newEnc, newMac, ct))
            {
                writer.Write(frame, 0, frame.Length);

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
}
