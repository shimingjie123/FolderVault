using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

internal sealed class HealthItem
{
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>ok / warn / fail / info</summary>
    public string Status { get; set; } = "ok";
    public string Detail { get; set; } = "";
    public string FixLabel { get; set; } = "";
    /// <summary>需要 UI 特殊处理的修复入口（如 security=打开密保设置）。</summary>
    public string FixKey { get; set; } = "";
    public Func<string>? Fix { get; set; }
}

internal sealed class HealthReport
{
    public List<HealthItem> Items { get; } = new();
    public int Failed => Items.Count(i => i.Status == "fail");
    public int Warned => Items.Count(i => i.Status == "warn");
    public bool Healthy => Failed == 0 && Warned == 0;

    public string Summary => Healthy
        ? "全部 " + Items.Count.ToString(CultureInfo.InvariantCulture) + " 项检查通过。"
        : "检查 " + Items.Count + " 项：" + Failed + " 项异常，" + Warned + " 项提醒。";

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("FolderVault 健康检查 — " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.AppendLine(Summary);
        sb.AppendLine();
        foreach (var i in Items)
        {
            string mark = i.Status switch { "ok" => "正常", "warn" => "提醒", "fail" => "异常", _ => "信息" };
            sb.AppendLine("[" + mark + "] " + i.Title);
            if (i.Detail.Length > 0) sb.AppendLine("        " + i.Detail.Replace("\n", "\n        ", StringComparison.Ordinal));
        }
        return sb.ToString();
    }
}

/// <summary>Q-16：七项三方对账（配置 / 密钥 / 索引 / 容器 / 台账 / 卷 / 临时与锁）。</summary>
internal sealed partial class VaultService
{
    public HealthReport RunHealthCheck(bool fullHmac, IProgress<string>? progress = null)
    {
        var report = new HealthReport();

        progress?.Report("检查配置与备份…");
        CheckConfig(report);

        progress?.Report("检查密钥自检…");
        CheckKeys(report);

        progress?.Report("检查索引…");
        CheckIndex(report);

        progress?.Report("检查容器…");
        CheckContainers(report, fullHmac);

        progress?.Report("核对文件登记表…");
        CheckLedger(report);

        progress?.Report("检查磁盘可用性…");
        CheckVolumes(report);

        progress?.Report("检查数据位置…");
        CheckVaultRoot(report);

        progress?.Report("检查临时残留与防误删锁…");
        CheckTempAndLocks(report);

        Audit.Log("health", "run|full=" + (fullHmac ? 1 : 0) + "|fail=" + report.Failed + "|warn=" + report.Warned);
        return report;
    }

