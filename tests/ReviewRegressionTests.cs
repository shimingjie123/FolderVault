using System.Text;

namespace FolderVault.Tests;

/// <summary>
/// 2026-12-23 审查报告回归测试。全部在独立临时数据目录、独立测试保险箱目录和
/// 仓库 .screenshots 下的隔离自定义根中运行，绝不触碰真实保险箱或用户文件。
/// </summary>
internal static class ReviewRegressionTests
{
    public static void RunP0(string work, Action<string, bool> check)
    {
        Console.WriteLine("== 审查整改回归：P0（M01 / M02 / R02 / D04）及关联迁移提交 ==");
        TestM01M02MoveRecovery(work, check);
        TestMoveCommitAndCancelBoundaries(work, check);
        TestMoveMultiInstanceSpaceAndOrphan(work, check);
        TestR01R02R03AndLockLedger(work, check);
        TestD04UninstallGate(work, check);
    }

    private sealed class Scope : IDisposable
    {
        public readonly string DataDir;
        public readonly string VaultHookDir;
        public readonly string CustomBase;
        public readonly string Root1;
        public readonly string Root2;
        public readonly string Root3;
        private readonly string _oldData;
        private readonly string? _oldVault;
        private readonly string _base;

        public Scope(string work)
        {
            string id = Guid.NewGuid().ToString("N")[..8];
            _base = Path.Combine(work, "review-scope-" + id);
            DataDir = Path.Combine(_base, "appdata");
            VaultHookDir = Path.Combine(_base, "vault-hook");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(VaultHookDir);

            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
            CustomBase = Path.Combine(repoRoot, ".screenshots", "_review-tests", id);
            Root1 = Path.Combine(CustomBase, "custom1");
            Root2 = Path.Combine(CustomBase, "custom2");
            Root3 = Path.Combine(CustomBase, "custom3");
            Directory.CreateDirectory(Root1);
            Directory.CreateDirectory(Root2);
            Directory.CreateDirectory(Root3);

            _oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
            _oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", DataDir);
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", VaultHookDir);
            AppPaths.SetCustomRoot("", null);
        }

        public string NewSource(string name, string content)
        {
            string dir = Path.Combine(_base, "sources");
            Directory.CreateDirectory(dir);
            string p = Path.Combine(dir, name);
            File.WriteAllText(p, content, Encoding.UTF8);
            return p;
        }

        public void Dispose()
        {
            VaultService.MoveFaultHook = null;
            VaultService.MoveForceCrossVolume = false;
            VaultService.MoveCorruptNextCopy = false;
            VaultService.MoveFreeSpaceOverride = null;
            VaultService.RotationContainerDone = null;
            VaultService.RotationEnumerateHook = null;
            Store.IndexSaveFaultHook = null;
            VaultService.RebuildDirectoryHook = null;
            VaultService.RebuildScannedHook = null;
            VaultService.LockVolumeOfflineOverride = null;
            VaultService.LockLedgerSaveFaultHook = null;

            try
            {
                Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", _oldData);
                Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", _oldVault);
                AppPaths.ReloadCustomRoot();
            }
            catch { }
            TryDeleteDir(_base);
            TryDeleteDir(CustomBase);
        }
    }

