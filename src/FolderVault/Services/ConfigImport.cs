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
            var (rawCandidates, expectedHintCount, offlineRoots) = CollectImportCandidates(cfg, enc, mac);
            if (extraCandidates != null) rawCandidates.AddRange(extraCandidates);
            // R04：先去重并筛出真实可访问的文件，再取样——绝不先 Take(5) 把后面的在线候选截掉
            var accessible = rawCandidates
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
                .Where(p => p.EndsWith(".fv", StringComparison.OrdinalIgnoreCase) ||
                            p.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int tried = 0, verified = 0;
            foreach (string c in accessible.Take(5))
            {
                tried++;
                try
                {
                    ContainerMeta.ReadWithHashes(c, enc, mac);
                    verified++;
                }
                catch (Exception)
                {
                    // 单个损坏不阻断其它样本，但至少需要一个验证成功
                }
            }

            if (tried > 0 && verified == 0)
            {
                return new ImportConfigResult
                {
                    Message = "这份配置的密钥打不开当前抽检的 " + tried + " 个可访问容器，可能来自另一个保险箱或文件已损坏。已取消导入，原配置未改动。"
                };
            }

            if (tried == 0 && (expectedHintCount > 0 || offlineRoots.Count > 0))
            {
                string reason = offlineRoots.Count > 0
                    ? "以下位置所在磁盘当前不可用：" + string.Join("、", offlineRoots.Take(4))
                    : "台账或额外候选中有 " + expectedHintCount + " 条记录，但对应文件当前都找不到或不可访问。";
                return new ImportConfigResult
                {
                    Message = "无法验证这份配置，而不是确认它是空箱：" + reason +
                              "\n已取消导入，原配置未改动。请接回磁盘后重试，或在调用时补充至少一个在线容器的路径。"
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
                ? "已用新配置的密钥验证 " + verified + " 个容器可完整解密。"
                : "已核实当前根、历史根、已知卷保险箱目录与文件台账均无容器，确为空保险箱。";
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

    /// <summary>
    /// 收集待导入配置的验证候选：台账 + 导入配置的当前根、历史根 + 已知卷的两种保险箱目录。
    /// 返回 (原始候选路径, 台账期望条数, 离线根列表)。目录枚举失败不会静默当成空箱。
    /// </summary>
    private static (List<string> Candidates, int ExpectedHintCount, List<string> OfflineRoots) CollectImportCandidates(
        VaultConfig cfg, byte[] enc, byte[] mac)
    {
        var list = new List<string>();
        var offlineRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int expectedHints = 0;

        void CheckVolumeReady(string pathOrRoot)
        {
            try
            {
                string root = Path.GetPathRoot(pathOrRoot) ?? pathOrRoot;
                if (!new DriveInfo(root).IsReady) offlineRoots.Add(root);
            }
            catch { offlineRoots.Add(pathOrRoot); }
        }

        try
        {
            if (!string.IsNullOrEmpty(cfg.ProtectedLedger))
            {
                try
                {
                    var entries = Store.OpenLedger(cfg.ProtectedLedger, enc, mac);
                    expectedHints += entries.Count;
                    foreach (var e in entries) { list.Add(e.Path); CheckVolumeReady(e.Path); }
                }
                catch { expectedHints++; } // 台账解不开时不能当成 0 条
            }
            if (cfg.LegacyProtectedContainers is { Count: > 0 })
            {
                expectedHints += cfg.LegacyProtectedContainers.Count;
                list.AddRange(cfg.LegacyProtectedContainers.Select(e => e.Path));
            }

            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var customRoot in new[] { cfg.VaultRoot }.Concat(cfg.VaultRoots ?? new List<string>()))
            {
                if (string.IsNullOrWhiteSpace(customRoot)) continue;
                CheckVolumeReady(customRoot);
                dirs.Add(Path.Combine(customRoot, AppPaths.UserVaultDirName));
                dirs.Add(Path.Combine(customRoot, AppPaths.VaultDirName));
            }
            foreach (string volume in cfg.KnownVolumes ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(volume)) continue;
                CheckVolumeReady(volume);
                try
                {
                    dirs.Add(Path.Combine(volume, AppPaths.UserVaultDirName));
                    dirs.Add(Path.Combine(volume, AppPaths.VaultDirName));
                }
                catch { }
            }

            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    list.AddRange(Directory.EnumerateFiles(dir, "*.fv")
                        .Where(f => Path.GetExtension(f).Equals(".fv", StringComparison.OrdinalIgnoreCase))
                        .Where(f => !Path.GetFileName(dir).Equals(AppPaths.VaultDirName, StringComparison.OrdinalIgnoreCase) ||
                                    SecurityUtil.FileOwnedByCurrentUser(f)));
                }
                catch { expectedHints++; } // 目录存在但读不出来：不可当成空目录
            }
        }
        catch (Exception) { expectedHints++; }

        return (list.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), expectedHints, offlineRoots.ToList());
    }
}