    private void CheckConfig(HealthReport report)
    {
        var item = new HealthItem { Key = "config", Title = "配置与恢复副本" };
        report.Items.Add(item);
        try
        {
            if (!File.Exists(AppPaths.ConfigFile))
            {
                item.Status = "fail";
                item.Detail = "config.json 丢失。其余数据无法解锁，请用恢复副本或重建配置。";
                return;
            }

            var cfg = Store.LoadConfig(out bool fromBackup);
            if (cfg == null)
            {
                item.Status = "fail";
                item.Detail = "config.json 与恢复副本都无法读取。";
                return;
            }
            if (fromBackup)
            {
                item.Status = "warn";
                item.Detail = "主配置损坏，当前使用恢复副本。";
                item.FixLabel = "用当前配置重写主副本";
                item.Fix = () =>
                {
                    SaveConfigSealed(cfg);
                    return "已重写 config.json 与其恢复副本。";
                };
            }

            bool backupOk = Store.ConfigBackupMatches(cfg, EncKey, MacKey);
            if (!backupOk)
            {
                item.Status = "warn";
                item.Detail = (item.Detail.Length > 0 ? item.Detail + "\n" : "") +
                              "恢复副本缺失、损坏或与主配置不一致（可能停在改密中途）。";
                item.FixLabel = "重建恢复副本";
                item.Fix = () =>
                {
                    SaveConfigSealed(cfg);
                    return "已重建 config.json.bak，与主配置一致。";
                };
            }

            string kdf = cfg.KdfIterations >= Crypto.DefaultIterations
                ? "KDF 迭代 " + cfg.KdfIterations.ToString(CultureInfo.InvariantCulture) + " 次"
                : "KDF 迭代偏低：" + cfg.KdfIterations.ToString(CultureInfo.InvariantCulture) + " 次";
            if (cfg.KdfIterations < Crypto.DefaultIterations)
            {
                item.Status = "warn";
                item.Detail = (item.Detail.Length > 0 ? item.Detail + "\n" : "") + kdf + "（下次解锁会自动升级）。";
            }
            else if (item.Detail.Length == 0)
            {
                item.Detail = kdf + "；主配置与恢复副本一致。";
            }

            if (cfg.QaSalt.Length > 0 &&
                (cfg.QaQuestionIds.Count != 3 || cfg.QaWrappedSecret.Length == 0 ||
                 cfg.SecretWrappedByDataKey.Length == 0 || cfg.DataKeyWrappedBySecret.Length == 0))
            {
                item.Status = "warn";
                item.Detail += "\n密保问题数据不完整（设置了盐但字段缺失），找回可能失败。";
                item.FixLabel = "重设密保问题";
                item.FixKey = "security";
            }
            else if (cfg.QaSalt.Length == 0)
            {
                item.Detail += "\n未设置密保问题：忘记主密码时无法找回（不影响使用）。";
            }

            // A-03：恢复密钥
            bool rkAny = cfg.RkSalt.Length > 0 || cfg.RkWrappedSecret.Length > 0 || cfg.RkKdfIterations != 0;
            if (rkAny && (cfg.RkSalt.Length == 0 || cfg.RkWrappedSecret.Length == 0 ||
                          cfg.RkKdfIterations == 0 || cfg.SecretWrappedByDataKey.Length == 0 ||
                          cfg.DataKeyWrappedBySecret.Length == 0))
            {
                item.Status = "warn";
                item.Detail += "\n恢复密钥数据不完整（字段缺失），用它找回可能失败。";
                if (item.FixLabel.Length == 0) item.FixLabel = "重设恢复密钥";
                item.FixKey = "recovery-key";
            }
            else if (rkAny)
            {
                item.Detail += "\n已设置恢复密钥（12 位，60 bit）。";
            }
            else
            {
                item.Detail += "\n未设置恢复密钥。";
            }
        }
        catch (Exception ex)
        {
            item.Status = "fail";
            item.Detail = "读取配置失败：" + ex.Message;
        }
    }

    private void CheckKeys(HealthReport report)
    {
        var item = new HealthItem { Key = "keys", Title = "数据密钥自检" };
        report.Items.Add(item);
        try
        {
            byte[] probe = RandomNumberGenerator.GetBytes(64);
            byte[] sealedBytes = Crypto.EncryptBytes(probe, EncKey, MacKey);
            byte[] opened = Crypto.DecryptBytes(sealedBytes, EncKey, MacKey);
            bool ok = CryptographicOperations.FixedTimeEquals(probe, opened);
            CryptographicOperations.ZeroMemory(probe);
            CryptographicOperations.ZeroMemory(opened);
            item.Status = ok ? "ok" : "fail";
            item.Detail = ok
                ? "加密/解密与 HMAC 校验往返一致；本会话密钥可用。"
                : "密钥往返自检失败：当前密钥不可信，请重新解锁。";
        }
        catch (Exception ex)
        {
            item.Status = "fail";
            item.Detail = "密钥自检异常：" + ex.Message;
        }
    }