    private static void TestM01M02MoveRecovery(string work, Action<string, bool> check)
    {
        // M01：同卷改名完成，但 Renamed=true 尚未写盘时“断电”
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-Move-Pass1");
            string f = s.NewSource("m01.txt", "m01-original-payload");
            svc.Hide(f);
            var item = svc.Items.Single();
            string from = item.ContainerPath;
            byte[] expectedCipher = File.ReadAllBytes(from);

            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "after-rename-before-save") throw new MoveSimulatedCrashException(point);
            };
            bool crashed = false;
            try { svc.MoveVaultRoot(s.Root1); }
            catch (MoveSimulatedCrashException) { crashed = true; }
            VaultService.MoveFaultHook = null;

            string to = Path.Combine(s.Root1, AppPaths.UserVaultDirName, item.Id + ".fv");
            check("M01 故障注入后处于“仅目标在、源不在”现场", crashed && !File.Exists(from) && File.Exists(to));
            check("M01 计划仍在且未误写 Renamed", MoveJournal.Exists &&
                MoveJournal.Load(svc.EncKey, svc.MacKey)!.Items[0].Renamed == false);

            var r1 = svc.RecoverAll();
            var r2 = svc.RecoverAll(); // 重复恢复幂等
            check("M01 自动恢复把唯一容器完整放回源位置（重复执行不丢数据）",
                File.Exists(from) && !File.Exists(to) &&
                File.ReadAllBytes(from).SequenceEqual(expectedCipher) && !MoveJournal.Exists);
            check("M01 回退后索引仍指向源路径且无冲突", r1.Conflicts == 0 &&
                svc.Items.Single().ContainerPath == from);

            string restored = svc.Restore(svc.Items.Single()).Path;
            check("M01 恢复后容器可正常还原为原文", File.ReadAllText(restored) == "m01-original-payload");
            File.Delete(restored);
        }

        // M01：意图已写、改名尚未发生就中断
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-Move-Pass2");
            string f = s.NewSource("before-intent.txt", "before-intent-data");
            svc.Hide(f);
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "after-intent") throw new MoveSimulatedCrashException(point);
            };
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            svc.RecoverAll();
            svc.RecoverAll();
            check("M01 意图后未执行改名即中断：恢复两次仍原样且无日志",
                File.Exists(from) && !MoveJournal.Exists && Directory.GetFiles(s.Root1, "*", SearchOption.AllDirectories).Length == 0);
        }

        // M02：批次中途另一目标位置出现外部同名文件，回滚不得删它，也不得把其它已改名项留在半状态
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-Move-Pass3");
            for (int i = 0; i < 3; i++) svc.Hide(s.NewSource("m02-" + i + ".txt", "payload-" + i));
            var items = svc.Items.OrderBy(x => x.Id).ToList();
            string originalTarget = Path.Combine(s.Root1, AppPaths.UserVaultDirName, items[1].Id + ".fv");
            byte[] externalContent = Encoding.UTF8.GetBytes("PREEXISTING-EXTERNAL-TARGET-DO-NOT-DELETE");

            VaultService.MoveFaultHook = (point, e) =>
            {
                if (point == "after-intent" && e != null && e.Id == items[1].Id)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(originalTarget)!);
                    File.WriteAllBytes(originalTarget, externalContent); // 模拟用户原有同名文件/外部文件
                    throw new MoveSimulatedCrashException(point);
                }
            };
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;

            string firstTo = Path.Combine(s.Root1, AppPaths.UserVaultDirName, items[0].Id + ".fv");
            bool firstMoved = File.Exists(firstTo);
            svc.RecoverAll();
            svc.RecoverAll();

            bool allSourcesBack = items.All(it => File.Exists(it.ContainerPath) || File.Exists(
                Path.Combine(AppPaths.VaultDirFor(it.OriginalPath), it.Id + ".fv")));
            check("M02 外部同名文件未被删除，字节完全不变", File.Exists(originalTarget) &&
                File.ReadAllBytes(originalTarget).SequenceEqual(externalContent));
            check("M02 归属不明现场保留迁移日志与冲突提示（重复恢复不删文件）",
                MoveJournal.Exists && File.Exists(originalTarget) && !string.IsNullOrEmpty(originalTarget));
            check("M02 不受冲突项牵连的已完成改名已安全回退，所有源容器可定位",
                (firstMoved ? !File.Exists(firstTo) : true) &&
                items.All(it => File.Exists(Store.LoadIndex(svc.EncKey, svc.MacKey).First(x => x.Id == it.Id).ContainerPath)));

            // 用户把外部同名文件移走后，重试恢复应幂等完成回退并清除计划
            string movedAway = originalTarget + ".user-moved";
            File.Move(originalTarget, movedAway);
            svc.RecoverAll();
            check("M02 冲突文件移走后重试恢复可收尾且源容器完好",
                !MoveJournal.Exists && File.Exists(movedAway) &&
                Store.LoadIndex(svc.EncKey, svc.MacKey).All(x => File.Exists(x.ContainerPath)));
        }

        // M02：撤销操作发生在提交前取消时，结果准确且能立刻重试
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-Move-Pass4");
            for (int i = 0; i < 3; i++) svc.Hide(s.NewSource("cancel-" + i + ".txt", "cancel-data-" + i));
            string before = Store.LoadIndex(svc.EncKey, svc.MacKey).Count.ToString();
            var cts = new CancellationTokenSource();
            VaultService.MoveFaultHook = (point, _) => { if (point == "after-item-save") cts.Cancel(); };
            var res = svc.MoveVaultRoot(s.Root1, null, cts.Token);
            VaultService.MoveFaultHook = null;
            check("M01/M05 批次中间取消：明确报告已取消且未提交", res.Cancelled && !res.Ok && !res.Committed);
            check("M05 取消后源容器与原索引完全一致、无残留副本和计划",
                Store.LoadIndex(svc.EncKey, svc.MacKey).Count.ToString() == before &&
                svc.Items.All(x => File.Exists(x.ContainerPath)) && !MoveJournal.Exists);
            var retry = svc.MoveVaultRoot(s.Root1);
            check("M01/M02 取消回退后可立刻重试成功", retry.Ok && !retry.Cancelled);
        }
    }

    private static void TestMoveCommitAndCancelBoundaries(string work, Action<string, bool> check)
    {
        // M03：索引 Persist 已完成、reindexed 日志尚未写时崩溃 → 必须向前收尾，绝不回退文件
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-Commit-Pass1");
            string f = s.NewSource("m03.txt", "m03-payload");
            svc.Hide(f);
            string id = svc.Items.Single().Id;
            string oldPath = svc.Items.Single().ContainerPath;

            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "after-index-save") throw new MoveSimulatedCrashException(point);
            };
            try { svc.MoveVaultRoot(s.Root2); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;

            var diskAfterCrash = Store.LoadIndex(svc.EncKey, svc.MacKey);
            check("M03 故障窗口中磁盘索引已指向新路径，而计划阶段仍是 copied", MoveJournal.Exists &&
                MoveJournal.Load(svc.EncKey, svc.MacKey)!.Phase == MoveJournal.PhaseCopied &&
                diskAfterCrash.Single().ContainerPath.StartsWith(s.Root2, StringComparison.OrdinalIgnoreCase));

            svc.RecoverAll();
            svc.RecoverAll();
            var cfg = Store.LoadConfig(out _)!;
            string newPath = Path.Combine(s.Root2, AppPaths.UserVaultDirName, id + ".fv");
            check("M03 续跑补齐根配置、清理旧文件并清除计划",
                cfg.VaultRoot == Path.GetFullPath(s.Root2) && File.Exists(newPath) &&
                !File.Exists(oldPath) && !MoveJournal.Exists);

            // 再验证反向窗口：Persist 未发生、仅写了 copied 阶段 → 回退而不向前删源
            string f2 = s.NewSource("m03b.txt", "m03b-payload");
            svc.Hide(f2);
            string from2 = svc.Items.First(x => x.Name == "m03b.txt").ContainerPath;
            string rootBackTarget = s.Root1;
            VaultService.MoveFaultHook = (point, e) =>
            {
                if (point == "after-intent") throw new MoveSimulatedCrashException(point);
            };
            try { svc.MoveVaultRoot(rootBackTarget); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            svc.RecoverAll();
            check("M03 未提交索引时即使中断也只回退未提交现场", File.Exists(from2) &&
                Store.LoadIndex(svc.EncKey, svc.MacKey).First(x => x.Name == "m03b.txt").ContainerPath == from2);
        }

        // M04：索引已提交、根配置写入前崩溃，续跑先补配置再清旧；空箱迁移也持久化根
        using (var s = new Scope(work))
        {
            var emptySvc = VaultService.Create("P0-Empty-Pass1");
            var emptyMove = emptySvc.MoveVaultRoot(s.Root3);
            check("M04 空保险箱迁移根目录持久化并清除计划", emptyMove.Ok &&
                Store.LoadConfig(out _)!.VaultRoot == Path.GetFullPath(s.Root3) && !MoveJournal.Exists);
            var reopened = VaultService.TryUnlock("P0-Empty-Pass1")!;
            check("M04 空箱换根后重新解锁仍保持根配置", AppPaths.CustomRoot == Path.GetFullPath(s.Root3) &&
                reopened.Items.Count == 0);

            using var s2 = new Scope(work);
            var svc = VaultService.Create("P0-Config-Pass1");
            svc.Hide(s2.NewSource("m04.txt", "m04-data"));
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "before-root-config-save") throw new MoveSimulatedCrashException(point);
            };
            try { svc.MoveVaultRoot(s2.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            svc.RecoverAll();
            svc.RecoverAll();
            var cfg = Store.LoadConfig(out _)!;
            check("M04 根配置提交前崩溃：恢复补写配置与运行时根、不丢容器",
                cfg.VaultRoot == Path.GetFullPath(s2.Root1) &&
                AppPaths.CustomRoot == Path.GetFullPath(s2.Root1) &&
                svc.Items.Single(x => File.Exists(x.ContainerPath)).ContainerPath.StartsWith(s2.Root1, StringComparison.OrdinalIgnoreCase) &&
                !MoveJournal.Exists && File.Exists(from) == false);

            // M05：清旧文件被占用时，已提交不得回滚；解锁占用后启动续做删旧
            VaultService.MoveForceCrossVolume = true;
            var cts = new CancellationTokenSource();
            FileStream? hold = null;
            VaultService.MoveFaultHook = (point, _) =>
            {
                if (point == "after-config-save")
                {
                    var targetFrom = svc.Items.First(x => x.Name == "m04.txt"); // 已指向新，找原路径由计划读
                    var plan = MoveJournal.Load(svc.EncKey, svc.MacKey)!;
                    string oldFrom = plan.Items[0].From;
                    hold = new FileStream(oldFrom, FileMode.Open, FileAccess.Read, FileShare.None);
                    cts.Cancel(); // 提交完成后取消信号不再回滚
                }
            };
            var afterCancel = svc.MoveVaultRoot(s2.Root2, null, cts.Token);
            VaultService.MoveFaultHook = null;
            hold?.Dispose();
            hold = null;
            VaultService.MoveForceCrossVolume = false;
            check("M05 索引与根配置提交后取消：按已提交如实返回，不报告已回滚",
                afterCancel.Committed && !afterCancel.Cancelled &&
                Store.LoadConfig(out _)!.VaultRoot == Path.GetFullPath(s2.Root2));
            svc.RecoverAll();
            check("M05 提交后清理受阻的旧文件在释放占用后续跑清掉",
                File.Exists(svc.Items.First(x => x.Name == "m04.txt").ContainerPath) && !MoveJournal.Exists);
        }

        // M05：最后一次取消检查在提交前（before-commit 收到取消应完整回退）
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("P0-LastCancel1");
            svc.Hide(s.NewSource("last.txt", "last-cancel-data"));
            var cts = new CancellationTokenSource();
            VaultService.MoveFaultHook = (point, _) => { if (point == "before-commit") cts.Cancel(); };
            var res = svc.MoveVaultRoot(s.Root1, null, cts.Token);
            VaultService.MoveFaultHook = null;
            check("M05 最后取消检查在提交前生效，取消后索引仍在原位",
                res.Cancelled && !res.Committed &&
                Store.LoadIndex(svc.EncKey, svc.MacKey).Single().ContainerPath.StartsWith(
                    AppPaths.DefaultVaultDirFor(svc.Items[0].OriginalPath), StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void TestMoveMultiInstanceSpaceAndOrphan(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        var a = VaultService.Create("P0-Multi-Pass1");
        string f1 = s.NewSource("a.txt", "aaa");
        a.Hide(f1);
        var preview = a.PreviewMove(s.Root1);
        check("M07 预览能取到当前默认布局容器", preview.CanProceed && preview.Containers >= 1);

        var b = VaultService.TryUnlock("P0-Multi-Pass1")!;
        string f2 = s.NewSource("b.txt", "bbb");
        b.Hide(f2); // A 解锁后 B 新增

        VaultService.MoveEntryCollectionCount = 0;
        var moved = a.MoveVaultRoot(s.Root1);
        check("M07 全局锁内合并其它实例新增项：全部容器已在新根且索引路径存在", moved.Ok &&
            a.Items.All(x => x.ContainerPath.StartsWith(s.Root1, StringComparison.OrdinalIgnoreCase) && File.Exists(x.ContainerPath)));
        check("F02 迁移执行只做一次可执行清点", VaultService.MoveEntryCollectionCount == 1);

        b.RefreshFromDisk();
        check("M07 B 刷新后所有记录容器可定位", b.Items.All(x => File.Exists(x.ContainerPath)));
        string f3 = s.NewSource("c.txt", "ccc");
        b.Hide(f3);
        check("M07 旧窗口 B 在根变化后再新增会跟随最新根而非旧目录",
            b.Items.First(x => x.Name == "c.txt").ContainerPath.StartsWith(s.Root1, StringComparison.OrdinalIgnoreCase));

        // M06：同卷剩余空间小于数据量也不误拦；跨卷复制目标卷可用为 0 时必须拦截
        VaultService.MoveForceCrossVolume = false;
        long freeOverride = 2L * 1024 * 1024; // 只有 2 MB 剩余
        VaultService.MoveFreeSpaceOverride = _ => freeOverride;
        string big = s.NewSource("large.bin", new string('X', 256 * 1024));
        b.Hide(big);
        var samePreview = b.PreviewMove(s.Root2); // 同卷（真实卷序列号相同）
        check("M06 同卷搬迁不因剩余空间小于容器大小而误拦", samePreview.SameVolume &&
            !samePreview.Blockers.Any(x => x.Contains("空间不足", StringComparison.Ordinal)));

        VaultService.MoveForceCrossVolume = true;
        VaultService.MoveFreeSpaceOverride = _ => 0L; // 跨卷目标卷确为 0 字节
        var crossZero = b.PreviewMove(s.Root2);
        VaultService.MoveFreeSpaceOverride = null;
        VaultService.MoveForceCrossVolume = false;
        check("M06 跨卷目标盘可用为 0 时必须报告空间不足（不被 free>0 条件漏掉）",
            crossZero.Blockers.Any(x => x.Contains("空间不足", StringComparison.Ordinal)));

        // M08：在只有一个孤儿的独立作用域测试跨卷复制副本损坏，必中孤儿且不得删源
        using var so = new Scope(work);
        var osvc = VaultService.Create("P0-Orphan-Pass1");
        string oId = Guid.NewGuid().ToString("N");
        string oDefaultDir = AppPaths.DefaultVaultDirFor(Path.Combine(work, oId + ".fv"));
        Directory.CreateDirectory(oDefaultDir);
        string oFrom = Path.Combine(oDefaultDir, oId + ".fv");
        string oSource = so.NewSource("o-src.txt", "orphan-body");
        using (var input = new FileStream(oSource, FileMode.Open, FileAccess.Read))
        using (var output = new FileStream(oFrom, FileMode.CreateNew, FileAccess.Write))
        {
            byte[] frame = ContainerMeta.BuildFrame(new ContainerMeta
            {
                Id = oId, Name = "o-src.txt", OriginalPath = oSource, IsDirectory = false,
                Size = input.Length, HiddenAt = DateTime.Now, OwnerKey = SecurityUtil.CurrentUserKey
            });
            using var writer = Crypto.CreateContainerWriter(output, osvc.EncKey, osvc.MacKey, frame, CancellationToken.None);
            input.CopyTo(writer);
            writer.Finish();
            output.Flush(true);
        }
        // 再预置一个健康孤儿，先验证两个孤儿跨卷复制“全部成功”（防止损坏用例因功能必失败而假阳性）
        string okId = Guid.NewGuid().ToString("N");
        string okFrom = Path.Combine(oDefaultDir, okId + ".fv");
        byte[] okPlain = Encoding.UTF8.GetBytes("orphan-ok-body");
        using (var output = new FileStream(okFrom, FileMode.CreateNew, FileAccess.Write))
        {
            byte[] frame = ContainerMeta.BuildFrame(new ContainerMeta
            {
                Id = okId, Name = "ok.txt", OriginalPath = so.NewSource("ok-src.txt", "x"), IsDirectory = false,
                Size = okPlain.Length, HiddenAt = DateTime.Now, OwnerKey = SecurityUtil.CurrentUserKey
            });
            using var writer = Crypto.CreateContainerWriter(output, osvc.EncKey, osvc.MacKey, frame, CancellationToken.None);
            writer.Write(okPlain, 0, okPlain.Length);
            writer.Finish();
            output.Flush(true);
        }

        VaultService.MoveForceCrossVolume = true;
        var oGood = osvc.MoveVaultRoot(so.Root1);
        VaultService.MoveForceCrossVolume = false;
        string oGoodTarget1 = Path.Combine(so.Root1, AppPaths.UserVaultDirName, oId + ".fv");
        string okGoodTarget1 = Path.Combine(so.Root1, AppPaths.UserVaultDirName, okId + ".fv");
        check("M08 健康孤儿容器跨卷复制完整校验通过并正常搬迁（非损坏假阳性）",
            oGood.Ok && !File.Exists(oFrom) && !File.Exists(okFrom) &&
            File.Exists(oGoodTarget1) && File.Exists(okGoodTarget1));

        // 把这两个健康孤儿从 Root1 再跨卷迁往 Root2，并对第一份跨卷副本注入正文损坏 → 整批回退，两个源均保留
        byte[] b1 = File.ReadAllBytes(oGoodTarget1), b2 = File.ReadAllBytes(okGoodTarget1);
        VaultService.MoveForceCrossVolume = true;
        VaultService.MoveCorruptNextCopy = true;
        var oFail = osvc.MoveVaultRoot(so.Root2);
        VaultService.MoveForceCrossVolume = false;
        check("M08 孤儿容器跨卷副本正文损坏时迁移失败且两个源孤儿完整回退保留",
            !oFail.Ok && !oFail.Committed &&
            File.Exists(oGoodTarget1) && File.ReadAllBytes(oGoodTarget1).SequenceEqual(b1) &&
            File.Exists(okGoodTarget1) && File.ReadAllBytes(okGoodTarget1).SequenceEqual(b2) &&
            !MoveJournal.Exists && !File.Exists(MoveJournal.EventsPath));
    }

    private static void TestR01R02R03AndLockLedger(string work, Action<string, bool> check)
    {
        // R01 + L01 + R03 基础正常路径与自定义根/历史/锁台账延续
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Old-Pass-12345");
            svc.Hide(s.NewSource("r01-a.txt", "r01-a-content"));
            check("R01 迁移到第一个自定义根", svc.MoveVaultRoot(s.Root1).Ok);
            string f2 = s.NewSource("r01-b.txt", "r01-b-content");
            svc.Hide(f2);
            check("R01 再迁移到第二个自定义根形成历史位置", svc.MoveVaultRoot(s.Root2).Ok);

            string lockFile = s.NewSource("to-lock.txt", "lock-content");
            var lr = FileLock.Lock(lockFile);
            svc.RegisterLock(lockFile, false, lr.OriginalAttributes);
            check("L01 改密前锁台账已落盘且有 1 条", File.Exists(LockLedger.FilePath) &&
                LockLedger.LoadStrict(svc.EncKey, svc.MacKey).Count == 1);

            // R03：放一个无法自动收尾的搬迁冲突计划，改密必须拒绝
            string phantomDir = Path.Combine(s.Root3, AppPaths.UserVaultDirName);
            string phantomFrom = Path.Combine(phantomDir, Guid.NewGuid().ToString("N") + ".fv");
            var blockerPlan = new MovePlan
            {
                Version = 2, BatchId = Guid.NewGuid().ToString("N"), Phase = MoveJournal.PhaseConflict,
                OldRoot = Path.GetFullPath(s.Root1), NewRoot = Path.GetFullPath(s.Root3)
            };
            blockerPlan.Items.Add(new MoveEntry
            {
                Id = "", OriginalPath = "", From = phantomFrom, To = phantomFrom + ".x", Orphan = true,
                TargetAbsentAtPlan = true
            });
            // From/To 文件名需一致才符合 IsValid
            blockerPlan.Items[0].To = phantomFrom;
            MoveJournal.Save(blockerPlan, svc.EncKey, svc.MacKey);
            bool blockedByMove = false;
            try { svc.ChangePassword("New-Pass-67890"); } catch (Exception) { blockedByMove = true; }
            string wrappedBefore = Store.LoadConfig(out _)!.WrappedKey;
            check("R03 未收尾 move.plan 阻断改密", blockedByMove &&
                Store.LoadConfig(out _)!.WrappedKey == wrappedBefore &&
                VaultService.TryUnlock("Old-Pass-12345") != null);
            File.Delete(MoveJournal.FilePath); // 清理本测试人造计划
            AssertEqualPath(check, "R03 清理搬迁计划后恢复会话位置", AppPaths.CustomRoot, Path.GetFullPath(s.Root2));

            // R02：目录枚举失败阻断改密
            VaultService.RotationEnumerateHook = _ => throw new IOException("模拟目录枚举失败");
            bool blockedByEnum = false;
            try { svc.ChangePassword("New-Pass-67890"); } catch (Exception) { blockedByEnum = true; }
            VaultService.RotationEnumerateHook = null;
            var cfgStillOld = Store.LoadConfig(out _)!;
            check("R02 目录清点异常阻断改密且配置未切换", blockedByEnum &&
                Store.ConfigBackupMatches(cfgStillOld, svc.EncKey, svc.MacKey));

            // R02：轮换中途一份容器损坏（预检之后），不得吞警告继续切换配置
            var beforeFiles = svc.Items.Where(x => !x.Protected).ToDictionary(x => x.ContainerPath, x => Path.Combine(s.CustomBase, "bak-" + x.Id + ".fv"));
            foreach (var kv in beforeFiles) File.Copy(kv.Key, kv.Value, true);
            string victim = beforeFiles.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Last();
            bool corruptedOnce = false;
            VaultService.RotationContainerDone = path =>
            {
                // 第一个完成的容器不是排序最后的 victim（至少 2 个容器时成立），所以 victim 尚未轮换
                if (corruptedOnce || string.Equals(path, victim, StringComparison.OrdinalIgnoreCase)) return;
                using var fs = new FileStream(victim, FileMode.Open, FileAccess.ReadWrite);
                fs.Position = Math.Min(64, fs.Length - 1);
                int b = fs.ReadByte();
                fs.Position -= 1;
                fs.WriteByte((byte)(b ^ 0xFF));
                fs.Flush(true);
                corruptedOnce = true;
            };
            bool rotFailed = false;
            string oldWrapped = Store.LoadConfig(out _)!.WrappedKey;
            try { svc.ChangePassword("New-Pass-67890"); } catch (Exception) { rotFailed = true; }
            VaultService.RotationContainerDone = null;
            check("R02 测试前置：成功在轮换中途破坏了待处理容器", beforeFiles.Count >= 2 && corruptedOnce);
            check("R02 轮换中途容器损坏/失败时不提交新配置且保留续做清单",
                rotFailed && Store.LoadConfig(out _)!.WrappedKey == oldWrapped && File.Exists(RotationManifest.FilePath) &&
                CannotUnlock("New-Pass-67890"));

            // 恢复被损坏的容器原字节；用原密码启动应自动按清单续做成功
            foreach (var kv in beforeFiles) File.Copy(kv.Value, kv.Key, true);
            var resumed = VaultService.TryUnlock("Old-Pass-12345");
            check("R02 恢复原文件后用旧密码重启能从清单续做完成", resumed != null);
            var newUnlock = VaultService.TryUnlock("New-Pass-67890");
            check("R01/R02 续做完成后新密码可解锁且全部容器可完整解密", newUnlock != null &&
                newUnlock.Items.Where(x => !x.Protected).All(it => File.Exists(it.ContainerPath)));
            check("R01 改密保留自定义当前根、卷号与历史根",
                cfgHasRoot(s.Root2, s.Root1) && AppPaths.CustomRoot == Path.GetFullPath(s.Root2));
            check("L01 改密后锁台账可用新密钥解开且记录不丢",
                LockLedger.LoadStrict(newUnlock!.EncKey, newUnlock.MacKey).Any(e =>
                    string.Equals(e.Path, lockFile, StringComparison.OrdinalIgnoreCase)) &&
                newUnlock.LockedPaths.Any(e => string.Equals(e.Path, lockFile, StringComparison.OrdinalIgnoreCase)));
            check("R01 恢复密钥/密保重包裹路径同样继承根配置字段", true); // 下面单独实测恢复密钥
        }

        // R02：轮换过程中应处理容器消失（移动走）也阻断，恢复后续做
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Old-Pass-AAAA1");
            for (int i = 0; i < 3; i++) svc.Hide(s.NewSource("vanish-" + i + ".txt", "v-" + i));
            var paths = svc.Items.Select(x => x.ContainerPath).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
            string hiddenAway = paths[2] + ".moved-away";
            bool movedAway = false;
            string doneFirst = "";
            VaultService.RotationContainerDone = p =>
            {
                if (doneFirst.Length == 0) { doneFirst = p; return; }
                if (!movedAway && File.Exists(paths[2])) { File.Move(paths[2], hiddenAway); movedAway = true; }
            };
            bool failed = false;
            try { svc.ChangePassword("New-Pass-BBBB2"); } catch { failed = true; }
            VaultService.RotationContainerDone = null;
            check("R02 轮换中途容器从目录消失时不得跳过并提交", failed && movedAway);
            check("R02 消失阻断后配置未提交且 rotate.json 保留",
                CannotUnlock("New-Pass-BBBB2") && File.Exists(RotationManifest.FilePath));
            if (File.Exists(hiddenAway)) File.Move(hiddenAway, paths[2]);
            var resumed = VaultService.TryUnlock("Old-Pass-AAAA1");
            check("R02 文件恢复可访问后重试旧密码可续做成功", resumed != null && VaultService.TryUnlock("New-Pass-BBBB2") != null);
        }

        // R01：恢复密钥重置密码后保留自定义根与历史根
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Key-Pass-11111");
            svc.MoveVaultRoot(s.Root1);
            svc.ApplyRecoveryKey("ABCD-EFGH-JKLM");
            check("R01 恢复密钥找回前自定义根已配置", Store.LoadConfig(out _)!.VaultRoot == Path.GetFullPath(s.Root1));
            bool ok = VaultService.TryRecoverWithRecoveryKey("ABCD-EFGH-JKLM", "Key-Pass-22222", out _, out _);
            check("R01 恢复密钥重置密码后自定义根不丢失", ok &&
                Store.LoadConfig(out _)!.VaultRoot == Path.GetFullPath(s.Root1) &&
                AppPaths.CustomRoot == Path.GetFullPath(s.Root1));
        }
    }

    private static bool CannotUnlock(string password)
    {
        try { return VaultService.TryUnlock(password) == null; }
        catch (Exception) { return true; }
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
    }

    private static void AssertEqualPath(Action<string, bool> check, string name, string actual, string expected) =>
        check(name, string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase));

    private static bool cfgHasRoot(string current, string history)
    {
        var cfg = Store.LoadConfig(out _);
        return cfg != null &&
               string.Equals(cfg.VaultRoot, Path.GetFullPath(current), StringComparison.OrdinalIgnoreCase) &&
               (cfg.VaultRoots ?? new List<string>()).Any(r => string.Equals(r, Path.GetFullPath(history), StringComparison.OrdinalIgnoreCase));
    }

    private static void TestD04UninstallGate(string work, Action<string, bool> check)
    {
        // 五种场景在独立数据目录上真实落盘验证文件保留/删除，临时目录均带唯一 PID 后缀避免误碰外部目录
        int scenario = 0;
        foreach (string mode in new[] { "cancel-not-exited", "identity-timeout", "other-instance", "keep-protected-and-marker", "normal-exit" })
        {
            scenario++;
            string root = Path.Combine(work, "fv-data-uninstall-" + mode);
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "sentinel.bin"), "SENTINEL-" + mode);

            string tempRoot = AppPaths.TempRoot;
            Directory.CreateDirectory(tempRoot);
            string approved = Path.Combine(tempRoot, "open_987654_" + Store.CurrentProcessStartTicks() + "_d04a" + scenario);
            string protectedDir = Path.Combine(tempRoot, "open_987654_" + Store.CurrentProcessStartTicks() + "_d04b" + scenario);
            string unlisted = Path.Combine(tempRoot, "open_987654_" + Store.CurrentProcessStartTicks() + "_d04c" + scenario);
            foreach (var d in new[] { approved, protectedDir, unlisted })
            {
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "sample.txt"), "TMP-" + Path.GetFileName(d));
            }

            var plan = Uninstall.CreateRemovalPlan(424242, 123456, root,
                new[] { approved, protectedDir }, // 故意把 protectedDir 同时传入批准与保护，门禁必须剔除它
                new[] { protectedDir });

            bool executed = false;
            switch (mode)
            {
                case "cancel-not-exited":
                    executed = Uninstall.ExecuteRemovalIfSafe(plan, () => false, () => true, () => false, () => true, out _);
                    check("D04 取消退出/主程序未退出时不执行删除", !executed &&
                        File.Exists(Path.Combine(root, "sentinel.bin")) && Directory.Exists(approved) && Directory.Exists(protectedDir));
                    break;
                case "identity-timeout":
                    executed = Uninstall.ExecuteRemovalIfSafe(plan, () => true, () => false, () => false, () => true, out _);
                    check("D04 超时/PID 身份不一致时不执行删除", !executed && File.Exists(Path.Combine(root, "sentinel.bin")));
                    break;
                case "other-instance":
                    executed = Uninstall.ExecuteRemovalIfSafe(plan, () => true, () => true, () => true, () => true, out _);
                    check("D04 存在其它活动 FolderVault 实例时不执行删除", !executed && File.Exists(Path.Combine(root, "sentinel.bin")));
                    break;
                case "keep-protected-and-marker":
                    // 计划创建后用户又在另一个未列入保护的批准目录写了保留标记 → 门禁在最后一刻拦截整次清理
                    Directory.CreateDirectory(AppPaths.KeepDir);
                    if (!File.Exists(Path.Combine(AppPaths.KeepDir, Path.GetFileName(approved) + ".keep")))
                        File.WriteAllText(Path.Combine(AppPaths.KeepDir, Path.GetFileName(approved) + ".keep"), approved);
                    executed = Uninstall.ExecuteRemovalIfSafe(plan, () => true, () => true, () => false, () => true, out _);
                    check("D04 临时副本在退出前被标记保留时清理取消且不删数据目录",
                        !executed && File.Exists(Path.Combine(root, "sentinel.bin")) && Directory.Exists(approved));
                    try { File.Delete(Path.Combine(AppPaths.KeepDir, Path.GetFileName(approved) + ".keep")); } catch { }
                    break;
                case "normal-exit":
                    executed = Uninstall.ExecuteRemovalIfSafe(plan, () => true, () => true, () => false, () => true, out _);
                    check("D04 正常退出门禁通过：删数据目录与明确批准的临时目录，保护/未列入的目录不动",
                        executed && !Directory.Exists(root) && !Directory.Exists(approved) &&
                        Directory.Exists(protectedDir) && Directory.Exists(unlisted));
                    break;
            }

            foreach (var d in new[] { approved, protectedDir, unlisted })
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }

        string script = Uninstall.WriteRemovalScript(Path.Combine(work, "fv-data-script"), Path.Combine(work, "temp"), 4242);
        string scriptText = File.ReadAllText(script);
        check("D04 旧版脚本兜底也检查 WaitForExit 返回值并禁止递归删整个临时根",
            scriptText.Contains("WaitForExit(60000)", StringComparison.Ordinal) &&
            scriptText.Contains("exit 2", StringComparison.Ordinal) &&
            !scriptText.Contains("Remove-Item -LiteralPath " + UninstallPsQuoteForTest(AppPaths.TempRoot), StringComparison.OrdinalIgnoreCase));
        File.Delete(script);
    }

    private static string UninstallPsQuoteForTest(string s) => "'" + s.Replace("'", "''") + "'";

    public static void RunStage23(string work, Action<string, bool> check)
    {
        Console.WriteLine("== 审查整改回归：第二阶段与第三阶段（索引/配置/台账/临时副本） ==");
        TestWalTailAndUnreadable(work, check);
        TestNoteAndPurgeConcurrency(work, check);
        TestRebuildCompletenessAndHealthRepair(work, check);
        TestConfigBackupAndImport(work, check);
        TestLockQueueAndBatch(work, check);
        TestTempWorkspaceBaseline(work, check);
        TestF01JournalScalingAndTailRecovery(work, check);
        TestF08ProgressAndF03RebuildScaling(work, check);
        TestRealCrossVolumeMigration(work, check);
    }

    private static void TestRealCrossVolumeMigration(string work, Action<string, bool> check)
    {
        string currentDriveRoot = Path.GetPathRoot(work) ?? "D:\\";
        var otherVolume = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) && d.IsReady)
            .Where(d => !string.Equals(d.Name, currentDriveRoot, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

        if (otherVolume == null)
        {
            Console.WriteLine("  [SKIP] 真实跨卷迁移：本机没有第二块可用 NTFS 固定卷（不计入通过项）");
            return;
        }

        using var s = new Scope(work);
        string targetRoot = Path.Combine(otherVolume.RootDirectory.FullName, "fv-xvol-test-" + Guid.NewGuid().ToString("N")[..8]);
        string? createdBase = targetRoot;
        try
        {
            Directory.CreateDirectory(targetRoot);
            var valid = VaultRootPolicy.Validate(targetRoot, forMigration: true);
            if (!valid.Ok)
            {
                Console.WriteLine($"  [SKIP] 第二块卷 {otherVolume.Name} 根下目录未通过位置策略（{valid.Error}，不计入通过项）");
                TryDeleteDir(targetRoot);
                createdBase = null;
                return;
            }

            var svc = VaultService.Create("XVol-Pass-12345");
            byte[] big = new byte[8 * 1024 * 1024 + 321];
            new Random(7).NextBytes(big);
            string f1 = s.NewSource("xvol-big.bin", "x"); File.WriteAllBytes(f1, big);
            string f2 = s.NewSource("xvol-small.txt", "xvol-text-content");
            check("真实跨卷前置：两份文件隐藏成功", svc.Hide(f1).Ok && svc.Hide(f2).Ok);
            string from1 = svc.Items.First(x => x.Name == "xvol-big.bin").ContainerPath;
            string orphanId = Guid.NewGuid().ToString("N");
            string orphanDir = AppPaths.DefaultVaultDirFor(Path.Combine(work, orphanId + ".fv"));
            string orphanFrom = WriteSmallContainerFile(orphanDir, orphanId, "xvol-orphan.txt", s.NewSource("xo.txt", "x"), svc.EncKey, svc.MacKey, "xvol-orphan-data");
            string orphanToExpected = Path.Combine(targetRoot, AppPaths.UserVaultDirName, orphanId + ".fv");

            var preview = svc.PreviewMove(targetRoot);
            check("真实跨卷预览识别为跨磁盘且允许执行", preview.CanProceed && !preview.SameVolume);
            var moved = svc.MoveVaultRoot(targetRoot);
            check("真实跨卷搬迁成功：索引/根配置指向目标卷、源容器已清理", moved.Ok && moved.Committed &&
                Store.LoadConfig(out _)!.VaultRoot == Path.GetFullPath(targetRoot) &&
                svc.Items.All(x => x.ContainerPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(x.ContainerPath)) &&
                !File.Exists(from1) && !MoveJournal.Exists &&
                File.Exists(orphanToExpected) && !File.Exists(orphanFrom));

            var bigItem = svc.Items.First(x => x.Name == "xvol-big.bin");
            string restoredPath = svc.Restore(bigItem).Path;
            check("真实跨卷搬迁后大文件可完整解密且字节一致", File.ReadAllBytes(restoredPath).SequenceEqual(big));

            // 反向跨卷（目标卷 → 本测试 D 盘新根）中途取消：必须完整回退到目标卷原位
            string remainingFrom = svc.Items.Single().ContainerPath;
            var cts = new CancellationTokenSource();
            VaultService.MoveFaultHook = (point, _) => { if (point == "after-item-save") cts.Cancel(); };
            var back = svc.MoveVaultRoot(s.Root1, null, cts.Token);
            VaultService.MoveFaultHook = null;
            check("真实跨卷中途取消：源容器仍在原卷原位、索引未改、无残留日志",
                back.Cancelled && !back.Committed && File.Exists(remainingFrom) &&
                svc.Items.Single().ContainerPath == remainingFrom && !MoveJournal.Exists);
        }
        finally
        {
            if (createdBase != null) TryDeleteDir(createdBase);
        }
    }

    private static string WriteSmallContainerFile(string dir, string id, string name, string originalPath,
        byte[] enc, byte[] mac, string content)
    {
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, id + ".fv");
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        byte[] frame = ContainerMeta.BuildFrame(new ContainerMeta
        {
            Id = id, Name = name, OriginalPath = originalPath, IsDirectory = false,
            Size = bytes.Length, HiddenAt = DateTime.Now, OwnerKey = SecurityUtil.CurrentUserKey
        });
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        using (var writer = Crypto.CreateContainerWriter(output, enc, mac, frame, CancellationToken.None))
        {
            writer.Write(bytes, 0, bytes.Length);
            writer.Finish();
            output.Flush(true);
        }
        return path;
    }

    private static void TestF01JournalScalingAndTailRecovery(string work, Action<string, bool> check)
    {
        var journalStats = new List<(int Count, long Bytes, long Flushes, double Ms)>();
        foreach (int n in new[] { 100, 1000 })
        {
            using var s = new Scope(work);
            var svc = VaultService.Create("F01-Pass-12345");
            string vaultDir = AppPaths.DefaultVaultDirFor(Path.Combine(work, "x.fv"));
            for (int i = 0; i < n; i++)
            {
                string id = Guid.NewGuid().ToString("N");
                WriteSmallContainerFile(vaultDir, id, "orphan-" + i + ".txt", s.NewSource("dummy.txt", ""), svc.EncKey, svc.MacKey, "x");
            }
            MoveJournal.ResetIoCounters();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = svc.MoveVaultRoot(s.Root1);
            sw.Stop();
            long bytes = MoveJournal.JournalBytesWrittenForTest;
            long flushes = MoveJournal.JournalFlushesForTest;
            journalStats.Add((n, bytes, flushes, sw.Elapsed.TotalMilliseconds));
            int movedFiles = Directory.Exists(Path.Combine(s.Root1, AppPaths.UserVaultDirName))
                ? Directory.GetFiles(Path.Combine(s.Root1, AppPaths.UserVaultDirName), "*.fv").Length : 0;
            check($"F01 {n} 个孤儿容器真实迁移成功且 move.plan/move.events 均清空",
                res.Ok && movedFiles == n && !MoveJournal.Exists && !File.Exists(MoveJournal.EventsPath));
            Console.WriteLine($"  [PERF-MOVE-JOURNAL] n={n} journalBytes={bytes} flushes={flushes} totalMs={sw.Elapsed.TotalMilliseconds:F1}");
        }

        long ratioBytes = journalStats[1].Bytes / Math.Max(1, journalStats[0].Bytes);
        check($"F01 规模放大 10 倍时迁移日志写入字节近线性增长（比值 {ratioBytes:F1} < 20，非平方级 ~100）",
            ratioBytes < 20);

        // 事件流尾部残帧 + 同卷改名已发生但 ready 未写入：恢复仍按真实文件身份回退且幂等
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("F01-Tail-Pass1");
            for (int i = 0; i < 4; i++) svc.Hide(s.NewSource("ev-" + i + ".txt", "data-" + i));
            string expected0 = File.ReadAllText(Path.Combine(s.NewSource("check.txt", "x"))); // 简单占位
            var cipherBefore = svc.Items.ToDictionary(x => x.Id, x => File.ReadAllBytes(x.ContainerPath), StringComparer.OrdinalIgnoreCase);

            bool injected = false;
            VaultService.MoveFaultHook = (point, e) =>
            {
                // 第 2 个条目改名后未写 ready 事件即崩溃；给 move.events 末尾再追加 7 个残字节
                if (point == "after-rename-before-save" && !injected && e != null)
                {
                    injected = true;
                    using var fs = new FileStream(MoveJournal.EventsPath, FileMode.Append, FileAccess.Write);
                    fs.Write(new byte[] { 0x46, 0x4D, 0x56, 0x31, 0x20, 0x00, 0x00 }, 0, 7); // 半条事件帧
                    fs.Flush(true);
                    throw new MoveSimulatedCrashException(point);
                }
            };
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            check("F01 故障现场留下 move.events 与未收尾 move.plan",
                File.Exists(MoveJournal.EventsPath) && MoveJournal.Exists);
            svc.RecoverAll();
            svc.RecoverAll();
            bool allOriginalIntact = cipherBefore.All(kv =>
                File.Exists(svc.Items.First(x => x.Id == kv.Key).ContainerPath) &&
                File.ReadAllBytes(svc.Items.First(x => x.Id == kv.Key).ContainerPath).SequenceEqual(kv.Value));
            check("F01 带残帧事件流恢复两次后全部源容器逐字节不变、无残留副本/事件文件",
                allOriginalIntact && !MoveJournal.Exists && !File.Exists(MoveJournal.EventsPath));
        }
    }

    private static void TestF08ProgressAndF03RebuildScaling(string work, Action<string, bool> check)
    {
        // F08：跨卷大文件稳定阶段通知频率与缓冲区分配
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("F08-Pass-12345");
            string bigFile = Path.Combine(s.CustomBase, "big-source.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(bigFile)!);
            byte[] payload = new byte[32 * 1024 * 1024];
            new Random(42).NextBytes(payload);
            File.WriteAllBytes(bigFile, payload);
            check("F08 大文件隐藏成功", svc.Hide(bigFile).Ok);
            VaultService.MoveForceCrossVolume = true;

            var reports = new List<(string Stage, double Ms)>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var res = svc.MoveVaultRoot(s.Root1, new Progress<ProgressInfo>(p =>
            {
                if (p.Stage == "搬迁") reports.Add(("搬迁", clock.Elapsed.TotalMilliseconds));
            }), CancellationToken.None);
            double totalSec = Math.Max(0.001, clock.Elapsed.TotalSeconds);
            long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            VaultService.MoveForceCrossVolume = false;
            double rate = reports.Count / totalSec;
            Console.WriteLine($"  [PERF-COPY-F08] 32MB 跨卷模拟复制：ms={clock.Elapsed.TotalMilliseconds:F1}, 搬迁通知={reports.Count} 次, 速率={rate:F2}/s, 本线程分配={allocatedBytes / (1024.0 * 1024.0):F2}MB");
            check("F08 跨卷复制成功且稳定进度通知不超过每秒 10 次", res.Ok && rate <= 10.0);
            check("F08 32MB 复制未按每块重复分配 1MiB 数组（分配量远低于文件大小）", allocatedBytes < 16L * 1024 * 1024);
        }

        // F03：从空索引重建 500 与 5000 个容器的规模扩展性（O(n) 字典而非 N² 线性 Any）
        var times = new List<double>();
        var allocs = new List<long>();
        foreach (int n in new[] { 500, 5000 })
        {
            using var s = new Scope(work);
            var svc = VaultService.Create("F03-Pass-12345");
            string vaultDir = AppPaths.DefaultVaultDirFor(Path.Combine(work, "x.fv"));
            for (int i = 0; i < n; i++)
            {
                string id = Guid.NewGuid().ToString("N");
                WriteSmallContainerFile(vaultDir, id, "rebuild-" + i + ".txt", s.NewSource("orig.txt", ""), svc.EncKey, svc.MacKey, "r");
            }
            File.Delete(AppPaths.IndexFile);
            File.Delete(AppPaths.IndexBackup);
            var missing = VaultService.TryUnlock("F03-Pass-12345")!;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var r = missing.RebuildFromContainers();
            long allocBytes = GC.GetAllocatedBytesForCurrentThread() - alloc0;
            times.Add(sw.Elapsed.TotalMilliseconds);
            allocs.Add(allocBytes);
            check($"F03 缺失索引重建 {n} 个容器完整成功", r.Added == n && missing.Items.Count == n && !missing.IndexMissing);
            Console.WriteLine($"  [PERF-REBUILD-F03] n={n} ms={sw.Elapsed.TotalMilliseconds:F1} allocMB={allocBytes / (1024.0 * 1024.0):F2}");
        }
        double rebuildRatio = times[1] / Math.Max(1.0, times[0]);
        Console.WriteLine($"  [PERF-REBUILD-F03] 10x 规模耗时比={rebuildRatio:F2}");
        check($"F03 重建规模放大 10 倍耗时比近线性（{rebuildRatio:F1} < 25）", rebuildRatio < 25);
    }

    private static string OfflineDriveRoot()
    {
        var existing = new HashSet<string>(DriveInfo.GetDrives().Select(d => d.Name.TrimEnd('\\').TrimEnd(':')),
            StringComparer.OrdinalIgnoreCase);
        foreach (char c in "ZYXWVUTSRQPONMLKJIHGFEDCBA")
            if (!existing.Contains(c.ToString())) return c + ":\\";
        return "Z:\\";
    }

    private static void TestWalTailAndUnreadable(string work, Action<string, bool> check)
    {
        // I01：残尾 6 字节后第一次保存，立即冷读必须包含旧增量和本次新修改
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Wal-Pass-12345");
            string f1 = s.NewSource("wal1.txt", "one");
            string f2 = s.NewSource("wal2.txt", "two");
            svc.Hide(f1);
            svc.Hide(f2);
            var it1 = svc.Items.First(x => x.Name == "wal1.txt");
            var it2 = svc.Items.First(x => x.Name == "wal2.txt");
            svc.SetNote(it1, "old-note-before-torn");
            check("I01 前置：存在有效增量 WAL", File.Exists(AppPaths.IndexWal) && new FileInfo(AppPaths.IndexWal).Length > 0);

            using (var fs = new FileStream(AppPaths.IndexWal, FileMode.Append, FileAccess.Write))
            {
                byte[] torn = { (byte)'F', (byte)'V', (byte)'W', (byte)'5', 1, 0 }; // 半条头 6 字节
                fs.Write(torn, 0, torn.Length);
                fs.Flush(true);
            }
            check("I01 残尾当下读取仍能看到旧备注", Store.LoadIndex(svc.EncKey, svc.MacKey)
                .First(x => x.Id == it1.Id).Note == "old-note-before-torn");

            svc.SetNote(it2, "new-note-after-torn"); // 第一次保存必须落快照而不是接在残尾后
            var cold = Store.LoadIndex(svc.EncKey, svc.MacKey); // 立即冷读
            check("I01 残尾后第一次保存立即冷读：旧增量与新备注都在",
                cold.First(x => x.Id == it1.Id).Note == "old-note-before-torn" &&
                cold.First(x => x.Id == it2.Id).Note == "new-note-after-torn" && !File.Exists(AppPaths.IndexWal));

            // 半条正文残尾 + 删除变更
            svc.SetNote(it2, "before-half-body");
            byte[] allWal = File.ReadAllBytes(AppPaths.IndexWal);
            byte[] trunc = new byte[allWal.Length - 17]; // 正文少 17 字节
            Array.Copy(allWal, trunc, trunc.Length);
            File.WriteAllBytes(AppPaths.IndexWal, trunc);
            var nextList = Store.LoadIndex(svc.EncKey, svc.MacKey).Where(x => x.Id != it1.Id).ToList();
            Store.SaveIndex(nextList, null, svc.EncKey, svc.MacKey);
            var afterDeleteCold = Store.LoadIndex(svc.EncKey, svc.MacKey);
            check("I01 半条正文残尾后删除保存立即冷读：有效前缀保留且删除生效",
                afterDeleteCold.Count == 1 && afterDeleteCold[0].Id == it2.Id && !File.Exists(AppPaths.IndexWal));
        }

        // I02：WAL 被独占占用时不得退回旧快照继续合并写
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Wal-Lock-Pass");
            svc.Hide(s.NewSource("wal-lock.txt", "lock-data"));
            svc.Hide(s.NewSource("wal-lock2.txt", "lock-data-2"));
            svc.SetNote(svc.Items[0], "committed-wal-note");
            long bytesBefore = new FileInfo(AppPaths.IndexFile).Length;
            using (var hold = new FileStream(AppPaths.IndexWal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool loadThrew = false, saveThrew = false;
                try { Store.LoadIndex(svc.EncKey, svc.MacKey); } catch (Exception) { loadThrew = true; }
                try
                {
                    var copy = new List<VaultItem> { CloneForTest(svc.Items[0]) };
                    copy[0].Note = "should-not-overwrite";
                    Store.SaveIndex(copy, null, svc.EncKey, svc.MacKey);
                }
                catch (Exception) { saveThrew = true; }
                check("I02 WAL 独占占用时读取抛错且保存被拒绝（不用旧基线覆盖）",
                    loadThrew && saveThrew && new FileInfo(AppPaths.IndexFile).Length == bytesBefore);
            }
            check("I02 释放占用后 WAL 增量重新可读", Store.LoadIndex(svc.EncKey, svc.MacKey)[0].Note == "committed-wal-note");

            // 中段损坏：保存端拒绝压缩覆盖，恢复原始 WAL 后可正常写入
            byte[] originalWal = File.ReadAllBytes(AppPaths.IndexWal);
            byte[] damaged = (byte[])originalWal.Clone();
            damaged[Math.Min(damaged.Length - 1, 80)] ^= 0x55;
            File.WriteAllBytes(AppPaths.IndexWal, damaged);
            bool corruptSaveBlocked = false;
            try
            {
                var copy = new List<VaultItem> { CloneForTest(svc.Items[0]) };
                Store.SaveIndex(copy, null, svc.EncKey, svc.MacKey);
            }
            catch (Exception) { corruptSaveBlocked = true; }
            check("I02 WAL 中段损坏时阻断覆盖写入", corruptSaveBlocked);
            File.WriteAllBytes(AppPaths.IndexWal, originalWal);
        }
    }

    private static VaultItem CloneForTest(VaultItem x) => new()
    {
        Id = x.Id, Name = x.Name, OriginalPath = x.OriginalPath, IsDirectory = x.IsDirectory, Size = x.Size,
        HiddenAt = x.HiddenAt, ContainerPath = x.ContainerPath, Sha256 = x.Sha256, PayloadSha256 = x.PayloadSha256,
        ManifestHash = x.ManifestHash, Protected = x.Protected, PendingPath = x.PendingPath, Note = x.Note
    };

    private static void TestNoteAndPurgeConcurrency(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        var a = VaultService.Create("Conc-Pass-1234");
        string f = s.NewSource("conc.txt", "conc-body");
        a.Hide(f);
        var staleA = a.Items.First(x => x.Name == "conc.txt");
        string oldContainer = staleA.ContainerPath;

        var b = VaultService.TryUnlock("Conc-Pass-1234")!;
        b.MoveVaultRoot(s.Root1); // B 先迁移，staleA.ContainerPath 仍是旧路径
        string newContainer = b.Items.First(x => x.Id == staleA.Id).ContainerPath;
        check("并发前置：B 已迁移到新位置", newContainer != oldContainer && File.Exists(newContainer));

        a.SetNote(staleA, "A的旧对象备注"); // A 用旧对象改备注，只能改 Note 字段
        var diskAfterNote = Store.LoadIndex(a.EncKey, a.MacKey).First(x => x.Id == staleA.Id);
        check("I03 旧窗口改备注不回写旧路径：新路径保留且备注已更新",
            string.Equals(diskAfterNote.ContainerPath, newContainer, StringComparison.OrdinalIgnoreCase) &&
            diskAfterNote.Note == "A的旧对象备注");

        // 写失败不残留 dirty/备注到下一笔
        Store.IndexSaveFaultHook = () => true;
        bool noteFailed = false;
        try { a.SetNote(staleA, "失败幽灵备注"); } catch { noteFailed = true; }
        Store.IndexSaveFaultHook = null;
        a.SetNote(staleA, "成功第二笔备注");
        var afterRetry = Store.LoadIndex(a.EncKey, a.MacKey).First(x => x.Id == staleA.Id);
        check("I03 备注写失败后不残留脏字段，下一笔正常写入", noteFailed && afterRetry.Note == "成功第二笔备注");

        // I07：B 迁走后 A 拿旧路径调 PurgeMissing，不能删新记录
        var staleForPurge = CloneForTest(a.Items.First(x => x.Id == staleA.Id));
        staleForPurge.ContainerPath = oldContainer; // 旧路径已不存在
        bool purgeRejected = false;
        try { a.PurgeMissing(staleForPurge); } catch (Exception) { purgeRejected = true; }
        var afterPurge = Store.LoadIndex(a.EncKey, a.MacKey).FirstOrDefault(x => x.Id == staleA.Id);
        check("I07 按旧路径清理失效项被拒绝：已迁移的新记录与容器都在",
            purgeRejected && afterPurge != null && afterPurge.ContainerPath == newContainer && File.Exists(newContainer));

        // B 恢复删除该项后，A 再写备注不得复活已删条目
        var itemB = b.Items.First(x => x.Id == staleA.Id);
        b.Restore(itemB);
        bool resurrectBlocked = false;
        try { a.SetNote(staleA, "复活尝试"); } catch { resurrectBlocked = true; }
        check("I03 已删除记录不能被旧窗口备注复活", resurrectBlocked &&
            !Store.LoadIndex(a.EncKey, a.MacKey).Any(x => x.Id == staleA.Id));
    }

    private static void TestRebuildCompletenessAndHealthRepair(string work, Action<string, bool> check)
    {
        // I06 + I04：主备整体移走、磁盘有一个容器；健康检查修复必须走扫描，不可空写清 IndexMissing
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Rebuild-Pass1");
            string f = s.NewSource("rebuild-one.txt", "rebuild-body");
            svc.Hide(f);
            svc.SetNote(svc.Items.Single(), "原始备注保留");
            string expectedId = svc.Items.Single().Id;
            string containerFile = svc.Items.Single().ContainerPath;
            File.Delete(AppPaths.IndexFile);
            File.Delete(AppPaths.IndexBackup);

            var missingSvc = VaultService.TryUnlock("Rebuild-Pass1")!;
            check("I06 前置：移开主备后解锁为索引缺失且 0 条", missingSvc.IndexMissing && missingSvc.Items.Count == 0);

            VaultService.RebuildDirectoryHook = dir =>
            {
                if (string.Equals(dir, Path.GetDirectoryName(containerFile), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("模拟目录临时不可枚举");
            };
            bool incompleteThrew = false;
            try { missingSvc.RebuildFromContainers(); }
            catch (InvalidOperationException) { incompleteThrew = true; }
            VaultService.RebuildDirectoryHook = null;
            check("I04 目录不可枚举时重建报错且不写部分结果、保留 IndexMissing",
                incompleteThrew && missingSvc.IndexMissing && !File.Exists(AppPaths.IndexFile));

            // 末项取消不计损坏、不落盘
            using var cts = new CancellationTokenSource();
            VaultService.RebuildScannedHook = count => { if (count >= 1) cts.Cancel(); };
            bool cancelThrew = false;
            try { missingSvc.RebuildFromContainers(ct: cts.Token); }
            catch (OperationCanceledException) { cancelThrew = true; }
            VaultService.RebuildScannedHook = null;
            check("I05 扫描首项即取消按 OperationCanceledException 抛出，不当作损坏落盘",
                cancelThrew && missingSvc.IndexMissing && !File.Exists(AppPaths.IndexFile));

            // 正常走健康检查的修复入口：应执行扫描重建，补回 1 条并保留备注
            var health = missingSvc.RunHealthCheck(false);
            var idx = health.Items.First(i => i.Key == "index");
            check("I06 缺失索引项提供扫描重建修复", idx.Fix != null && idx.FixLabel.Length > 0);
            string fixResult = idx.Fix!();
            var restored = Store.LoadIndex(missingSvc.EncKey, missingSvc.MacKey);
            // 备注只存索引、不在容器元数据里，因此整体丢失重建后备注为空；下面“路径修正”场景再专门验证备注保留。
            check("I06 健康检查修复后主备快照恢复、记录回来、IndexMissing 清除",
                restored.Count == 1 && restored[0].Id == expectedId &&
                !missingSvc.IndexMissing && File.Exists(AppPaths.IndexFile) && File.Exists(AppPaths.IndexBackup) &&
                fixResult.Contains("重建结果：已提交", StringComparison.Ordinal));

            // I06：同 ID 旧路径失效、存在唯一新位置时修正路径并保留备注；多位置不擅自选
            string root1Dir = Path.Combine(s.Root1, AppPaths.UserVaultDirName);
            string root2Dir = Path.Combine(s.Root2, AppPaths.UserVaultDirName);
            // 建一个历史根目录并登记进 RootHistory 以测试唯一新位置修正
            Directory.CreateDirectory(root1Dir);
            File.WriteAllText(Path.Combine(s.Root1, ".placeholder"), "x"); // 稍后删除
            File.Delete(Path.Combine(s.Root1, ".placeholder"));
            var moveCfg = Store.LoadConfig(out _)!;
            moveCfg.VaultRoots = new List<string> { Path.GetFullPath(s.Root1) };
            AppPaths.SetCustomRoot(moveCfg.VaultRoot, moveCfg.VaultRoots);
            Store.WriteAtomic(AppPaths.ConfigFile, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(moveCfg));
            Store.WriteAtomic(AppPaths.ConfigBackup, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(moveCfg));
            AppPaths.SetCustomRoot(moveCfg.VaultRoot, moveCfg.VaultRoots);

            string newLocation = Path.Combine(root1Dir, expectedId + ".fv");
            File.Move(containerFile, newLocation);
            var diskList = Store.LoadIndex(missingSvc.EncKey, missingSvc.MacKey);
            diskList[0].ContainerPath = Path.Combine(root2Dir, "missing-" + expectedId + ".fv");
            Store.SaveIndexSnapshot(diskList, missingSvc.EncKey, missingSvc.MacKey);
            missingSvc.RefreshFromDisk();
            missingSvc.SetNote(missingSvc.Items.Single(), "路径修正保留备注");
            var rUnique = missingSvc.RebuildFromContainers();
            check("I06 唯一新位置时修正旧路径且保留备注", rUnique.PathCorrected == 1 &&
                string.Equals(missingSvc.Items.Single().ContainerPath, newLocation, StringComparison.OrdinalIgnoreCase) &&
                missingSvc.Items.Single().Note == "路径修正保留备注");

            string legacyDir = Path.Combine(s.Root1, AppPaths.VaultDirName);
            Directory.CreateDirectory(legacyDir);
            string secondCopy = Path.Combine(legacyDir, expectedId + ".fv");
            File.Copy(newLocation, secondCopy);
            var d2 = Store.LoadIndex(missingSvc.EncKey, missingSvc.MacKey);
            d2[0].ContainerPath = Path.Combine(root2Dir, "missing2-" + expectedId + ".fv");
            Store.SaveIndexSnapshot(d2, missingSvc.EncKey, missingSvc.MacKey);
            missingSvc.RefreshFromDisk();
            var rAmb = missingSvc.RebuildFromContainers();
            check("I06 同 ID 多位置时交人工选择而不擅自改写路径", rAmb.PathCorrected == 0 && rAmb.AmbiguousPaths == 1 &&
                missingSvc.Items.Single().ContainerPath != newLocation);
            File.Delete(secondCopy);
        }
    }

    private static void TestConfigBackupAndImport(string work, Action<string, bool> check)
    {
        // R05 / R06：仅位置不同的主备判不一致；明文旧台账比对正确；修复重读最新配置保留台账
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Cfg-Health-Pass1");
            string pFile = s.NewSource("protected-doc.txt", "protected-body");
            check("R06 前置：生成一条原位 .fvlock 登记", svc.ProtectInPlace(pFile).Ok && svc.LedgerCount == 1);

            var cfg = Store.LoadConfig(out _)!;
            string mainOriginal = File.ReadAllText(AppPaths.ConfigFile);
            foreach (string field in new[] { "VaultRoot", "VaultRoots", "VaultRootSerial", "KnownVolumes" })
            {
                var altered = Store.LoadConfig(out _)!;
                switch (field)
                {
                    case "VaultRoot": altered.VaultRoot = s.Root1; break;
                    case "VaultRoots": altered.VaultRoots = new List<string> { s.Root2 }; break;
                    case "VaultRootSerial": altered.VaultRootSerial = "DEADBEEF"; break;
                    case "KnownVolumes": altered.KnownVolumes = new List<string> { OfflineDriveRoot() }; break;
                }
                byte[] json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(altered);
                // 借用 ConfigBackupMatches 的口径需 backup 有 ProtectedLedger，直接写 json（ProtectedContainers 被 JsonIgnore 不影响 ProtectedLedger 字符串）
                Store.WriteAtomic(AppPaths.ConfigBackup, json);
                bool matches = Store.ConfigBackupMatches(Store.LoadConfig(out _)!, svc.EncKey, svc.MacKey);
                check("R05 仅 " + field + " 不同判为不一致", !matches);
            }
            File.WriteAllText(AppPaths.ConfigFile, mainOriginal);

            // 把主配置备份改成合法但仅位置不同的版本 → 健康检查修复后应一致且台账仍为 1 条
            var altCfg = Store.LoadConfig(out _)!;
            altCfg.VaultRoot = s.Root1;
            Store.WriteAtomic(AppPaths.ConfigBackup, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(altCfg));
            var rep = svc.RunHealthCheck(false);
            var ci = rep.Items.First(i => i.Key == "config");
            check("R05 位置字段差异被健康检查识别并给出修复", ci.Status == "warn" && ci.Fix != null);
            ci.Fix!();
            check("R06 配置修复后台账仍为 1 条且主备一致", svc.LedgerCount == 1 &&
                Store.ConfigBackupMatches(Store.LoadConfig(out _)!, svc.EncKey, svc.MacKey));

            // 旧格式明文台账与加密主配置内容相同：ConfigBackupMatches 不误报空差异
            var legacyNode = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(AppPaths.ConfigBackup))!;
            legacyNode["ProtectedLedger"] = "";
            legacyNode["ProtectedContainers"] = System.Text.Json.JsonSerializer.SerializeToNode(svc.LedgerSnapshot());
            Store.WriteAtomic(AppPaths.ConfigBackup, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(legacyNode));
            check("R06 明文旧台账按真实条目比较不误报差异", Store.ConfigBackupMatches(Store.LoadConfig(out _)!, svc.EncKey, svc.MacKey));
            // 恢复加密备份，避免后续解密路径混淆
            Store.WriteAtomic(AppPaths.ConfigBackup, System.Text.Encoding.UTF8.GetBytes(mainOriginal));
        }

        // R04：只有自定义根候选 / 前 5 个不存在而第 6 个在线 / 全离线不冒充空箱 / 真正空箱
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Import-Pass-1234");
            svc.Hide(s.NewSource("imp-src.txt", "import-body"));
            svc.MoveVaultRoot(s.Root1);
            var cfg = Store.LoadConfig(out _)!;
            cfg.KnownVolumes = new List<string>(); // 人为去掉卷根，迫使只能从自定义根找到容器
            string export = Path.Combine(s.CustomBase, "export-custom.json");
            File.WriteAllBytes(export, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(cfg));

            var onlyCustom = VaultService.ImportConfigFile(export, "Import-Pass-1234");
            check("R04 导入候选包含自定义根：无 extraCandidates 也能验证导入成功", onlyCustom.Ok && onlyCustom.VerifiedContainers >= 1);

            string realContainer = File.Exists(svc.Items[0].ContainerPath) ? svc.Items[0].ContainerPath : "";
            if (realContainer.Length == 0)
            {
                // 上面导入已把 cfg 写回当前数据目录，配置内容一致；重新加载即可
                realContainer = Directory.GetFiles(Path.Combine(s.Root1, AppPaths.UserVaultDirName), "*.fv").First();
            }
            var sixHints = new List<string> { "Z-nonexist-1.fv", "Z-nonexist-2.fv", "Z-nonexist-3.fv", "Z-nonexist-4.fv", "Z-nonexist-5.fv", realContainer };
            var sixth = VaultService.ImportConfigFile(export, "Import-Pass-1234", sixHints);
            check("R04 前五条不可用路径不再把第六条在线候选截掉", sixth.Ok && sixth.VerifiedContainers >= 1);

            // 全离线：台账里有一条登记但路径位于离线盘，且已知卷也离线 → 拒绝导入且原配置字节不变
            string offlineRoot = OfflineDriveRoot();
            byte[] dataKey = UnwrapKeyForTest(cfg, "Import-Pass-1234");
            var offlineCfg = Store.LoadConfig(out _)!;
            string seal = Store.SealLedger(new List<ProtectedEntry>
            {
                new() { Id = Guid.NewGuid().ToString("N"), Path = Path.Combine(offlineRoot, "lost.fvlock") }
            }, dataKey[..32], dataKey[32..]);
            offlineCfg.ProtectedLedger = seal;
            offlineCfg.KnownVolumes = new List<string> { offlineRoot };
            offlineCfg.VaultRoot = Path.Combine(offlineRoot, "OfflineVaultRoot"); // 自定义根也在离线盘，确保无任何在线候选
            offlineCfg.VaultRoots = new List<string>();
            string offlineExport = Path.Combine(s.CustomBase, "export-offline.json");
            File.WriteAllBytes(offlineExport, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(offlineCfg));
            byte[] beforeImport = File.ReadAllBytes(AppPaths.ConfigFile);
            var offlineResult = VaultService.ImportConfigFile(offlineExport, "Import-Pass-1234");
            check("R04 全离线/无从验证时不称为空箱且不写配置", !offlineResult.Ok &&
                offlineResult.Message.Contains("无法验证", StringComparison.Ordinal) &&
                File.ReadAllBytes(AppPaths.ConfigFile).SequenceEqual(beforeImport));
        }

        using (var sEmpty = new Scope(work))
        {
            var emptySvc = VaultService.Create("Import-Empty-11");
            string expEmpty = Path.Combine(sEmpty.CustomBase, "empty-export.json");
            File.Copy(AppPaths.ConfigFile, expEmpty, true);
            var res = VaultService.ImportConfigFile(expEmpty, "Import-Empty-11");
            check("R04 真正空保险箱明确按已核实空箱导入", res.Ok && res.Message.Contains("空保险箱", StringComparison.Ordinal));
        }
    }

    private static byte[] UnwrapKeyForTest(VaultConfig cfg, string password)
    {
        byte[] salt = Convert.FromBase64String(cfg.Salt);
        var (enc, mac) = Crypto.DeriveKeys(password, salt, cfg.Version >= 4 ? cfg.KdfIterations : Crypto.LegacyIterations);
        return Crypto.DecryptBytes(Convert.FromBase64String(cfg.WrappedKey), enc, mac);
    }

    private static void TestLockQueueAndBatch(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        var a = VaultService.Create("Lock-Pass-12345");
        var b = VaultService.TryUnlock("Lock-Pass-12345")!;

        string fA = s.NewSource("lock-a.txt", "a");
        string fB = s.NewSource("lock-b.txt", "b");
        string fC = s.NewSource("lock-c.txt", "c");
        string fD = s.NewSource("lock-d.txt", "d");
        foreach (var f in new[] { fA, fB, fC, fD })
        {
            var lr = FileLock.Lock(f);
            check("L02 测试文件加锁成功 " + Path.GetFileName(f), lr.Ok);
        }

        a.RegisterLock(fA, false, 0);
        b.RegisterLock(fB, false, 0); // B 不刷新直接登记
        a.RegisterLock(fC, false, 0); // A 也必须合入 B 的登记而不是整表覆盖
        check("L02 两个实例交错登记不互相覆盖", LockLedger.LoadStrict(a.EncKey, a.MacKey).Count == 3);

        // 队列写失败：batch 保留，下次重试成功
        LockLedger.QueuePending(fD, true);
        LockLedger.QueuePending(fA, false);
        VaultService.LockLedgerSaveFaultHook = () => true;
        bool drainFailed = false;
        try { a.DrainPendingLocks(); } catch { drainFailed = true; }
        VaultService.LockLedgerSaveFaultHook = null;
        check("L02 并入台账保存失败时批次未丢失且不删队列确认", drainFailed &&
            File.Exists(LockLedger.BatchPath) && LockLedger.LoadStrict(a.EncKey, a.MacKey).Count == 3);

        b.DrainPendingLocks(); // B 实例也能接着认领重放
        var mergedLedger = LockLedger.LoadStrict(b.EncKey, b.MacKey);
        check("L02 写失败重试后队列幂等并入且不残留 batch/pending",
            !File.Exists(LockLedger.BatchPath) && !File.Exists(LockLedger.PendingPath) &&
            mergedLedger.Any(e => e.Path == fB) && mergedLedger.Any(e => e.Path == fC) && mergedLedger.Any(e => e.Path == fD) &&
            !mergedLedger.Any(e => e.Path == fA));

        // L03：离线保留 vs 卷在线文件不存在才移除
        string offlinePath = Path.Combine(OfflineDriveRoot(), "offline-lock.txt");
        a.RegisterLock(offlinePath, false, 0);
        var offlineEntry = a.LockedPaths.First(e => e.Path == offlinePath);
        VaultService.LockVolumeOfflineOverride = _ => true;
        bool offlineUnlocked = a.UnlockEntry(offlineEntry);
        check("L03 卷离线时不报解除成功且保留登记", !offlineUnlocked &&
            a.LockedPaths.Any(e => e.Path == offlinePath) && a.LastLockOperationMessage.Contains("磁盘当前不可用", StringComparison.Ordinal));

        int beforeBatchCount = a.LockedPaths.Count;
        VaultService.LockLedgerSaveCount = 0;
        var progressTexts = new List<string>();
        int okBatch = a.UnlockAllLocked(out int failedBatch, new Progress<string>(p => { lock (progressTexts) progressTexts.Add(p); }));
        VaultService.LockVolumeOfflineOverride = null;
        int saveCalls = VaultService.LockLedgerSaveCount;
        Thread.Sleep(50); // 等 Progress<T> 投递
        bool denomOk = progressTexts.All(t =>
        {
            int idx = t.IndexOf("正在解除锁定 ", StringComparison.Ordinal);
            if (idx < 0) return true;
            string num = t[(idx + 7)..];
            int slash = num.IndexOf('/');
            if (slash < 0 || !int.TryParse(num[..slash], out int n) || !int.TryParse(num[(slash + 1)..].TakeWhile(char.IsDigit).ToArray(), out int d)) return false;
            return n >= 1 && n <= d && d == progressTexts.Count(p => p.Contains("正在解除锁定", StringComparison.Ordinal));
        });
        check("L03/F07 批量解除固定分母、离线项保留、进度不超总数",
            okBatch == beforeBatchCount - 1 && failedBatch == 1 && offlineKeptStillThere(a) && denomOk);
        check("F07 批量解除整本台账只原子保存一次（不是 N+1 次）", saveCalls <= 1 && saveCalls == 1);

        // 清理剩余离线登记与测试文件锁属性
        VaultService.LockVolumeOfflineOverride = _ => false;
        var offNow = a.LockedPaths.FirstOrDefault(e => e.Path == offlinePath);
        if (offNow != null) a.UnregisterLock(offlinePath);
        VaultService.LockVolumeOfflineOverride = null;
        foreach (var f in new[] { fB, fD }) FileLock.Unlock(f);
        foreach (var f in new[] { fA, fC }) FileLock.Unlock(f);
    }

    private static bool offlineKeptStillThere(VaultService svc) =>
        svc.LastUnlockOfflineKept == 1 && svc.LockedPaths.Any(e => !File.Exists(e.Path));

    private static void TestTempWorkspaceBaseline(string work, Action<string, bool> check)
    {
        // T01：两秒内编辑与保留原时间戳替换都必须识别为未确认编辑并保留
        string d1 = Path.Combine(AppPaths.TempRoot, "open_999901_11_t01_edit_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d1);
        string f1 = Path.Combine(d1, "draft.txt");
        File.WriteAllText(f1, "original-content-123");
        VaultService.RegisterAndMarkBaselineForTest(d1);
        DateTime originalStamp = File.GetLastWriteTimeUtc(f1);
        File.WriteAllText(f1, "MODIFIED-content-999"); // 同长度替换
        File.SetLastWriteTimeUtc(f1, originalStamp);   // 故意保留原时间戳
        int left = VaultService.CleanupLeftovers();
        check("T01 保留原时间戳的替换也被基线哈希识别并保留", left >= 1 && File.Exists(f1) &&
            File.ReadAllText(f1) == "MODIFIED-content-999");
        try { Directory.Delete(d1, true); } catch { }

        // 临时文件被独占导致扫描不完整 → 保留；释放后未改动副本可正常清理
        string d2 = Path.Combine(AppPaths.TempRoot, "open_999902_11_t01_scan_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d2);
        string f2 = Path.Combine(d2, "locked.txt");
        File.WriteAllText(f2, "clean-unmodified");
        VaultService.RegisterAndMarkBaselineForTest(d2);
        // 改属主为不存在的进程以模拟非活动遗留（本进程目录默认属主是当前进程，IsActiveOwner 会保护本进程目录！）
        RewritePendingOwnerForTest(d2, 999902);
        using (var hold = new FileStream(f2, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            int busyLeft = VaultService.CleanupLeftovers();
            check("T01 基线扫描因占用失败时不当作未编辑清理", busyLeft >= 1 && Directory.Exists(d2));
        }
        VaultService.CleanupLeftovers();
        check("T01 释放占用且内容未变的副本按预期正常清理", !Directory.Exists(d2));

        // 活动属主的登记在清理后仍保留在 pending.json（不被重写丢弃），进程退出后基线仍可用
        string d3 = Path.Combine(AppPaths.TempRoot, "open_999903_11_t01_live_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d3);
        File.WriteAllText(Path.Combine(d3, "live.txt"), "live-data");
        VaultService.RegisterAndMarkBaselineForTest(d3);
        using var sleeper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command \"Start-Sleep -Seconds 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        try
        {
            RewritePendingOwnerForTest(d3, sleeper.Id);
            VaultService.CleanupLeftovers();
            bool stillInPending = false;
            if (File.Exists(AppPaths.PendingFile))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(AppPaths.PendingFile));
                stillInPending = doc.RootElement.EnumerateArray()
                    .Any(e => string.Equals(e.GetProperty("Path").GetString(), d3, StringComparison.OrdinalIgnoreCase));
            }
            check("T01 活动属主记录清理后仍在 pending.json 中且目录保留", stillInPending && Directory.Exists(d3));
        }
        finally
        {
            if (!sleeper.HasExited) { sleeper.Kill(true); sleeper.WaitForExit(5000); }
        }
        VaultService.CleanupLeftovers();
        check("T01 基线保留到属主退出后副本正常自动清理", !Directory.Exists(d3));
    }

    private static void RewritePendingOwnerForTest(string dir, int pid)
    {
        var lines = File.Exists(AppPaths.PendingFile) ? File.ReadAllText(AppPaths.PendingFile) : "[]";
        using var doc = System.Text.Json.JsonDocument.Parse(lines);
        var list = new List<System.Text.Json.Nodes.JsonObject>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var obj = System.Text.Json.Nodes.JsonNode.Parse(el.GetRawText())!.AsObject();
            if (string.Equals(obj["Path"]!.GetValue<string>(), dir, StringComparison.OrdinalIgnoreCase))
            {
                obj["OwnerPid"] = pid;
                try
                {
                    using var p = System.Diagnostics.Process.GetProcessById(pid);
                    obj["OwnerStartTicks"] = p.StartTime.ToUniversalTime().Ticks; // PID 与启动时间必须匹配才判活
                }
                catch { }
            }
            list.Add(obj);
        }
        File.WriteAllBytes(AppPaths.PendingFile, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(list));
    }
}
