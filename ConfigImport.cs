using System.Globalization;
using System.Security.Cryptography;

namespace FolderVault;

/// <summary>
/// Q-15：从恢复副本（config.json 的导出拷贝）导入配置。
/// 关键约束：先证明"这份配置的密钥能打开现有容器"，再备份原配置、原子替换；
/// 任何一步不成立都必须原样退出，绝不把用户唯一的配置覆盖成一份打不开的。
/// </summary>
internal sealed partial class VaultService
{
    public static ImportConfigResult ImportConfigFile(string configPath, string password,
        IEnumerable<string>? extraCandidates = null)
    {
        VaultConfig cfg;
        try
        {
            cfg = Store.ReadConfigAt(configPath);
        }
        catch (Exception ex)
        {
            return new ImportConfigResult
            {
                Message = "这个文件不是有效的 FolderVault 配置：" + ex.Message
            };
        }

        byte[] dataKey;
        try
        {
            dataKey = UnwrapDataKey(cfg, password);
        }
        catch (Exception)
        {
            return new ImportConfigResult { Message = "密码不正确：解不开这份配置里的数据密钥。" };
        }

        byte[] enc = dataKey[..32];
        byte[] mac = dataKey[32..];
        CryptographicOperations.ZeroMemory(dataKey);
        try
        {
            var candidates = CollectImportCandidates(cfg, enc, mac);
            if (extraCandidates != null)
                candidates = candidates.Concat(extraCandidates).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            int tried = 0, verified = 0;
            foreach (string c in candidates.Take(5))
            {
                if (!File.Exists(c)) continue;
                tried++;
                try
                {
                    ContainerMeta.ReadWithHashes(c, enc, mac);
                    verified++;
                }
                catch (Exception)
                {
                    // 单个容器打不开不阻断，但至少要有一个能打开
                }
            }

            if (tried > 0 && verified == 0)
            {
                return new ImportConfigResult
                {
                    Message = "这份配置的密钥打不开当前任何一个容器，可能来自另一个保险箱。已取消导入，原配置未改动。"
                };
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string backup = AppPaths.ConfigFile + ".imported-" + stamp + ".bak";
            string? fail = null;
            Store.WithGlobalLock(() =>
            {
                try
                {
                    if (File.Exists(AppPaths.ConfigFile)) File.Copy(AppPaths.ConfigFile, backup, true);
                    if (File.Exists(AppPaths.ConfigBackup))
                        File.Copy(AppPaths.ConfigBackup, backup + ".bak", true);

                    // 旧版明文台账必须先用导入的密钥封账，否则 SaveConfig 会拒绝写入
                    if (cfg.LegacyProtectedContainers is { Count: > 0 })
                    {
                        cfg.ProtectedLedger = Store.SealLedger(cfg.LegacyProtectedContainers, enc, mac);
                        cfg.LegacyProtectedContainers = null;
                    }
                    Store.SaveConfig(cfg);
                }
                catch (Exception ex)
                {
                    fail = ex.Message;
                }
            });

            if (fail != null)
            {
                // 写主配置失败时，把备份还原回去，避免停在"备份是新的、主配置是旧的"的半截状态
                try
                {
                    if (File.Exists(backup)) File.Copy(backup, AppPaths.ConfigFile, true);
                    if (File.Exists(backup + ".bak")) File.Copy(backup + ".bak", AppPaths.ConfigBackup, true);
                }
                catch (Exception) { }
                Audit.Log("config", "import|failed");
                return new ImportConfigResult { Message = "写入配置失败，已还原原配置：" + fail };
            }

            Audit.Log("config", "import|ok|verified=" + verified.ToString(CultureInfo.InvariantCulture));
            string detail = verified > 0
                ? "已用新配置的密钥验证 " + verified + " 个容器可解密。"
                : "当前没有可验证的容器（空保险箱），已跳过密钥验证。";
            return new ImportConfigResult
            {
                Ok = true,
                BackupPath = backup,
                VerifiedContainers = verified,
                Message = "配置已导入。" + detail + "\n\n请重启 FolderVault，用这份配置对应的主密码解锁。"
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(enc);
            CryptographicOperations.ZeroMemory(mac);
        }
    }

    private static byte[] UnwrapDataKey(VaultConfig cfg, string password)
    {
        byte[] salt = Convert.FromBase64String(cfg.Salt);
        int iterations = cfg.Version >= 4 ? cfg.KdfIterations : Crypto.LegacyIterations;
        var (enc, mac) = Crypto.DeriveKeys(password, salt, iterations);
        try
        {
            byte[] key = Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), enc, mac);
            if (key.Length != 64) throw new CryptographicException("数据密钥长度非法。");
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(enc);
            CryptographicOperations.ZeroMemory(mac);
        }
    }

    /// <summary>可用于"密钥是否匹配"验证的容器：台账里的 .fvlock + 已知卷保险箱目录里的 .fv。</summary>
    private static List<string> CollectImportCandidates(VaultConfig cfg, byte[] enc, byte[] mac)
    {
        var list = new List<string>();
        try
        {
            if (!string.IsNullOrEmpty(cfg.ProtectedLedger))
                list.AddRange(Store.OpenLedger(cfg.ProtectedLedger, enc, mac).Select(e => e.Path));
            if (cfg.LegacyProtectedContainers is { Count: > 0 })
                list.AddRange(cfg.LegacyProtectedContainers.Select(e => e.Path));

            foreach (string volume in cfg.KnownVolumes ?? new List<string>())
            {
                // A-04：新布局（按账户）与 2.5.0 的共用目录都要看；共用目录里只取自己的容器
                string userDir;
                string legacyDir;
                try
                {
                    userDir = Path.Combine(volume, AppPaths.UserVaultDirName);
                    legacyDir = Path.Combine(volume, AppPaths.VaultDirName);
                }
                catch (Exception) { continue; }

                foreach (var dir in new[] { userDir, legacyDir })
                {
                    if (!Directory.Exists(dir)) continue;
                    try
                    {
                        list.AddRange(Directory.EnumerateFiles(dir, "*.fv")
                            .Where(f => Path.GetExtension(f).Equals(".fv", StringComparison.OrdinalIgnoreCase))
                            .Where(f => !string.Equals(dir, legacyDir, StringComparison.OrdinalIgnoreCase) ||
                                        SecurityUtil.FileOwnedByCurrentUser(f)));
                    }
                    catch (Exception) { }
                }
            }
        }
        catch (Exception) { }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