    private void CheckIndex(HealthReport report)
    {
        var item = new HealthItem { Key = "index", Title = "索引主备与条目" };
        report.Items.Add(item);
        try
        {
            bool hasMain = File.Exists(AppPaths.IndexFile);
            bool hasBackup = File.Exists(AppPaths.IndexBackup);
            long genMain = hasMain ? Store.ReadIndexGeneration(AppPaths.IndexFile, EncKey, MacKey) : -1;
            long genBackup = hasBackup ? Store.ReadIndexGeneration(AppPaths.IndexBackup, EncKey, MacKey) : -1;

            var duplicates = Items.GroupBy(i => i.Id, StringComparer.Ordinal)
                .Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            var orphan = Items.Where(i => !File.Exists(i.ContainerPath) &&
                                          string.IsNullOrEmpty(i.PendingPath) &&
                                          IsVolumeReady(i.ContainerPath)).ToList();

            var parts = new List<string>
            {
                "主索引 " + (hasMain ? "代际 " + genMain : "缺失") +
                "；备份 " + (hasBackup ? "代际 " + genBackup : "缺失"),
                "条目 " + Items.Count + " 条"
            };
            if (IndexRestoredFromBackup) parts.Add("本次从备份加载");
            if (IndexDamaged) parts.Add("本次检测到索引损坏并已重建标记");
            if (IndexMissing) parts.Add("索引曾整体缺失");
            int walRecords = Store.WalRecordCount(MacKey);
            if (walRecords > 0) parts.Add("增量日志 " + walRecords + " 条待压缩");
            if (duplicates.Count > 0) parts.Add("重复 ID " + duplicates.Count + " 个");
            if (orphan.Count > 0) parts.Add("容器缺失 " + orphan.Count + " 条");

            item.Detail = string.Join("；", parts);
            if (duplicates.Count > 0 || orphan.Count > 0 || IndexDamaged)
            {
                item.Status = "warn";
                item.FixLabel = "按磁盘重建索引";
                item.Fix = () =>
                {
                    var r = RebuildFromContainers();
                    return "重建完成：扫描 " + r.Scanned + "，补回 " + r.Added + "，跳过 " + r.Skipped +
                           (r.Corrupt > 0 ? "，损坏 " + r.Corrupt : "") + "。";
                };
            }
            else if (!hasMain || !hasBackup || genMain < 0 || genBackup < 0)
            {
                item.Status = "warn";
                item.FixLabel = "重建索引文件";
                item.Fix = () =>
                {
                    Persist();
                    return "已按当前条目重写 index.bin 与备份。";
                };
            }
        }
        catch (Exception ex)
        {
            item.Status = "fail";
            item.Detail = "索引检查失败：" + ex.Message;
        }
    }

    private void CheckContainers(HealthReport report, bool fullHmac)
    {
        var item = new HealthItem { Key = "container", Title = "容器存在性与 HMAC 抽检" };
        report.Items.Add(item);
        try
        {
            var present = Items.Where(i => File.Exists(i.ContainerPath)).ToList();
            int missing = Items.Count - present.Count;
            var sample = fullHmac
                ? present
                : present.OrderBy(_ => RandomNumberGenerator.GetInt32(int.MaxValue))
                    .Take(Math.Min(present.Count, Math.Max(5, present.Count / 10)))
                    .ToList();

            int bad = 0;
            var errors = new List<string>();
            foreach (var it in sample)
            {
                var (ok, error) = VerifyItemIntegrity(it);
                if (!ok)
                {
                    bad++;
                    if (errors.Count < 3) errors.Add(it.Name + "：" + error);
                }
            }

            item.Detail = "容器 " + present.Count + "/" + Items.Count +
                          " 个在位；校验 " + sample.Count + " 个" +
                          (fullHmac ? "（全量）" : "（抽样）") +
                          (bad > 0 ? "，失败 " + bad + " 个" : "，全部通过") +
                          (missing > 0 ? "；" + missing + " 条记录找不到容器" : "") +
                          (errors.Count > 0 ? "\n" + string.Join("\n", errors) : "");
            item.Status = bad > 0 ? "fail" : missing > 0 ? "warn" : "ok";
            if (missing > 0)
            {
                item.FixLabel = "按磁盘重建索引";
                item.Fix = () =>
                {
                    var r = RebuildFromContainers();
                    return "重建完成：扫描 " + r.Scanned + "，补回 " + r.Added + "，跳过 " + r.Skipped + "。";
                };
            }
        }
        catch (Exception ex)
        {
            item.Status = "fail";
            item.Detail = "容器检查失败：" + ex.Message;
        }
    }

