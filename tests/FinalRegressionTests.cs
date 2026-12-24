using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FolderVault;

namespace FolderVault.Tests;

/// <summary>
/// 最终整改（e1e8d40 发布前终审）集成回归。所有用例只在隔离临时目录与合成样本上运行：
/// 绝不枚举或触碰真实保险箱、真实用户数据与真实磁盘根。
/// </summary>
internal static class FinalRegressionTests
{
    public static void Run(string work, Action<string, bool> check)
    {
        Console.WriteLine("== 最终整改回归（V02 隔离 / C3 / S2 / M1 ...）==");
        TestV02Isolation("V02", work, check);
        TestC3RotationResume(work, check);
        TestS2IndexRecoveryFlags(work, check);
        TestM1MoveTargetVerification(work, check);
        TestC1C2ConfigImport(work, check);
        TestT1CleanupRegistrationRace(work, check);
        TestT2Cancellation(work, check);
        TestT3MoveJournalInspection(work, check);
        TestU1RebuildOutcomeStates(work, check);
        TestM2PreviewAndU3ResultFlags(work, check);
    }

    // ---------- C1 / C2：配置导入回滚与并发基线 ----------

    private static void TestC1C2ConfigImport(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- C1/C2 配置导入回滚与并发基线 --");
        const string pw = "C1-Import-Pass1";
        foreach (string mode in new[] { "both", "main-only", "backup-only", "none" })
        {
            using var s = new IsolatedScope(work, "c1-" + mode);
            var svc = VaultService.Create(pw);
            check("C1 前置(" + mode + ")：合成样本隐藏成功", svc.Hide(s.NewSource("c1-src.txt", "c1-body")).Ok);
            string export = Path.Combine(s.Base, "export.json");
            File.Copy(AppPaths.ConfigFile, export, true);

            if (mode is "main-only" or "none") { if (File.Exists(AppPaths.ConfigBackup)) File.Delete(AppPaths.ConfigBackup); }
            if (mode is "backup-only" or "none")
            {
                if (mode == "backup-only")
                {
                    // 主配置缺失、备份保留为完整有效配置
                    if (!File.Exists(AppPaths.ConfigBackup)) File.Copy(AppPaths.ConfigFile, AppPaths.ConfigBackup, true);
                }
                File.Delete(AppPaths.ConfigFile);
            }
            bool origMain = File.Exists(AppPaths.ConfigFile);
            bool origBak = File.Exists(AppPaths.ConfigBackup);
            byte[]? origMainBytes = origMain ? File.ReadAllBytes(AppPaths.ConfigFile) : null;
            byte[]? origBakBytes = origBak ? File.ReadAllBytes(AppPaths.ConfigBackup) : null;
            string origRoot = AppPaths.CustomRoot;
            var origHist = AppPaths.RootHistory.ToList();

            VaultService.ConfigImportFaultHook = p => { if (p == "after-save") throw new IOException("模拟保存后失败"); };
            var res = VaultService.ImportConfigFile(export, pw);
            VaultService.ConfigImportFaultHook = null;

            bool mainOk = origMain
                ? File.Exists(AppPaths.ConfigFile) && File.ReadAllBytes(AppPaths.ConfigFile).AsSpan().SequenceEqual(origMainBytes)
                : !File.Exists(AppPaths.ConfigFile);
            bool bakOk = origBak
                ? File.Exists(AppPaths.ConfigBackup) && File.ReadAllBytes(AppPaths.ConfigBackup).AsSpan().SequenceEqual(origBakBytes)
                : !File.Exists(AppPaths.ConfigBackup);
            bool rootOk = string.Equals(AppPaths.CustomRoot, origRoot, StringComparison.OrdinalIgnoreCase) &&
                          AppPaths.RootHistory.SequenceEqual(origHist, StringComparer.OrdinalIgnoreCase);
            check("C1 回滚(" + mode + ")：主备存在性/原始字节与运行时根均恢复，提示已还原",
                !res.Ok && res.Message.Contains("已还原", StringComparison.Ordinal) && mainOk && bakOk && rootOk);

            if (origMain || origBak)
            {
                string next = s.NewSource("c1-next.txt", "next-after-rollback");
                VaultService? fresh = null;
                try { fresh = VaultService.TryUnlock(pw); } catch { }
                string? vaultRoot = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
                bool hiddenOk = fresh != null && fresh.Hide(next).Ok &&
                                fresh.Items.Any(it => it.Name == "c1-next.txt" &&
                                    it.ContainerPath.StartsWith(Path.GetFullPath(vaultRoot!), StringComparison.OrdinalIgnoreCase));
                check("C1 回滚(" + mode + ")：下一次新增仍落在导入前的保险箱位置", hiddenOk);
            }
        }

        // C2：采样中途 / 读完样本后另一实例更新数据位置 → 旧验证结果必须作废
        foreach (string point in new[] { "during-sampling", "after-validation" })
        {
            using var s = new IsolatedScope(work, "c2-" + point);
            const string pw2 = "C2-Import-Pass2";
            var svc = VaultService.Create(pw2);
            string src = s.NewSource("c2-src.txt", "c2-body");
            check("C2 前置(" + point + ")：合成样本隐藏成功", svc.Hide(src).Ok);
            string export = Path.Combine(s.Base, "c2-export.json");
            File.Copy(AppPaths.ConfigFile, export, true);
            string target = s.NewCustomDir("c2-moved-" + point);
            bool fired = false;
            VaultService.ConfigImportFaultHook = p =>
            {
                if (p != point) return;
                fired = true;
                var mv = svc.MoveVaultRoot(target);
                if (!mv.Ok) throw new IOException("测试注入：模拟位置更新失败：" + mv.Message);
            };
            var res = VaultService.ImportConfigFile(export, pw2);
            VaultService.ConfigImportFaultHook = null;
            bool configStillMoved = Store.LoadConfig(out _)!.VaultRoot != null &&
                                    string.Equals(Path.GetFullPath(Store.LoadConfig(out _)!.VaultRoot!), Path.GetFullPath(target),
                                        StringComparison.OrdinalIgnoreCase);
            check("C2 " + point + "：另一实例已更新位置时拒绝旧验证结果且不改动现配置",
                fired && !res.Ok && res.Message.Contains("其他 FolderVault 实例更新", StringComparison.Ordinal) &&
                configStillMoved);
        }

        // C2：未完成的改密/搬迁事务存在时导入必须直接拒绝
        using (var s = new IsolatedScope(work, "c2-pending"))
        {
            const string pw3 = "C2-Import-Pass3";
            var svc = VaultService.Create(pw3);
            check("C2 前置：合成样本隐藏成功", svc.Hide(s.NewSource("c2p.txt", "c2p-body")).Ok);
            string export = Path.Combine(s.Base, "c2p-export.json");
            File.Copy(AppPaths.ConfigFile, export, true);
            byte[] before = File.ReadAllBytes(AppPaths.ConfigFile);
            Directory.CreateDirectory(Path.GetDirectoryName(RotationManifest.FilePath)!);
            File.WriteAllText(RotationManifest.FilePath, "{}");
            var res = VaultService.ImportConfigFile(export, pw3);
            try { File.Delete(RotationManifest.FilePath); } catch { }
            check("C2 存在未完成改密事务（rotate.json）时导入被拒绝且配置不变",
                !res.Ok && res.Message.Contains("未完成", StringComparison.Ordinal) &&
                File.ReadAllBytes(AppPaths.ConfigFile).AsSpan().SequenceEqual(before));
        }
    }

    // ---------- T1：清理与新登记并发 ----------

    private static void TestT1CleanupRegistrationRace(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- T1 临时副本清理登记竞态 --");
        using var s = new IsolatedScope(work, "t1");
        VaultService.Create("T1-Pass-1");
        string dir = Path.Combine(AppPaths.TempRoot, "open_t1_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.txt"), "t1-original");
        VaultService.RegisterAndMarkBaselineForTest(dir);

        bool refreshed = false;
        VaultService.TempWorkspacePreDeleteHook = p =>
        {
            if (!string.Equals(p, dir, StringComparison.OrdinalIgnoreCase) || refreshed) return;
            refreshed = true;
            // 模拟指纹核对期间另一实例/刷新动作更新登记（新版本）：旧清理任务必须跳过
            VaultService.RegisterAndMarkBaselineForTest(dir);
        };
        int failed1 = VaultService.CleanupLeftovers();
        VaultService.TempWorkspacePreDeleteHook = null;
        check("T1 指纹核对期间登记被刷新：旧任务不删除该副本、不改写新登记",
            refreshed && failed1 == 0 && Directory.Exists(dir) &&
            File.ReadAllText(Path.Combine(dir, "a.txt")) == "t1-original");

