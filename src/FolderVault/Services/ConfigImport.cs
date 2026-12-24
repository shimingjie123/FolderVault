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
#if FOLDERVAULT_TESTHOOK
    /// <summary>Q15：导入故障注入点（before-save / after-save / before-restore）。</summary>
    public static Action<string>? ConfigImportFaultHook = null;
#endif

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
            // Q14：额外候选与内部收集统一统计——不可访问的额外候选同样是“应有但当前找不到”的线索，
            // 绝不能被当成不存在而误判为“确为空保险箱”。
            if (extraCandidates != null)
            {
                var seenRaw = new HashSet<string>(rawCandidates, StringComparer.OrdinalIgnoreCase);
                foreach (string extra in extraCandidates)
                {
                    if (string.IsNullOrWhiteSpace(extra)) continue;
                    string candidate;
                    try { candidate = Path.GetFullPath(extra); } catch (Exception) { candidate = extra; }
                    if (!seenRaw.Add(candidate)) continue;
                    rawCandidates.Add(candidate);
                    bool usableFile = File.Exists(candidate) &&
                                      (candidate.EndsWith(".fv", StringComparison.OrdinalIgnoreCase) ||
                                       candidate.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase));
                    if (usableFile) continue;
                    expectedHintCount++;
                    try
                    {
                        string root = Path.GetPathRoot(candidate) ?? candidate;
                        if (!new DriveInfo(root).IsReady) offlineRoots.Add(root);
                    }
                    catch (Exception) { offlineRoots.Add(candidate); }
                }
            }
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

            // Q15：唯一且不可覆盖的备份名（含毫秒与随机后缀），并在同一全局锁内核对代际、写入、回滚、回读两份文件
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + "-" +
                           Guid.NewGuid().ToString("N")[..8];
            string backup = AppPaths.ConfigFile + ".imported-" + stamp + ".bak";
            string backupOfBackup = backup + ".bak";
            string fingerprintAtValidation = ConfigFingerprint();
#if FOLDERVAULT_TESTHOOK
            ConfigImportFaultHook?.Invoke("after-validation"); // Q15 测试：验证后、拿锁前允许模拟另一实例改写配置
#endif
            string? fail = null;
            bool restoredConfirmed = false;
            string rollbackProblem = "";
            Store.WithGlobalLock(() =>
            {
                try
                {
                    // 锁内重新核对代际：验证样本期间若其他实例改写了配置，不能把旧验证结果套用到新配置上
                    if (!string.Equals(ConfigFingerprint(), fingerprintAtValidation, StringComparison.Ordinal))
                        throw new IOException("验证期间配置已被其他 FolderVault 实例更新，已取消导入且未改动配置。");
                    if (File.Exists(AppPaths.ConfigFile))
                        File.Copy(AppPaths.ConfigFile, backup, overwrite: false); // 已存在即失败，绝不覆盖旧备份
                    if (File.Exists(AppPaths.ConfigBackup))
                        File.Copy(AppPaths.ConfigBackup, backupOfBackup, overwrite: false);

                    // 旧版明文台账必须先用导入的密钥封账，否则 SaveConfig 会拒绝写入
                    if (cfg.LegacyProtectedContainers is { Count: > 0 })
                    {
                        cfg.ProtectedLedger = Store.SealLedger(cfg.LegacyProtectedContainers, enc, mac);
                        cfg.LegacyProtectedContainers = null;
                    }
#if FOLDERVAULT_TESTHOOK
                    ConfigImportFaultHook?.Invoke("before-save");
#endif
                    Store.SaveConfig(cfg);
#if FOLDERVAULT_TESTHOOK
                    ConfigImportFaultHook?.Invoke("after-save");
#endif
                    // 回读两份文件，确认都已是导入的这份配置
                    var mainBack = Store.ReadConfigAt(AppPaths.ConfigFile);
                    if (!ConfigMatches(mainBack, cfg)) throw new IOException("主配置写入后回读内容不一致。");
                    if (File.Exists(AppPaths.ConfigBackup))
                    {
                        var bakBack = Store.ReadConfigAt(AppPaths.ConfigBackup);
                        if (!ConfigMatches(bakBack, cfg)) throw new IOException("备份配置写入后回读内容不一致。");
                    }
                }
                catch (Exception ex)
                {
                    fail = ex.Message;
                }

                if (fail != null)
                {
                    // 写失败：仍在同一把锁内还原并回读核对；只有确认两份文件与备份逐字节一致才算“已还原”
                    try
                    {
#if FOLDERVAULT_TESTHOOK
                        ConfigImportFaultHook?.Invoke("before-restore");
#endif
                        bool both = true;
                        if (File.Exists(backup))
                        {
                            File.Copy(backup, AppPaths.ConfigFile, overwrite: true);
                            both &= FilesEqual(backup, AppPaths.ConfigFile);
                        }
                        if (File.Exists(backupOfBackup))
                        {
                            File.Copy(backupOfBackup, AppPaths.ConfigBackup, overwrite: true);
                            both &= FilesEqual(backupOfBackup, AppPaths.ConfigBackup);
                        }
                        restoredConfirmed = both;
                        if (!both) rollbackProblem = "还原后回读与备份不一致";
                    }
                    catch (Exception rex)
                    {
                        restoredConfirmed = false;
                        rollbackProblem = rex.Message;
                    }
                }
            });

            if (fail != null)
            {
                Audit.Log("config", "import|failed|" + (restoredConfirmed ? "restored" : "rollback-unconfirmed"));
                if (restoredConfirmed)
                    return new ImportConfigResult { Message = "写入配置失败，已还原原配置并回读核对一致：" + fail };
                return new ImportConfigResult
                {
                    Message = "写入配置失败，且自动还原未能确认（" + rollbackProblem + "）。" +
                              "原配置备份保留在：" + backup +
                              (File.Exists(backupOfBackup) ? " 与 " + backupOfBackup : "") +
                              "\n请勿继续写入，可手工将备份文件复制回 " + AppPaths.ConfigFile + " 后再启动。原始错误：" + fail
                };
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

    private static string ConfigFingerprint()
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigFile)) return "missing";
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(AppPaths.ConfigFile)));
        }
        catch (Exception ex)
        {
            return "unreadable:" + ex.GetType().Name;
        }
    }

    private static bool ConfigMatches(VaultConfig? actual, VaultConfig expected) =>
        actual != null &&
        string.Equals(actual.ConfigId, expected.ConfigId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(actual.WrappedKey, expected.WrappedKey, StringComparison.Ordinal) &&
        string.Equals(actual.Salt, expected.Salt, StringComparison.Ordinal) &&
        actual.Version == expected.Version &&
        actual.KdfIterations == expected.KdfIterations;

    private static bool FilesEqual(string a, string b)
    {
        try
        {
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception) { return false; }
    }
}