    private void CheckLedger(HealthReport report)
    {
        var item = new HealthItem { Key = "ledger", Title = "文件登记表与索引对账" };
        report.Items.Add(item);
        try
        {
            if (LedgerDamaged)
            {
                item.Status = "fail";
                item.Detail = "加密台账无法解开：改密会漏掉 .fvlock，已暂停相关操作。";
                return;
            }

            var ledger = LedgerSnapshot();
            var inIndex = Items.Where(i => i.Protected &&
                                           i.ContainerPath.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                .ToList();
            var indexPaths = new HashSet<string>(inIndex.Select(i => i.ContainerPath), StringComparer.OrdinalIgnoreCase);
            var ledgerPaths = new HashSet<string>(ledger.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);

            var missingFiles = ledger.Where(e => !File.Exists(e.Path)).ToList();
            var notInLedger = inIndex.Where(i => !ledgerPaths.Contains(i.ContainerPath)).ToList();
            var notInIndex = ledger.Where(e => File.Exists(e.Path) && !indexPaths.Contains(e.Path)).ToList();

            item.Detail = "台账 " + ledger.Count + " 条；索引中受保护项 " + inIndex.Count + " 条" +
                          (missingFiles.Count > 0 ? "；台账里 " + missingFiles.Count + " 个 .fvlock 已不存在" : "") +
                          (notInLedger.Count > 0 ? "；" + notInLedger.Count + " 条索引项未登记" : "") +
                          (notInIndex.Count > 0 ? "；" + notInIndex.Count + " 个 .fvlock 未进索引" : "");

            if (missingFiles.Count > 0 || notInLedger.Count > 0 || notInIndex.Count > 0)
            {
                item.Status = "warn";
                item.FixLabel = "修复台账";
                item.Fix = () =>
                {
                    int removed = 0;
                    foreach (var e in missingFiles) removed += RemoveLedgerEntries(e.Id);
                    var cfg = LoadConfigWithLedger();
                    bool added = SyncLedgerFromItems(cfg, Items);
                    if (added) SaveConfigSealed(cfg);
                    int recovered = notInIndex.Count > 0 ? RebuildFromContainers().Added : 0;
                    return "已移除 " + removed + " 条失效登记" + (added ? "，补登记缺失项" : "") +
                           (recovered > 0 ? "，索引补回 " + recovered + " 项" : "") + "。";
                };
            }
        }
        catch (Exception ex)
        {
            item.Status = "fail";
            item.Detail = "台账检查失败：" + ex.Message;
        }
    }

    private void CheckVolumes(HealthReport report)
    {
        var item = new HealthItem { Key = "volume", Title = "保险箱所在磁盘" };
        report.Items.Add(item);
        try
        {
            var cfg = LoadConfigWithLedger();
            var roots = (cfg.KnownVolumes ?? new List<string>()).Where(r => !string.IsNullOrEmpty(r)).Distinct().ToList();
            var offline = roots.Where(r => !IsVolumeReady(r)).ToList();
            item.Detail = roots.Count == 0
                ? "没有登记过的卷（尚未使用过保险箱）。"
                : "登记 " + roots.Count + " 个卷：" + string.Join("、", roots) +
                  (offline.Count > 0 ? "；当前不可用：" + string.Join("、", offline) : "；全部可用");
            item.Status = offline.Count > 0 ? "warn" : "ok";
            if (offline.Count > 0)
            {
                item.FixLabel = "重新检测";
                item.Fix = () =>
                {
                    var again = roots.Where(r => !IsVolumeReady(r)).ToList();
                    return again.Count == 0 ? "所有卷均已可用。" : "仍不可用：" + string.Join("、", again);
                };
            }
        }
        catch (Exception ex)
        {
            item.Status = "warn";
            item.Detail = "无法读取卷登记：" + ex.Message;
        }
    }

    /// <summary>
    /// A-11：数据位置是否可用、索引里的容器是否都落在已知位置。
    /// 配置被回滚（用了旧 config.json.bak）时，库能打开但扫描/改密看不到新位置的容器，
    /// 这项检查就是专门用来提前发现这种情况的。
    /// </summary>
    private void CheckVaultRoot(HealthReport report)
    {
        var item = new HealthItem { Key = "vaultroot", Title = "保险箱数据位置" };
        report.Items.Add(item);
        try
        {
            string root = AppPaths.CustomRoot;
            var lines = new List<string>();
            lines.Add(root.Length == 0
                ? "位置：默认（每个磁盘根目录各一个 .fvaulthide-u-<账户>）"
                : "位置：" + root);

            if (root.Length > 0)
            {
                bool exists;
                try { exists = Directory.Exists(root); }
                catch (Exception) { exists = false; }

                if (!exists)
                {
                    item.Status = "warn";
                    lines.Add("自定义目录当前不存在或无法访问。如果是磁盘没接上，请接回后再操作。");
                }
                else
                {
                    var cfg = LoadConfigWithLedger();
                    string saved = cfg.VaultRootSerial ?? "";
                    string now = PathSafety.VolumeSerialOf(root);
                    if (saved.Length > 0 && now.Length > 0 &&
                        !string.Equals(saved, now, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Status = "warn";
                        lines.Add("目录所在磁盘的卷序列号与登记不一致（常见于盘符变了）。" +
                                  "请用「工具 → 更改保险箱数据位置…」重新指向同一块盘。");
                    }
                }
            }

            var scopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in EnumerateVaultDirScopes(true))
            {
                try { scopes.Add(Path.GetFullPath(s.Path)); } catch (Exception) { }
            }

            int outside = 0;
            foreach (var it in Items)
            {
                if (it.Protected || string.IsNullOrEmpty(it.ContainerPath)) continue;
                try
                {
                    string? dir = Path.GetDirectoryName(it.ContainerPath);
                    if (string.IsNullOrEmpty(dir)) continue;
                    if (!scopes.Contains(Path.GetFullPath(dir))) outside++;
                }
                catch (Exception) { }
            }
            if (outside > 0)
            {
                item.Status = "warn";
                lines.Add("有 " + outside + " 条记录的容器不在已知数据位置（可能配置被回滚过）。" +
                          "这些容器仍能打开/恢复，但重建与改密可能漏掉，请用「更改保险箱数据位置…」重新指向。");
            }

            if (AppPaths.RootHistory.Count > 0)
                lines.Add("历史位置（仍会被扫描）：" + string.Join("、", AppPaths.RootHistory));

            item.Detail = string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            item.Status = "warn";
            item.Detail = "无法检查数据位置：" + ex.Message;
        }
    }

    private void CheckTempAndLocks(HealthReport report)
    {
        var temp = new HealthItem { Key = "temp", Title = "临时目录残留明文" };
        report.Items.Add(temp);
        try
        {
            int openDirs = 0;
            long bytes = 0;
            if (Directory.Exists(AppPaths.TempRoot))
            {
                foreach (string dir in Directory.EnumerateDirectories(AppPaths.TempRoot))
                {
                    if (!Path.GetFileName(dir).StartsWith("open_", StringComparison.Ordinal)) continue;
                    openDirs++;
                    foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { bytes += new FileInfo(f).Length; } catch (Exception) { }
                    }
                }
            }
            bool kept = Directory.Exists(AppPaths.KeepDir) &&
                        Directory.EnumerateFileSystemEntries(AppPaths.KeepDir).Any();
            temp.Detail = (openDirs == 0 ? "没有遗留的明文工作目录。" : openDirs + " 个未清理的打开副本（约 " + Uninstall.SizeText(bytes) + "）。") +
                          (kept ? "\n另保留了用户选择留下的副本（%TEMP%\\FolderVault\\kept）。" : "");
            temp.Status = openDirs > 0 ? "warn" : "ok";
            if (openDirs > 0)
            {
                temp.FixLabel = "立即清理";
                temp.Fix = () =>
                {
                    int left = CleanupLeftovers();
                    return left == 0 ? "已清理全部残留明文。" : "还有 " + left + " 个正在使用，稍后自动清理。";
                };
            }
        }
        catch (Exception ex)
        {
            temp.Status = "warn";
            temp.Detail = "无法检查临时目录：" + ex.Message;
        }

        var lockItem = new HealthItem { Key = "lock", Title = "防误删锁与恢复日志" };
        report.Items.Add(lockItem);
        try
        {
            var failures = Journal.TakeClearFailures();
            var parts = new List<string> { "登记锁 " + LockedPaths.Count + " 个" };
            if (failures.Count > 0) parts.Add(failures.Count + " 个恢复日志删不掉");
            string probe = Path.Combine(AppPaths.Root, ".lock-probe-" + Guid.NewGuid().ToString("N")[..6]);
            string lockProbe = "";
            try
            {
                File.WriteAllText(probe, "probe");
                var lr = FileLock.Lock(probe);
                bool ro = (File.GetAttributes(probe) & FileAttributes.ReadOnly) != 0;
                var ur = lr.Ok ? FileLock.Unlock(probe) : lr;
                lockProbe = lr.Ok && ro && ur.Ok ? "拒绝规则自检通过" : "拒绝规则自检失败";
            }
            catch (Exception)
            {
                lockProbe = "无法自检（权限不足）";
            }
            finally
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch (Exception) { }
            }
            parts.Add(lockProbe);
            lockItem.Detail = string.Join("；", parts);
            lockItem.Status = failures.Count > 0 ? "warn" : "ok";
            if (failures.Count > 0)
            {
                lockItem.FixLabel = "重试清理日志";
                lockItem.Fix = () =>
                {
                    var left = Journal.RetryClearFailures(failures.Select(f => f.Path));
                    return left.Count == 0 ? "已删除全部待清理的恢复日志。" : "仍有 " + left.Count + " 个删不掉。";
                };
            }
        }
        catch (Exception ex)
        {
            lockItem.Status = "warn";
            lockItem.Detail = "检查防误删锁失败：" + ex.Message;
        }
    }
}