        int failed2 = VaultService.CleanupLeftovers();
        check("T1 下一轮按最新登记重新核对并清理完成", failed2 == 0 && !Directory.Exists(dir));
    }

    // ---------- T2：取消贯穿清理与卸载流程的安全点 ----------

    private static void TestT2Cancellation(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- T2 取消贯穿 --");
        using var s = new IsolatedScope(work, "t2");
        VaultService.Create("T2-Pass-1");
        string dir = Path.Combine(AppPaths.TempRoot, "open_t2_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "b.txt"), "t2-body");
        VaultService.RegisterAndMarkBaselineForTest(dir);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int left = VaultService.CleanupLeftovers(null, cts.Token);
        check("T2 取消令牌传入清理：已取消时首个目录前即停止并报告未清理，不删除任何副本",
            left > 0 && Directory.Exists(dir) && File.Exists(Path.Combine(dir, "b.txt")));
        int after = VaultService.CleanupLeftovers();
        check("T2 清除取消后可正常完成清理", after == 0 && !Directory.Exists(dir));
    }

    // ---------- T3：搬迁计划四态检查 ----------

    private static void TestT3MoveJournalInspection(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- T3 搬迁计划四态检查 --");
        using var s = new IsolatedScope(work, "t3");
        const string pw = "T3-Pass-1";
        var svc = VaultService.Create(pw);
        var hidden = svc.Hide(s.NewSource("t3-src.txt", "t3-body"));
        check("T3 前置：合成样本隐藏成功", hidden.Ok);
        var item = svc.Items.Single();
        string newRoot = s.NewCustomDir("t3-newroot");

        var miss = MoveJournal.Inspect(svc.EncKey, svc.MacKey);
        var opsMiss = svc.InspectPendingOperations();
        check("T3 确实不存在：Inspected=Missing，待办检查报告无搬迁待办",
            miss.State == MoveJournalState.Missing && !opsMiss.MovePending && !opsMiss.CheckFailed);

        string planFile = MoveJournal.FilePath;
        string dest = Path.Combine(newRoot, AppPaths.UserVaultDirName, Path.GetFileName(item.ContainerPath));
        var plan = new MovePlan
        {
            Version = 2,
            Phase = MoveJournal.PhasePlanned,
            OldRoot = "",
            NewRoot = newRoot,
            BatchId = Guid.NewGuid().ToString("N"),
            Items = new List<MoveEntry>
            {
                new MoveEntry
                {
                    Id = item.Id, OriginalPath = item.OriginalPath, From = item.ContainerPath, To = dest,
                    Size = new FileInfo(item.ContainerPath).Length, Operation = "copy", State = "pending"
                }
            }
        };
        MoveJournal.Save(plan, svc.EncKey, svc.MacKey);
        var valid = MoveJournal.Inspect(svc.EncKey, svc.MacKey);
        var opsValid = svc.InspectPendingOperations();
        check("T3 正常待办：Inspected=Valid，待办检查报告未完成搬迁且不算检查失败",
            valid.State == MoveJournalState.Valid && valid.Plan != null &&
            opsValid.MovePending && !opsValid.CheckFailed && opsValid.MovePhase == MoveJournal.PhasePlanned &&
            opsValid.MoveItems == 1);

        // 内容不完整：损坏态，不得当成无计划，文件原样保留
        byte[] corruptBytes = { 1, 2, 3, 4, 5 };
        File.WriteAllBytes(planFile, corruptBytes);
        var corrupt = MoveJournal.Inspect(svc.EncKey, svc.MacKey);
        var opsCorrupt = svc.InspectPendingOperations();
        var uCorrupt = Uninstall.Inspect(svc);
        check("T3 内容不完整：Inspected=Corrupt，待办检查 CheckFailed 且禁止清理条件，文件不被移动/删除 [diag state=" +
                corrupt.State + " pending=" + opsCorrupt.MovePending + " failed=" + opsCorrupt.CheckFailed +
                " issues=" + opsCorrupt.Issues.Count + " blocking=" + uCorrupt.HasBlockingIssues +
                " exists=" + File.Exists(planFile) + " same=" + File.ReadAllBytes(planFile).AsSpan().SequenceEqual(corruptBytes) +
                " stray=" + string.Join(",", Directory.EnumerateFiles(Path.GetDirectoryName(planFile)!, "move.plan.*")
                    .Select(Path.GetFileName).Where(n => !string.Equals(n, "move.plan", StringComparison.OrdinalIgnoreCase))) + "]",
            corrupt.State == MoveJournalState.Corrupt && opsCorrupt.MovePending && opsCorrupt.CheckFailed &&
            opsCorrupt.Issues.Count > 0 && uCorrupt.HasBlockingIssues &&
            File.Exists(planFile) && File.ReadAllBytes(planFile).AsSpan().SequenceEqual(corruptBytes) &&
            !Directory.EnumerateFiles(Path.GetDirectoryName(planFile)!, "move.plan.*")
                .Any(f => !string.Equals(Path.GetFileName(f), "move.plan", StringComparison.OrdinalIgnoreCase)));

        // 存在但被独占：不可读取态，同样不能被当作无计划
        using (var hold = new FileStream(planFile, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = MoveJournal.Inspect(svc.EncKey, svc.MacKey);
            var opsLocked = svc.InspectPendingOperations();
            var uLocked = Uninstall.Inspect(svc);
            check("T3 存在但独占：Inspected=Unreadable，待办检查 CheckFailed，禁止清理且不改动文件",
                locked.State == MoveJournalState.Unreadable && opsLocked.MovePending && opsLocked.CheckFailed &&
                uLocked.HasBlockingIssues && File.Exists(planFile));
        }
        check("T3 独占解除后文件内容仍原样保留", File.Exists(planFile) &&
            File.ReadAllBytes(planFile).AsSpan().SequenceEqual(corruptBytes));
        try { File.Delete(planFile); } catch { }
    }

    // ---------- U1：重建结果状态与统一格式化 ----------

    private static void TestU1RebuildOutcomeStates(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- U1 重建结果状态 --");
        using (var s = new IsolatedScope(work, "u1-preview"))
        {
            var svc = VaultService.Create("U1-Pass-1");
            check("U1 前置：合成样本隐藏成功", svc.Hide(s.NewSource("u1.txt", "u1-body")).Ok);
            var item = svc.Items.Single();
            string container = item.ContainerPath;
            string away = Path.Combine(s.Base, "u1-away.fv");
            Directory.CreateDirectory(Path.GetDirectoryName(away)!);
            File.Move(container, away);

            var r = svc.RebuildFromContainers();
            string text = VaultService.FormatRebuildResult(r);
            check("U1 已登记容器暂时缺失：重建结果为 仅预览(Incomplete, Persisted=false, Preview)，不称重建完成",
                r.Incomplete && !r.Persisted && r.Outcome == RebuildOutcome.Preview &&
                text.Contains("仅预览", StringComparison.Ordinal) &&
                !text.Contains("重建完成", StringComparison.Ordinal));

            var health = svc.RunHealthCheck(false);
            var containerItem = health.Items.First(i => i.Key == "container");
            bool threw = false; string err = "";
            try { containerItem.Fix!(); } catch (Exception ex) { threw = true; err = ex.Message; }
            check("U1 健康页容器项修复委托：缺失目标时不能称已修复，异常文案为统一预览说明",
                threw && err.Contains("仅预览", StringComparison.Ordinal) &&
                !err.Contains("重建完成", StringComparison.Ordinal));

            int idxItem = 0;
            var healthIdx = svc.RunHealthCheck(false);
            var indexItem = healthIdx.Items.First(i => i.Key == "index");
            bool idxThrew = false; string idxErr = "";
            try { if (indexItem.Fix != null) indexItem.Fix(); } catch (Exception ex) { idxThrew = true; idxErr = ex.Message; }
            _ = idxItem; _ = idxThrew; _ = idxErr; // 索引项可能无需修复；容器项与主界面共用同一格式化函数

            File.Move(away, container);
            var r2 = svc.RebuildFromContainers();
            string text2 = VaultService.FormatRebuildResult(r2);
            check("U1 放回容器后重建：确已提交（Committed, Persisted），文案不再出现“持久化失败”误报 [diag " +
                "persisted=" + r2.Persisted + " outcome=" + r2.Outcome + " incomplete=" + r2.Incomplete +
                " added=" + r2.Added + " missing=" + r2.OfflineKnownItems + " temp=" + r2.TemporarilyUnavailable +
                " corrupt=" + r2.Corrupt + " text=" + text2.Replace("\n", " | ") + "]",
                r2.Persisted && r2.Outcome == RebuildOutcome.Committed && !r2.Incomplete &&
                VaultService.IsRebuildFixSucceeded(r2) && text2.Contains("重建结果：", StringComparison.Ordinal) &&
                !text2.Contains("持久化失败", StringComparison.Ordinal) &&
                (text2.Contains("已提交", StringComparison.Ordinal) || text2.Contains("已核对", StringComparison.Ordinal)));
        }

        using (var s = new IsolatedScope(work, "u1-writefail"))
        {
            var svc = VaultService.Create("U1-Pass-2");
            check("U1 写失败前置：合成样本隐藏成功", svc.Hide(s.NewSource("u1w.txt", "u1w-body")).Ok);
            File.Delete(AppPaths.IndexFile);
            File.Delete(AppPaths.IndexBackup);
            var missing = VaultService.TryUnlock("U1-Pass-2")!;
            check("U1 写失败前置：索引缺失状态", missing.IndexMissing && missing.Items.Count == 0);
            Store.IndexSaveFaultHook = () => true;
            RebuildResult? rFail = null;
            try { rFail = missing.RebuildFromContainers(); }
            finally { Store.IndexSaveFaultHook = null; }
            string text = rFail != null ? VaultService.FormatRebuildResult(rFail) : "";
            check("U1 索引写盘失败：返回 WriteFailed(Persisted=false)，文案明确写入失败且不称已提交 [diag " +
                (rFail == null ? "null" : "outcome=" + rFail.Outcome + " persisted=" + rFail.Persisted + " text=" + text.Replace("\n", " | ")) + "]",
                rFail != null && !rFail.Persisted && rFail.Outcome == RebuildOutcome.WriteFailed &&
                text.Contains("写入失败", StringComparison.Ordinal) &&
                !text.Contains("重建结果：已提交", StringComparison.Ordinal));
            var rOk = missing.RebuildFromContainers();
            check("U1 解除写失败后重试：成功提交并补回记录 [diag persisted=" + rOk.Persisted + " outcome=" + rOk.Outcome +
                " added=" + rOk.Added + " missing=" + missing.IndexMissing + " items=" + missing.Items.Count + "]",
                rOk.Persisted && rOk.Outcome == RebuildOutcome.Committed && rOk.Added == 1 && !missing.IndexMissing);
        }
    }

    // ---------- M2：搬迁预览计数与文案；U3：结果状态标记 ----------

    private static void TestM2PreviewAndU3ResultFlags(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- M2 搬迁预览口径 / U3 结果状态 --");
        using (var s = new IsolatedScope(work, "m2"))
        {
            var svc = VaultService.Create("M2-Pass-1");
            string src = s.NewSource("m2-data.txt", new string('M', 120 * 1024));
            check("M2 前置：合成样本隐藏成功", svc.Hide(src).Ok);
            var item = svc.Items.Single();
            long containerBytes = new FileInfo(item.ContainerPath).Length;

            var same = svc.PreviewMove(s.NewCustomDir("m2-same"));
            string sameText = same.Describe();
            check("M2 同卷预览：总量=容器总字节、复制量=0，文案说明同盘改名不复制内容",
                same.CanProceed && same.SameVolume && same.TotalBytes == containerBytes && same.CopyBytes == 0 &&
                same.Bytes == 0 && sameText.Contains("总数据约", StringComparison.Ordinal) &&
                sameText.Contains("不复制文件内容", StringComparison.Ordinal) &&
                !sameText.Contains("完整读取并复制一遍", StringComparison.Ordinal));

            VaultService.MoveForceCrossVolume = true;
            var cross = svc.PreviewMove(s.NewCustomDir("m2-cross"));
            VaultService.MoveForceCrossVolume = false;
            string crossText = cross.Describe();
            check("M2 跨卷预览：总量与复制量分开，复制量=总量，文案给出复制耗时口径与分卷余量",
                cross.CanProceed && !cross.SameVolume && cross.TotalBytes == containerBytes &&
                cross.CopyBytes == containerBytes && crossText.Contains("完整读取并复制一遍", StringComparison.Ordinal) &&
                crossText.Contains("卷 ", StringComparison.Ordinal));

            // 孤儿容器也计入总量与数量；不丢失
            string orphanDir = Path.GetDirectoryName(item.ContainerPath)!;
            string orphan = Path.Combine(orphanDir, Guid.NewGuid().ToString("N") + ".fv");
            File.WriteAllBytes(orphan, new byte[500]);
            var withOrphan = svc.PreviewMove(s.NewCustomDir("m2-orphan"));
            check("M2 含未入索引容器：Orphans 计入、TotalBytes 包含其大小",
                withOrphan.Orphans == 1 && withOrphan.TotalBytes == containerBytes + 500 &&
                withOrphan.Describe().Contains("未入索引的容器", StringComparison.Ordinal));
            File.Delete(orphan);

            // U3：未提交且回退完成的取消结果带 SafeToRetry 标记、不标记 Conflict
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var canceled = svc.MoveVaultRoot(s.NewCustomDir("m2-cancel"), null, cts.Token);
            check("U3 提交前取消：结果标记回退完成可安全重试（SafeToRetry、非 Conflict、未提交）",
                !canceled.Ok && !canceled.Committed && canceled.Conflict == false && canceled.SafeToRetry &&
                File.Exists(item.ContainerPath));
        }

        using (var s = new IsolatedScope(work, "m2-empty"))
        {
            var svc = VaultService.Create("M2-Pass-2");
            string target = s.NewCustomDir("m2-empty-target");
            var empty = svc.PreviewMove(target);
            check("M2 空箱预览：EmptyVault、总量/复制量均为 0，文案说明只更新位置设置",
                empty.CanProceed && empty.EmptyVault && empty.TotalBytes == 0 && empty.CopyBytes == 0 &&
                empty.Describe().Contains("只更新位置设置", StringComparison.Ordinal));
            var mv = svc.MoveVaultRoot(target);
            check("M2 空箱执行：仅更新位置设置并提交成功",
                mv.Ok && mv.Committed && string.Equals(Store.LoadConfig(out _)!.VaultRoot, target, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---------- C3：改密中断后的空集合续做 ----------

    private static void TestC3RotationResume(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- C3 改密中断后的空集合续做 --");
        const string oldPw = "C3-Old-Pass-1";
        const string newPw = "C3-New-Pass-2";

        // 1) 正常空箱改密
        using (var s = new IsolatedScope(work, "c3-empty-ok"))
        {
            var svc = VaultService.Create(oldPw);
            var before = Store.LoadConfig(out _)!;
            svc.ChangePassword(newPw);
            VaultService? unlockedNew = null;
            try { unlockedNew = VaultService.TryUnlock(newPw); } catch { }
            check("C3 正常空箱改密：配置换代、清单清除、新密码解锁为空箱、旧密码失效",
                !File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.ConfigId != before.ConfigId &&
                unlockedNew != null && unlockedNew.Items.Count == 0 &&
                VaultService.TryUnlock(oldPw) == null);
        }

        // 2) 空箱改密中断（清单落盘后、轮换前取消）：清单保留为明确空集合，配置未切换
        string backupContainer = "";
        string originalContainerPath = "";
        using (var s = new IsolatedScope(work, "c3-empty-interrupt"))
        {
            var svc = VaultService.Create(oldPw);
            // 先放入一份合成样本以取得“已有容器副本”，再取回并删除，让保险箱回到空箱状态
            string src = s.NewSource("c3-existing.txt", "c3 existing container body");
            var h = svc.Hide(src);
            check("C3 前置：合成样本隐藏成功", h.Ok);
            var item = svc.Items.Single();
            originalContainerPath = item.ContainerPath;
            backupContainer = Path.Combine(s.Base, "kept-backup.fv");
            File.Copy(item.ContainerPath, backupContainer, true);
            svc.DeleteForever(item);
            check("C3 前置：保险箱回到空箱", svc.Items.Count == 0);

            string oldWrapped = Store.LoadConfig(out _)!.WrappedKey;
            string oldConfigId = Store.LoadConfig(out _)!.ConfigId;
            var cts = new CancellationTokenSource();
            VaultService.RotationManifestSaved = _ => cts.Cancel();
            bool interrupted = false;
            try { svc.ChangePassword(newPw, null, null, cts.Token); }
            catch (Exception) { interrupted = true; }
            finally { VaultService.RotationManifestSaved = null; }

            var manifest = RotationManifest.Load();
            check("C3 空箱改密中断：未完成计划保留且为带固定空集合的新格式，配置未切换",
                interrupted && manifest != null && !manifest.Completed &&
                RotationManifest.HasFixedContainerSet(manifest!) &&
                Store.LoadConfig(out _)!.WrappedKey == oldWrapped &&
                Store.LoadConfig(out _)!.ConfigId == oldConfigId &&
                File.Exists(RotationManifest.FilePath));
            check("C3 空箱改密中断：旧会话（旧密钥）仍可读取原索引且无残留副本",
                svc.Items.Count == 0 && !File.Exists(originalContainerPath));

            // 3) 中断期间把已有容器副本放回原容器位置：启动续做不得宣布完成/切换配置
            Directory.CreateDirectory(Path.GetDirectoryName(originalContainerPath)!);
            File.Copy(backupContainer, originalContainerPath, true);
            string extraName = Path.GetFileName(originalContainerPath);

            bool blocked1 = false; string msg1 = "";
            try { var r = VaultService.TryUnlock(oldPw); if (r == null) blocked1 = true; }
            catch (InvalidDataException ex) { blocked1 = true; msg1 = ex.Message; }
            catch (Exception ex) { blocked1 = true; msg1 = ex.Message; }
            check("C3 空箱中断期间恢复出旧容器副本：续做被阻止且指明未纳入清单的数据",
                blocked1 && msg1.Contains(extraName, StringComparison.OrdinalIgnoreCase) &&
                msg1.Contains("清单", StringComparison.Ordinal) &&
                File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey == oldWrapped &&
                File.Exists(originalContainerPath));

            // 重复执行恢复：结果一致（幂等，不误删、不切配置）
            bool blocked2 = false; string msg2 = "";
            try { var r = VaultService.TryUnlock(oldPw); if (r == null) blocked2 = true; }
            catch (Exception ex) { blocked2 = true; msg2 = ex.Message; }
            check("C3 重复执行恢复（现场未变）：依旧阻止提交，计划/配置/容器原样保留",
                blocked2 && msg2.Contains(extraName, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey == oldWrapped &&
                File.Exists(originalContainerPath));

            // 把未纳入清单的容器移走后，用原主密码续做：明确空集合也要完整核对当前状态后完成
            File.Delete(originalContainerPath);
            VaultService? resumed = null; string resumeErr = "";
            try { resumed = VaultService.TryUnlock(oldPw); } catch (Exception ex) { resumeErr = ex.Message; }
            check("C3 移除额外容器后旧密码续做空箱改密成功（清单清除、配置切换）",
                resumed != null && !File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey != oldWrapped);
            VaultService? withNew = null;
            try { withNew = VaultService.TryUnlock(newPw); } catch { }
            check("C3 空箱续做完成后新密码可解锁、旧密码失效",
                withNew != null && withNew.Items.Count == 0 && VaultService.TryUnlock(oldPw) == null);
            if (!string.IsNullOrEmpty(resumeErr)) Console.WriteLine("  [C3 diag] resumeErr=" + resumeErr);
        }

        // 4) 非空保险箱改密中断（含 6 已登记 + 5 未登记容器同时存在；7 并发恢复；9 完成后全部可取回）
        using (var s = new IsolatedScope(work, "c3-nonempty-interrupt"))
        {
            var svc = VaultService.Create(oldPw);
            var sources = new List<(string Path, string Body)>();
            for (int i = 0; i < 3; i++)
            {
                string body = "c3-nonempty-body-" + i;
                string p = s.NewSource("c3-nonempty-" + i + ".txt", body);
                var r = svc.Hide(p);
                check("C3 前置：非空箱样本 " + i + " 隐藏成功", r.Ok);
                sources.Add((p, body));
            }
            string oldWrapped = Store.LoadConfig(out _)!.WrappedKey;
            int done = 0;
            var cts = new CancellationTokenSource();
            VaultService.RotationContainerDone = _ =>
            {
                done++;
                if (done == 1) cts.Cancel(); // 第一份容器已用新密钥轮换后取消
            };
            bool failed = false;
            try { svc.ChangePassword(newPw, null, null, cts.Token); }
            catch (Exception) { failed = true; }
            finally { VaultService.RotationContainerDone = null; }
            check("C3 非空改密中断：配置未切换、清单保留",
                failed && done == 1 && File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey == oldWrapped);

            // 6) 未登记的容器（复制现有容器到同目录的新 ID 文件名）同时存在 → 必须阻止
            string vaultDir = Path.GetDirectoryName(svc.Items[0].ContainerPath)!;
            string orphanPath = Path.Combine(vaultDir, Guid.NewGuid().ToString("N") + ".fv");
            File.Copy(svc.Items[0].ContainerPath, orphanPath, true);
            bool blocked = false; string blockMsg = "";
            try { var r = VaultService.TryUnlock(oldPw); if (r == null) blocked = true; }
            catch (Exception ex) { blocked = true; blockMsg = ex.Message; }
            check("C3 已登记与未登记容器同时存在：续做被阻止并保留计划/配置/容器",
                blocked && blockMsg.Contains("未纳入轮换清单", StringComparison.Ordinal) &&
                File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey == oldWrapped && File.Exists(orphanPath));
            File.Delete(orphanPath);

            // 7) 多实例并发请求恢复：全局锁串行化，只有一个请求完成续做，另一个不会破坏状态
            VaultService? r1 = null, r2 = null;
            Exception? e1 = null, e2 = null;
            var t1 = Task.Run(() => { try { r1 = VaultService.TryUnlock(oldPw); } catch (Exception ex) { e1 = ex; } });
            var t2 = Task.Run(() => { try { r2 = VaultService.TryUnlock(oldPw); } catch (Exception ex) { e2 = ex; } });
            Task.WaitAll(t1, t2);
            var winner = r1 ?? r2;
            check("C3 多实例并发恢复：一方完成续做，另一方无异常且不破坏结果",
                e1 == null && e2 == null && winner != null && (r1 == null) != (r2 == null) &&
                !File.Exists(RotationManifest.FilePath) &&
                Store.LoadConfig(out _)!.WrappedKey != oldWrapped);

            // 8) 重复执行恢复：计划已清除后再次启动不会重复处理或报错
            VaultService? again = null; Exception? againErr = null;
            try { again = VaultService.TryUnlock(newPw); } catch (Exception ex) { againErr = ex; }
            var rep = again?.RecoverAll();
            check("C3 完成后重复恢复：无冲突、无未清理日志，清单保持清除",
                again != null && againErr == null && rep != null && rep.Conflicts == 0 &&
                !File.Exists(RotationManifest.FilePath));

            // 9) 完成后所有应处理样本可正常打开并完整取回
            var finalSvc = again!;
            bool allOk = finalSvc.Items.Count == 3;
            foreach (var it in finalSvc.Items.ToList())
            {
                var v = finalSvc.VerifyItemIntegrity(it);
                if (!v.Ok) { allOk = false; continue; }
                var expected = sources.Single(x => string.Equals(x.Path, it.OriginalPath, StringComparison.OrdinalIgnoreCase));
                try
                {
                    var res = finalSvc.Restore(it);
                    if (string.IsNullOrEmpty(res.Path) || !File.Exists(it.OriginalPath) ||
                        File.ReadAllText(it.OriginalPath) != expected.Body) allOk = false;
                }
                catch (Exception) { allOk = false; }
            }
            check("C3 完成后全部样本通过完整性校验并完整取回原文", allOk);
            check("C3 完成后旧密码失效、新密码可解锁", VaultService.TryUnlock(newPw) != null && VaultService.TryUnlock(oldPw) == null);
        }

        // 5) 历史版本无集合清单兼容：旧格式（无 ProgressEncrypted 字段）仍按重新清点逻辑续做
        using (var s = new IsolatedScope(work, "c3-legacy-manifest"))
        {
            var svc = VaultService.Create(oldPw);
            for (int i = 0; i < 2; i++)
            {
                string p = s.NewSource("c3-legacy-" + i + ".txt", "legacy-body-" + i);
                svc.Hide(p);
            }
            int done = 0;
            var cts = new CancellationTokenSource();
            VaultService.RotationContainerDone = _ => { done++; if (done == 1) cts.Cancel(); };
            bool failed = false;
            try { svc.ChangePassword(newPw, null, null, cts.Token); }
            catch (Exception) { failed = true; }
            finally { VaultService.RotationContainerDone = null; }
            var manifest = RotationManifest.Load();
            if (manifest == null) { check("C3 历史格式兼容：前置中断失败", false); return; }
            manifest.ProgressEncrypted = ""; // 还原成极早期没有固定集合的清单格式
            manifest.AbandonedCount = 0;
            RotationManifest.Save(manifest);
            check("C3 历史格式兼容：前置中断成功且清单为缺省格式",
                failed && !RotationManifest.HasFixedContainerSet(RotationManifest.Load()!));
            VaultService? resumed = null; string err = "";
            try { resumed = VaultService.TryUnlock(oldPw); } catch (Exception ex) { err = ex.Message; }
            var withNew = resumed != null ? VaultService.TryUnlock(newPw) : null;
            check("C3 历史格式兼容：旧版缺省清单仍可续做完成，新密码解锁且全部样本完整",
                resumed != null && err.Length == 0 && withNew != null && withNew.Items.Count == 2 &&
                withNew.Items.All(it => withNew.VerifyItemIntegrity(it).Ok) &&
                !File.Exists(RotationManifest.FilePath));
            if (err.Length > 0) Console.WriteLine("  [C3 legacy diag] " + err);
        }
    }

    // ---------- S2：索引恢复后的状态标志一致性 ----------

    private static void TestS2IndexRecoveryFlags(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- S2 索引恢复后的状态标志一致性 --");
        const string pw = "S2-Pass-1";

        // 1) 原索引两条 → 损坏 → 还原有效主备并走刷新 → 新增第三条 → 重启冷读
        using (var s = new IsolatedScope(work, "s2-repair"))
        {
            var svc = VaultService.Create(pw);
            string p1 = s.NewSource("s2-one.txt", "s2-body-one");
            string p2 = s.NewSource("s2-two.txt", "s2-body-two");
            bool h1 = svc.Hide(p1).Ok, h2 = svc.Hide(p2).Ok;
            var first = svc.Items.Single(x => x.Name == "s2-one.txt");
            svc.SetNote(first, "保留的备注-一");
            ForceIndexSnapshot(svc);
            var before = Store.LoadIndex(svc.EncKey, svc.MacKey);
            var b1 = before.Single(x => x.Name == "s2-one.txt");
            var b2 = before.Single(x => x.Name == "s2-two.txt");
            check("S2 前置：两条样本隐藏并保存备注成功", h1 && h2 && before.Count == 2 && b1.Note == "保留的备注-一");

            string keepMain = Path.Combine(s.Base, "keep-index.bin");
            string keepBackup = Path.Combine(s.Base, "keep-index.bak");
            File.Copy(AppPaths.IndexFile, keepMain, true);
            File.Copy(AppPaths.IndexBackup, keepBackup, true);

            // 模拟索引损坏：主备都写成不可解析内容，清掉 WAL
            if (File.Exists(AppPaths.IndexWal)) File.Delete(AppPaths.IndexWal);
            File.WriteAllBytes(AppPaths.IndexFile, new byte[] { 1, 2, 3, 4, 5 });
            File.WriteAllBytes(AppPaths.IndexBackup, new byte[] { 6, 7, 8, 9 });

            VaultService? broken = null;
            try { broken = VaultService.TryUnlock(pw); } catch (Exception) { broken = null; }
            check("S2 前置：新会话观察到索引损坏（空列表、损坏标记、配置仍可解锁）",
                broken != null && broken.IndexDamaged && broken.Items.Count == 0);
            if (broken == null) return;

            // 另一实例/备份恢复了有效主备后：主界面刷新所走的快照接口
            File.Copy(keepMain, AppPaths.IndexFile, true);
            File.Copy(keepBackup, AppPaths.IndexBackup, true);
            var snap = broken.CaptureRefreshSnapshot();
            bool applied = snap.Ok && broken.ApplyRefreshSnapshot(snap);
            check("S2 刷新恢复有效索引：快照应用成功、列表恢复 2 条、损坏/缺失/不可读标志统一复位",
                applied && broken.Items.Count == 2 &&
                !broken.IndexDamaged && !broken.IndexMissing && !broken.IndexUnreadable);

            // 刷新后新增第三条记录
            string p3 = s.NewSource("s2-three.txt", "s2-body-three");
            var h3 = broken.Hide(p3);
            check("S2 刷新恢复后新增第三条成功", h3.Ok && broken.Items.Count == 3);

            // 重新启动并冷读磁盘索引（不依赖内存状态）
            var cold = Store.LoadIndex(broken.EncKey, broken.MacKey);
            var c1 = cold.FirstOrDefault(x => x.Name == "s2-one.txt");
            var c2 = cold.FirstOrDefault(x => x.Name == "s2-two.txt");
            var c3 = cold.FirstOrDefault(x => x.Name == "s2-three.txt");
            check("S2 冷读磁盘索引：三条记录全部存在（既有两条未被空基线覆盖）",
                cold.Count == 3 && c1 != null && c2 != null && c3 != null);
            check("S2 原有备注、隐藏时间、原路径、容器路径、哈希与状态保持不变",
                c1 != null && c2 != null &&
                c1.Note == b1.Note && c1.HiddenAt == b1.HiddenAt && c1.OriginalPath == b1.OriginalPath &&
                c1.ContainerPath == b1.ContainerPath && c1.Sha256 == b1.Sha256 && c1.PayloadSha256 == b1.PayloadSha256 &&
                c1.IsDirectory == b1.IsDirectory && c1.Protected == b1.Protected &&
                c2!.Note == b2.Note && c2.HiddenAt == b2.HiddenAt && c2.OriginalPath == b2.OriginalPath &&
                c2.ContainerPath == b2.ContainerPath && c2.Sha256 == b2.Sha256 && c2.Protected == b2.Protected);

            var reopened = VaultService.TryUnlock(pw);
            int reopenedCount = reopened?.Items.Count ?? -1;
            bool reopenedDamaged = reopened?.IndexDamaged ?? true;
            bool allVerified = reopened != null && reopenedCount == 3 &&
                               reopened.Items.All(it => reopened.VerifyItemIntegrity(it).Ok);
            bool allRestored = allVerified;
            if (allRestored)
            {
                foreach (var it in reopened!.Items.ToList())
                {
                    string body = it.Name switch
                    {
                        "s2-one.txt" => "s2-body-one",
                        "s2-two.txt" => "s2-body-two",
                        _ => "s2-body-three"
                    };
                    var r = reopened.Restore(it);
                    if (string.IsNullOrEmpty(r.Path) || !File.Exists(it.OriginalPath) || File.ReadAllText(it.OriginalPath) != body)
                        allRestored = false;
                }
            }
            check("S2 重启后解锁：三条记录均在、全部容器验证通过并完整取回原文",
                reopened != null && reopenedCount == 3 && !reopenedDamaged && allRestored &&
                File.ReadAllText(p1) == "s2-body-one" && File.ReadAllText(p2) == "s2-body-two" && File.ReadAllText(p3) == "s2-body-three");
        }

        // 2) 另一实例在旧会话损坏期间完成修复并新增备注 → 旧会话刷新 → 再新增，不覆盖对方更新
        using (var s = new IsolatedScope(work, "s2-other-instance"))
        {
            var svc1 = VaultService.Create(pw);
            s.NewSource("s2o-a.txt", "other-a");
            s.NewSource("s2o-b.txt", "other-b");
            svc1.Hide(Path.Combine(s.Base, "sources", "s2o-a.txt"));
            svc1.Hide(Path.Combine(s.Base, "sources", "s2o-b.txt"));
            var itA = svc1.Items.Single(x => x.Name == "s2o-a.txt");
            ForceIndexSnapshot(svc1);
            string keepMain = Path.Combine(s.Base, "keep-index.bin");
            string keepBackup = Path.Combine(s.Base, "keep-index.bak");
            File.Copy(AppPaths.IndexFile, keepMain, true);
            File.Copy(AppPaths.IndexBackup, keepBackup, true);
            if (File.Exists(AppPaths.IndexWal)) File.Delete(AppPaths.IndexWal);
            File.WriteAllBytes(AppPaths.IndexFile, new byte[] { 9, 9, 9 });
            File.WriteAllBytes(AppPaths.IndexBackup, new byte[] { 8, 8, 8 });
            var oldSession = VaultService.TryUnlock(pw);
            check("S2 另一实例场景前置：旧会话处于索引损坏状态", oldSession != null && oldSession.IndexDamaged);

            File.Copy(keepMain, AppPaths.IndexFile, true);
            File.Copy(keepBackup, AppPaths.IndexBackup, true);
            var repairedByOther = VaultService.TryUnlock(pw);
            repairedByOther?.SetNote(itA, "另一实例修复后写的备注");
            check("S2 另一实例修复索引并写入新备注", repairedByOther != null && !repairedByOther.IndexDamaged);

            var snap = oldSession!.CaptureRefreshSnapshot();
            bool applied = snap.Ok && oldSession.ApplyRefreshSnapshot(snap);
            check("S2 旧会话刷新成功：看到另一实例写入的新备注且损坏标记清除",
                applied && oldSession.Items.Count == 2 && !oldSession.IndexDamaged &&
                oldSession.Items.Any(x => x.Name == "s2o-a.txt" && x.Note == "另一实例修复后写的备注"));

            string pC = s.NewSource("s2o-c.txt", "other-c");
            var hc = oldSession.Hide(pC);
            var cold = Store.LoadIndex(oldSession.EncKey, oldSession.MacKey);
            check("S2 旧会话刷新后新增第三条：冷读三条齐全且另一实例的备注仍在",
                hc.Ok && cold.Count == 3 &&
                cold.Any(x => x.Name == "s2o-a.txt" && x.Note == "另一实例修复后写的备注") &&
                cold.Any(x => x.Name == "s2o-b.txt") && cold.Any(x => x.Name == "s2o-c.txt"));
        }

        // 3) 索引暂时被占用 → 解除占用 → 刷新恢复 → 编辑
        using (var s = new IsolatedScope(work, "s2-busy"))
        {
            var svc = VaultService.Create(pw);
            string p = s.NewSource("s2busy.txt", "busy-body");
            svc.Hide(p);
            FileStream? holdMain = null, holdBak = null;
            VaultService? busy = null;
            try
            {
                holdMain = new FileStream(AppPaths.IndexFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                holdBak = new FileStream(AppPaths.IndexBackup, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                try { busy = VaultService.TryUnlock(pw); } catch { busy = null; }
            }
            finally
            {
                holdMain?.Dispose(); holdBak?.Dispose();
            }
            check("S2 索引被占用场景：新会话判定为暂时不可读（不是损坏、不丢记录）",
                busy != null && busy.IndexUnreadable && !busy.IndexDamaged);
            if (busy != null)
            {
                var snap = busy.CaptureRefreshSnapshot();
                bool applied = snap.Ok && busy.ApplyRefreshSnapshot(snap);
                var item = busy.Items.SingleOrDefault();
                bool edited = false;
                try { busy.SetNote(item!, "占用解除后编辑的备注"); edited = true; } catch (Exception) { }
                var cold = Store.LoadIndex(busy.EncKey, busy.MacKey);
                check("S2 占用解除后刷新：不可读标志复位，列表恢复且编辑写入成功、冷读备注正确",
                    applied && !busy.IndexUnreadable && item != null && edited &&
                    cold.Count == 1 && cold[0].Note == "占用解除后编辑的备注");
            }
        }

        // 4) WAL 增量保存 + 再次写入失败（失败不污染磁盘，旧快照同时失效）
        using (var s = new IsolatedScope(work, "s2-wal-fault"))
        {
            var svc = VaultService.Create(pw);
            string p = s.NewSource("s2wal.txt", "wal-body");
            svc.Hide(p);
            var item = svc.Items.Single();
            svc.SetNote(item, "增量备注-1");
            var snapBefore = svc.CaptureRefreshSnapshot();
            bool threw = false;
            Store.IndexSaveFaultHook = () => true;
            try { svc.SetNote(item, "不应该写入的备注"); }
            catch (Exception) { threw = true; }
            finally { Store.IndexSaveFaultHook = null; }
            var coldAfterFail = Store.LoadIndex(svc.EncKey, svc.MacKey);
            check("S2 再次写入失败：异常如实抛出，磁盘与内存都保持上一次成功备注",
                threw && coldAfterFail.Single().Note == "增量备注-1" && svc.Items.Single().Note == "增量备注-1");
            check("S2 写入失败后此前捕获的旧快照不再被应用（写入方状态不被刷新清除）",
                !svc.ApplyRefreshSnapshot(snapBefore));
            bool saved = true;
            try { svc.SetNote(item, "增量备注-2"); } catch (Exception) { saved = false; }
            var coldAfterSave = Store.LoadIndex(svc.EncKey, svc.MacKey);
            check("S2 失败后再次保存成功（WAL 增量或自动落快照），冷读为最新备注",
                saved && coldAfterSave.Single().Note == "增量备注-2" && coldAfterSave.Count == 1);
        }
    }

    // ---------- M1：搬迁完成后的目标状态核实 ----------

    private static void TestM1MoveTargetVerification(string work, Action<string, bool> check)
    {
        Console.WriteLine("-- M1 搬迁完成后的目标状态核实 --");
        const string pw = "M1-Move-Pass-1";

        // 1) 同卷正常迁移
        using (var s = new IsolatedScope(work, "m1-same-volume"))
        {
            var svc = VaultService.Create(pw);
            s.NewSource("m1sv1.txt", "m1-same-body-1");
            s.NewSource("m1sv2.txt", "m1-same-body-2");
            svc.Hide(Path.Combine(s.Base, "sources", "m1sv1.txt"));
            svc.Hide(Path.Combine(s.Base, "sources", "m1sv2.txt"));
            string target = s.NewCustomDir("newroot-sv");
            var res = svc.MoveVaultRoot(target);
            bool restored = res.Ok && res.Committed && !MoveJournal.Exists;
            if (restored)
            {
                foreach (var it in svc.Items.ToList())
                {
                    string body = it.Name == "m1sv1.txt" ? "m1-same-body-1" : "m1-same-body-2";
                    var r = svc.Restore(it);
                    if (string.IsNullOrEmpty(r.Path) || File.ReadAllText(it.OriginalPath) != body) restored = false;
                }
            }
            check("M1 同卷正常迁移：目标核实通过、计划清除、全部样本完整取回", restored);
        }

        // 2) 跨卷正常迁移（模拟跨卷复制）+ 保留旧目录中的无关文件
        using (var s = new IsolatedScope(work, "m1-cross-volume"))
        {
            var svc = VaultService.Create(pw);
            string p1 = s.NewSource("m1cv1.txt", "m1-cross-body-1");
            var item = svc.Hide(p1).Ok ? svc.Items.Single() : null;
            string oldDir = Path.GetDirectoryName(item!.ContainerPath)!;
            string unrelated = Path.Combine(oldDir, "用户放在这里的无关文件.txt");
            File.WriteAllText(unrelated, "keep me");
            string target = s.NewCustomDir("newroot-cv");
            VaultService.MoveForceCrossVolume = true;
            MoveResult res;
            try { res = svc.MoveVaultRoot(target, new SyncProgress()); }
            finally { VaultService.MoveForceCrossVolume = false; }
            check("M1 跨卷正常迁移：成功且计划清除、目标容器验证通过、旧目录无关文件保留",
                res.Ok && res.Committed && !MoveJournal.Exists &&
                item!.ContainerPath.StartsWith(target, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(item.ContainerPath) && svc.VerifyItemIntegrity(item).Ok &&
                File.Exists(unrelated) && File.ReadAllText(unrelated) == "keep me");
            var r = svc.Restore(item);
            check("M1 跨卷迁移后样本可完整取回原文", !string.IsNullOrEmpty(r.Path) && File.ReadAllText(p1) == "m1-cross-body-1");
        }

        // 3) 提交前取消：留在原地、计划清除、内容完整
        using (var s = new IsolatedScope(work, "m1-precancel"))
        {
            var svc = VaultService.Create(pw);
            string p1 = s.NewSource("m1cancel.txt", "m1-cancel-body");
            svc.Hide(p1);
            var item = svc.Items.Single();
            string from = item.ContainerPath;
            string target = s.NewCustomDir("newroot-cancel");
            var res = svc.MoveVaultRoot(target, null, new CancellationToken(true));
            check("M1 提交前取消：报告已取消且不成功、容器原地完好、无计划残留",
                !res.Ok && res.Cancelled && !res.Committed && !MoveJournal.Exists &&
                File.Exists(from) && item.ContainerPath == from && svc.VerifyItemIntegrity(item).Ok);
        }

        // 4) 提交后目标暂时不可见（缺失 / 离线）/ 新旧位置同时不可见 / 恢复后自动收尾 / 重复恢复幂等
        using (var s = new IsolatedScope(work, "m1-target-invisible"))
        {
            var svc = VaultService.Create(pw);
            string p1 = s.NewSource("m1inv1.txt", "m1-inv-body-1");
            string p2 = s.NewSource("m1inv2.txt", "m1-inv-body-2");
            svc.Hide(p1); svc.Hide(p2);
            var originals = svc.Items.ToList();
            string target = s.NewCustomDir("newroot-inv");

            bool crashed = false;
            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "after-config-save") throw new MoveSimulatedCrashException(point);
            };
            try { svc.MoveVaultRoot(target); }
            catch (MoveSimulatedCrashException) { crashed = true; }
            finally { VaultService.MoveFaultHook = null; }
            check("M1 前置：配置落盘后模拟中断，迁移计划保留", crashed && MoveJournal.Exists);

            string vaultDir = Path.Combine(target, AppPaths.UserVaultDirName);
            string holding = Path.Combine(s.Base, "holding");
            Directory.CreateDirectory(holding);
            var held = new List<(string Orig, string Hold)>();
            foreach (var f in Directory.GetFiles(vaultDir, "*.fv"))
            {
                string h = Path.Combine(holding, Path.GetFileName(f));
                File.Move(f, h);
                held.Add((f, h));
            }
            check("M1 前置：目标容器已移入留存位置（新旧位置都看不到容器）",
                held.Count == 2 && held.All(x => !File.Exists(x.Orig) && File.Exists(x.Hold)) &&
                originals.All(o => !File.Exists(o.ContainerPath)));

            // 第一次恢复：目标缺失 → 保留计划，报告待处理（不得报告完成、不得删除留存样本）
            var u1 = VaultService.TryUnlock(pw);
            var rep1 = u1?.RecoverAll();
            check("M1 提交后目标缺失：保留迁移计划与现场，报告待处理而非完成",
                u1 != null && MoveJournal.Exists && rep1 != null && rep1.Recovered == 0 && rep1.Conflicts >= 1 &&
                rep1.Messages.Any(m => m.Contains("目标", StringComparison.Ordinal) && m.Contains("缺失", StringComparison.Ordinal)) &&
                held.All(x => File.Exists(x.Hold)));
            // 重复执行恢复：现场未变时结果一致，不误删、不推进
            var u1b = VaultService.TryUnlock(pw);
            var rep1b = u1b?.RecoverAll();
            check("M1 重复执行恢复（目标仍缺失）：依旧保留计划、不删任何文件、不报告完成",
                u1b != null && MoveJournal.Exists && rep1b != null && rep1b.Recovered == 0 && rep1b.Conflicts >= 1 &&
                held.All(x => File.Exists(x.Hold)));

            // 目标盘暂时离线（模拟卷离线）
            VaultService.MoveVolumeOnlineOverride = path =>
                !path.StartsWith(target, StringComparison.OrdinalIgnoreCase);
            var u1c = VaultService.TryUnlock(pw);
            var rep1c = u1c?.RecoverAll();
            VaultService.MoveVolumeOnlineOverride = null;
            check("M1 目标盘暂时离线：识别为离线并保留计划，不报告完成",
                u1c != null && MoveJournal.Exists && rep1c != null && rep1c.Recovered == 0 && rep1c.Conflicts >= 1 &&
                rep1c.Messages.Any(m => m.Contains("离线", StringComparison.Ordinal)) &&
                held.All(x => File.Exists(x.Hold)));

            // 目标重新恢复访问
            foreach (var (orig, hold) in held) File.Move(hold, orig);
            var u2 = VaultService.TryUnlock(pw);
            var rep2 = u2?.RecoverAll();
            check("M1 目标恢复访问后：自动收尾成功、计划清除、新位置全部容器验证通过",
                u2 != null && rep2 != null && rep2.Recovered >= 1 && rep2.Conflicts == 0 && !MoveJournal.Exists &&
                u2.Items.Count == 2 &&
                u2.Items.All(it => it.ContainerPath.StartsWith(target, StringComparison.OrdinalIgnoreCase) &&
                                   File.Exists(it.ContainerPath) && u2.VerifyItemIntegrity(it).Ok));
            bool restored = u2 != null;
            if (restored)
            {
                foreach (var it in u2!.Items.ToList())
                {
                    string body = it.Name == "m1inv1.txt" ? "m1-inv-body-1" : "m1-inv-body-2";
                    var r = u2.Restore(it);
                    if (string.IsNullOrEmpty(r.Path) || File.ReadAllText(it.OriginalPath) != body) restored = false;
                }
            }
            check("M1 收尾完成后全部样本可完整取回原文", restored);

            // 再次重复执行恢复：幂等（无冲突、无活动、计划保持清除）
            var u3 = VaultService.TryUnlock(pw);
            var rep3 = u3?.RecoverAll();
            check("M1 收尾完成后再次恢复：无冲突、无待处理、计划保持清除",
                u3 != null && rep3 != null && rep3.Conflicts == 0 && !rep3.AnyActivity && !MoveJournal.Exists);
        }

        // 5) 回退过程中文件被占用：保留计划不报成功，解除占用后可完整回退
        using (var s = new IsolatedScope(work, "m1-rollback-busy"))
        {
            var svc = VaultService.Create(pw);
            string p1 = s.NewSource("m1busy1.txt", "m1-busy-body-1");
            string p2 = s.NewSource("m1busy2.txt", "m1-busy-body-2");
            svc.Hide(p1); svc.Hide(p2);
            var before = svc.Items.ToList();
            string target = s.NewCustomDir("newroot-busy");
            FileStream? holder = null;
            VaultService.MoveForceCrossVolume = true;
            VaultService.MoveFaultHook = (point, e) =>
            {
                if (point == "after-item-save" && e != null && holder == null)
                {
                    holder = new FileStream(e.To, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new IOException("模拟回退时目标被占用");
                }
            };
            MoveResult res;
            try { res = svc.MoveVaultRoot(target, new SyncProgress()); }
            finally { VaultService.MoveFaultHook = null; VaultService.MoveForceCrossVolume = false; }
            check("M1 回退时目标被占用：不报告成功，保留迁移计划与全部文件，源容器仍完好",
                !res.Ok && !res.Committed && MoveJournal.Exists && holder != null &&
                before.All(it => File.Exists(it.ContainerPath) && svc.VerifyItemIntegrity(it).Ok));
            holder?.Dispose();
            var u = VaultService.TryUnlock(pw);
            var rep = u?.RecoverAll();
            bool intact = u != null && rep != null && !MoveJournal.Exists && rep.Conflicts == 0 &&
                          u.Items.All(it => before.Any(b => b.Id == it.Id && b.ContainerPath == it.ContainerPath) &&
                                            File.Exists(it.ContainerPath) && u.VerifyItemIntegrity(it).Ok);
            check("M1 占用解除后重启恢复：完整回退到原位置并清除计划，容器验证通过",
                intact && u!.Items.Count == 2 && rep!.Recovered >= 1);
        }
    }

    /// <summary>把当前（含 WAL 的）完整索引落成主备同代际快照，便于后续复制/破坏做备份实验。</summary>
    private static void ForceIndexSnapshot(VaultService svc)
    {
        var st = Store.LoadIndexState(svc.EncKey, svc.MacKey, out _);
        Store.WithIndexLock(() => Store.SaveIndexSnapshot(st.Items, svc.EncKey, svc.MacKey));
        try { if (File.Exists(AppPaths.IndexWal)) File.Delete(AppPaths.IndexWal); } catch { }
    }

    /// <summary>测试用同步进度接收器（不跨线程，仅收集报告次数）。</summary>
    private sealed class SyncProgress : IProgress<ProgressInfo>
    {
        public int Reports;
        public void Report(ProgressInfo value) => Reports++;
    }

    private static bool InsideAnyRoot(string path, IEnumerable<string> roots)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception) { return false; }
        foreach (string r in roots)
        {
            string root = Path.GetFullPath(r).TrimEnd('\\', '/');
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    // ---------- V02：测试环境隔离 ----------

    private static void TestV02Isolation(string tag, string work, Action<string, bool> check)
    {
        Console.WriteLine("-- V02 测试环境隔离 --");
        var roots = TestIsolation.Roots;
        string repoScratch = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..", ".screenshots"));
        check(tag + " 批准集合只来自显式配置的隔离目录（工作区 + 仓库 .screenshots）",
            roots.Count == 2 && InsideAnyRoot(work, roots) && InsideAnyRoot(repoScratch, roots));
        check(tag + " 批准集合不含任何真实磁盘根",
            roots.All(r => !Regex.IsMatch(Path.GetFullPath(r).TrimEnd('\\'), @"^[A-Za-z]:$")));

        string tempRoot = AppPaths.TempRoot;
        check(tag + " 临时明文目录位于隔离根内（TEMP/TMP 已重定向）", InsideAnyRoot(tempRoot, roots));
        check(tag + " 数据目录位于隔离根内", InsideAnyRoot(AppPaths.Root, roots));
        check(tag + " 默认保险箱目录回落到隔离测试根而不是真实卷根",
            InsideAnyRoot(AppPaths.VaultDirFor(Path.Combine(work, "any-source.bin")), roots) &&
            InsideAnyRoot(AppPaths.VaultDirFor(@"Z:\somewhere\file.bin"), roots));

        // 访问记录器：把整轮目录发现/扫描入口都跑一遍，所有候选路径必须落在批准集合内
        var observed = new List<string>();
        var oldObserver = TestIsolation.AccessObserver;
        TestIsolation.AccessObserver = line => { lock (observed) observed.Add(line); };
        try
        {
            TestIsolation.ClearObserved();
            var scope = new IsolatedScope(work, "v02-" + Guid.NewGuid().ToString("N")[..6]);
            try
            {
                var iso = VaultService.Create("V02-Isolation-Pass1");
                string src = Path.Combine(scope.Base, "sources", "a.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(src)!);
                File.WriteAllText(src, "v02 synthetic sample");
                check(tag + " 合成样本隐藏成功", iso.Hide(src).Ok);
                iso.RebuildFromContainers();
                iso.PreflightRotation();
                VaultService.CleanupLeftovers();
            }
            finally { scope.Dispose(); }
            EnvironmentCheck.Scan();
            List<string> snapshot;
            lock (observed) snapshot = observed.ToList();
            check(tag + " 目录发现记录器捕获到候选路径", snapshot.Count > 0);
            var outside = snapshot.Where(line =>
            {
                int bar = line.IndexOf('|');
                string p = bar >= 0 ? line[(bar + 1)..] : line;
                return Regex.IsMatch(p.TrimEnd('\\'), @"^[A-Za-z]:$") || !InsideAnyRoot(p, roots);
            }).ToList();
            check(tag + " 全轮目录发现/扫描没有任何候选路径越出批准集合（越界 " + outside.Count +
                       (outside.Count > 0 ? "：" + outside[0] : "") + "）", outside.Count == 0);
        }
        finally
        {
            TestIsolation.AccessObserver = oldObserver;
        }

        // 未批准的保险箱根：目录发现必须停止，不能回退到真实卷根/真实驱动器
        string outsideRoot = Path.Combine(AppContext.BaseDirectory, "_testtmp-outside", Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(outsideRoot);
        string? oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        try
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", outsideRoot);
            bool stopped = false;
            string msg = "";
            try { _ = AppPaths.VaultDirFor(Path.Combine(work, "x.bin")); }
            catch (InvalidOperationException ex) { stopped = ex.Message.Contains("隔离"); msg = ex.Message; }
            check(tag + " 保险箱根指向未批准目录时立即停止并说明隔离校验失败", stopped && msg.Contains(outsideRoot));

            bool initRefused = false;
            string? oldDataForInit = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA");
            string freshData = Path.Combine(work, "v02-empty-data-" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(freshData);
            try
            {
                Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", freshData);
                // 新建数据目录里没有任何配置，但既有容器检查需要枚举目录 → 必须拒绝而不是扫描真实磁盘
                initRefused = !VaultService.CanInitialize(out _);
            }
            catch (InvalidOperationException) { initRefused = true; }
            finally
            {
                Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", oldDataForInit);
                TryDelete(freshData);
            }
            check(tag + " 保险箱根越界时初始化前检查拒绝继续（不回退真实磁盘）", initRefused);
        }
        finally
        {
            if (oldVault != null) Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", oldVault);
            TryDelete(outsideRoot);
            try { Directory.Delete(Path.GetDirectoryName(outsideRoot)!); } catch { }
        }

        // 数据目录缺失：绝不能自动回退到真实 %LOCALAPPDATA%\FolderVault
        string? oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA");
        try
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", "");
            bool threw = false;
            try { _ = AppPaths.Root; }
            catch (InvalidOperationException ex) { threw = ex.Message.Contains("FOLDERVAULT_DATA"); }
            check(tag + " 未配置 FOLDERVAULT_DATA 时读取数据目录直接停止（不回退真实用户数据目录）", threw);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", oldData);
        }

        // 批准集合为空（未配置 FOLDERVAULT_TEST_ROOTS / Configure）：闸门直接停止
        string? oldRootsEnv = Environment.GetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS");
        try
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS", "");
            TestIsolation.ResetForTest();
            bool threw = false;
            try { _ = TestIsolation.ApprovedVolumeRoots(); }
            catch (InvalidOperationException ex) { threw = ex.Message.Contains("未配置"); }
            check(tag + " 未配置隔离根集合时目录发现立即停止（不以生产默认位置继续）", threw);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS", oldRootsEnv);
            TestIsolation.Configure(roots.ToArray());
        }

        // 真实驱动器枚举在测试构建中不可达：ApprovedVolumeRoots 只返回已批准根 + 测试保险箱根
        var volumes = TestIsolation.ApprovedVolumeRoots();
        string? vaultEnv = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        check(tag + " 合成卷集合仅包含批准根与测试保险箱根",
            volumes.All(v => InsideAnyRoot(v, roots)) &&
            (string.IsNullOrEmpty(vaultEnv) || volumes.Any(v => string.Equals(
                Path.GetFullPath(v).TrimEnd('\\'), Path.GetFullPath(vaultEnv!).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>每个用例独立的隔离数据目录 / 测试保险箱根（都在已批准的工作区根下）。</summary>
    internal sealed class IsolatedScope : IDisposable
    {
        public string Base { get; }
        private readonly string _oldData;
        private readonly string? _oldVault;
        private readonly string? _oldCustom;

        public IsolatedScope(string work, string name)
        {
            Base = Path.Combine(work, "final-" + name);
            string data = Path.Combine(Base, "appdata");
            string vault = Path.Combine(Base, "vaultroot");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(vault);
            _oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
            _oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
            _oldCustom = AppPaths.CustomRoot;
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vault);
            AppPaths.SetCustomRoot("", null);
        }

        public string NewSource(string name, string content)
        {
            string dir = Path.Combine(Base, "sources");
            Directory.CreateDirectory(dir);
            string p = Path.Combine(dir, name);
            File.WriteAllText(p, content, Encoding.UTF8);
            return p;
        }

        /// <summary>搬迁目标根：必须位于仓库 .screenshots 的测试专属子目录（VaultRootPolicy 拒绝程序目录/临时目录/数据目录）。</summary>
        public string NewCustomDir(string name)
        {
            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
            string dir = Path.Combine(repoRoot, ".screenshots", "_final-tests", Path.GetFileName(Base), name);
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Dispose()
        {
            VaultService.MoveFaultHook = null;
            VaultService.MoveForceCrossVolume = false;
            VaultService.MoveCorruptNextCopy = false;
            VaultService.MoveFreeSpaceOverride = null;
            VaultService.MoveVolumeOnlineOverride = null;
            VaultService.RotationContainerDone = null;
            VaultService.RotationEnumerateHook = null;
            Store.IndexSaveFaultHook = null;
            VaultService.RebuildDirectoryHook = null;
            VaultService.RebuildScannedHook = null;
            VaultService.VaultDirProbeHook = null;
            VaultService.LockVolumeOfflineOverride = null;
            VaultService.LockLedgerSaveFaultHook = null;
            VaultService.ConfigImportFaultHook = null;
            VaultService.TempWorkspacePreDeleteHook = null;
            try
            {
                Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", _oldData);
                Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", _oldVault);
                AppPaths.SetCustomRoot(_oldCustom, null);
            }
            catch { }
            TryDelete(Base);
            try
            {
                string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
                string custom = Path.Combine(repoRoot, ".screenshots", "_final-tests", Path.GetFileName(Base));
                if (Directory.Exists(custom)) Directory.Delete(custom, true);
            }
            catch { }
        }
    }
}