using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FolderVault.Tests;

/// <summary>
/// 2026-12-24 第二轮审查（REVIEW_2.16.1 / PERF_2.16.1）核心回归测试。
/// 全部在临时数据目录、测试保险箱目录与仓库 .screenshots 隔离根中运行，不触碰真实保险箱。
/// </summary>
internal static class Round2RegressionTests
{
    public static void Run(string work, Action<string, bool> check)
    {
        Console.WriteLine("== 第二轮整改回归：Q02–Q05 + Q13–Q15 + Q17–Q20 + P-A ==");
        TestQ02Q03Q04MoveCleanupAndWarnings(work, check);
        TestQ17MoveEventBatchIsolation(work, check);
        TestQ05Q06Q07RebuildCompleteness(work, check);
        TestQ16KnownDirectoryProbe(work, check);
        TestQ13RotationInterruptionGuards(work, check);
        TestQ14Q15ConfigImportEvidenceAndRollback(work, check);
        TestQ08Q09LockAndRefreshSnapshots(work, check);
        TestQ18Q19TempWorkspaceResultsAndMerge(work, check);
        TestQ20UninstallPendingOperations(work, check);
        TestPACancelResponsiveness(work, check);
        TestPECleanupOutsideGlobalLock(work, check);
    }

    private static void TestPECleanupOutsideGlobalLock(string work, Action<string, bool> check)
    {
        using (var s = new Scope(work))
        {
            VaultService.Create("PE-Cleanup-Pass1");
            Directory.CreateDirectory(AppPaths.TempRoot);
            string dSmall = Path.Combine(AppPaths.TempRoot, "open_pe_small_" + Guid.NewGuid().ToString("N")[..6]);
            string dLarge = Path.Combine(AppPaths.TempRoot, "open_pe_large_" + Guid.NewGuid().ToString("N")[..6]);
            string dKept = Path.Combine(AppPaths.TempRoot, "open_pe_kept_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(dSmall);
            for (int i = 0; i < 300; i++) File.WriteAllBytes(Path.Combine(dSmall, "f" + i + ".bin"), new byte[512]);
            Directory.CreateDirectory(dLarge);
            File.WriteAllBytes(Path.Combine(dLarge, "big.bin"), new byte[3 * 1024 * 1024]);
            Directory.CreateDirectory(dKept);
            File.WriteAllText(Path.Combine(dKept, "keep.txt"), "pe-keep");
            VaultService.RegisterAndMarkBaselineForTest(dSmall);
            VaultService.RegisterAndMarkBaselineForTest(dLarge);
            VaultService.RegisterAndMarkBaselineForTest(dKept);
            VaultService.KeepOpenDirsDetailed(new[] { dKept });

            // 另一实例持有全局操作锁 1.2 秒：清理只短暂用 IndexLock，不得等待全局锁
            var acquired = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var holder = Task.Run(() =>
            {
                try
                {
                    Store.WithGlobalLock(TimeSpan.FromSeconds(5), () =>
                    {
                        acquired.Set();
                        release.Wait(3000);
                    });
                }
                catch { acquired.Set(); }
            });
            acquired.Wait(3000);
            var messages = new List<string>();
            var sw = Stopwatch.StartNew();
            int failed = VaultService.CleanupLeftovers(new InlineProgress(m => messages.Add(m)));
            sw.Stop();
            release.Set();
            holder.Wait(4000);
            bool noWaitGlobal = failed == 0 && !Directory.Exists(dSmall) && !Directory.Exists(dLarge) &&
                                Directory.Exists(dKept) && sw.ElapsedMilliseconds < 1200 &&
                                messages.Count > 0 && messages[0].Contains("正在检查遗留的临时副本", StringComparison.Ordinal) &&
                                messages.Any(m => m.Contains("正在核对临时副本", StringComparison.Ordinal));
            if (!noWaitGlobal)
                Console.WriteLine($"  [P-E diag] failed={failed} small={(Directory.Exists(dSmall))} large={(Directory.Exists(dLarge))} " +
                                  $"kept={Directory.Exists(dKept)} ms={sw.ElapsedMilliseconds} msgs={string.Join("|", messages)}");
            check("P-E 另一实例持全局锁时清理不等待全局锁、显示分段进度并安全完成", noWaitGlobal);
        }

        using (var s2 = new Scope(work))
        {
            VaultService.Create("PE-Cleanup-Cancel");
            Directory.CreateDirectory(AppPaths.TempRoot);
            var dirs = new List<string>();
            for (int i = 0; i < 3; i++)
            {
                string d = Path.Combine(AppPaths.TempRoot, "open_pe_cancel" + i + "_" + Guid.NewGuid().ToString("N")[..6]);
                Directory.CreateDirectory(d);
                File.WriteAllBytes(Path.Combine(d, "data.bin"), new byte[256 * 1024]);
                VaultService.RegisterAndMarkBaselineForTest(d);
                dirs.Add(d);
            }
            var cts = new CancellationTokenSource();
            bool canceled = false;
            string lastMsg = "";
            int failed = VaultService.CleanupLeftovers(new InlineProgress(m =>
            {
                lastMsg = m;
                if (!canceled && m.Contains("正在核对临时副本", StringComparison.Ordinal))
                {
                    canceled = true;
                    cts.Cancel();
                }
            }), cts.Token);
            check("P-E 取消时保留未处理项与登记，不把剩余临时副本当作已清理",
                canceled && failed > 0 && Directory.Exists(dirs[1]) && Directory.Exists(dirs[2]) &&
                !lastMsg.Contains("完成", StringComparison.Ordinal));
        }
    }

    private sealed class InlineProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;
        public InlineProgress(Action<string> onReport) => _onReport = onReport;
        public void Report(string value) => _onReport(value);
    }

    private sealed class InlineByteProgress : IProgress<ProgressInfo>
    {
        private readonly Action<ProgressInfo> _onReport;
        public InlineByteProgress(Action<ProgressInfo> onReport) => _onReport = onReport;
        public void Report(ProgressInfo value) => _onReport(value);
    }

    private sealed class Scope : IDisposable
    {
        public readonly string DataDir;
        public readonly string VaultHookDir;
        public readonly string CustomBase;
        public readonly string Root1;
        public readonly string Root2;
        private readonly string _oldData;
        private readonly string? _oldVault;
        private readonly string _base;

        public Scope(string work)
        {
            string id = Guid.NewGuid().ToString("N")[..8];
            _base = Path.Combine(work, "round2-scope-" + id);
            DataDir = Path.Combine(_base, "appdata");
            VaultHookDir = Path.Combine(_base, "vault-hook");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(VaultHookDir);

            string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
            CustomBase = Path.Combine(repoRoot, ".screenshots", "_round2-tests", id);
            Root1 = Path.Combine(CustomBase, "custom1");
            Root2 = Path.Combine(CustomBase, "custom2");
            Directory.CreateDirectory(Root1);
            Directory.CreateDirectory(Root2);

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

        public string NewBinarySource(string name, int bytes)
        {
            string dir = Path.Combine(_base, "sources");
            Directory.CreateDirectory(dir);
            string p = Path.Combine(dir, name);
            var rng = new Random(4242);
            byte[] data = new byte[bytes];
            rng.NextBytes(data);
            File.WriteAllBytes(p, data);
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
            VaultService.VaultDirProbeHook = null;
            VaultService.LockVolumeOfflineOverride = null;
            VaultService.LockLedgerSaveFaultHook = null;
            VaultService.ConfigImportFaultHook = null;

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

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static void DeleteIndexFiles()
    {
        foreach (string f in new[] { AppPaths.IndexFile, AppPaths.IndexBackup, AppPaths.IndexWal })
        {
            try { if (File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    private static void WriteOrphanContainer(string destPath, string id, string name, string originalPath, byte[] enc, byte[] mac)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        byte[] payload = Encoding.UTF8.GetBytes("late-orphan-" + id);
        string src = Path.Combine(Path.GetDirectoryName(destPath)!, "._src_" + id);
        File.WriteAllBytes(src, payload);
        try
        {
            using var input = new FileStream(src, FileMode.Open, FileAccess.Read);
            using var output = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write);
            byte[] frame = ContainerMeta.BuildFrame(new ContainerMeta
            {
                Id = id, Name = name, OriginalPath = originalPath, IsDirectory = false,
                Size = payload.Length, HiddenAt = DateTime.Now, OwnerKey = SecurityUtil.CurrentUserKey
            });
            using var writer = Crypto.CreateContainerWriter(output, enc, mac, frame, CancellationToken.None);
            input.CopyTo(writer);
            writer.Finish();
            output.Flush(true);
        }
        finally { try { File.Delete(src); } catch { } }
    }

    // ---------------- Q02 / Q03 / Q04 ----------------
    private static void TestQ02Q03Q04MoveCleanupAndWarnings(string work, Action<string, bool> check)
    {
        // Q02（跨卷已提交）：旧位置重新出现不同内容，不得当成冗余副本删除，保留现场并报告冲突
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q02-Cross-Pass1");
            string src = s.NewSource("q02.txt", "q02-payload");
            svc.Hide(src);
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveForceCrossVolume = true;
            VaultService.MoveFaultHook = (p, _) => { if (p == "after-config-save") throw new MoveSimulatedCrashException(p); };
            bool crashed = false;
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { crashed = true; }
            VaultService.MoveFaultHook = null;
            VaultService.MoveForceCrossVolume = false;

            var plan = MoveJournal.Load(svc.EncKey, svc.MacKey);
            bool planLooksRight = plan != null && plan.Version >= 2 && plan.Items.Count == 1 &&
                plan.Items[0].Operation == "copy" && plan.Items[0].TargetAbsentAtPlan;
            string to = plan?.Items[0].To ?? "";
            byte[] replacement = Encoding.UTF8.GetBytes("user-replaced-different-content");
            if (File.Exists(from)) File.Delete(from);
            File.WriteAllBytes(from, replacement);
            var rec = svc.RecoverAll();
            check("Q02 前置：计划记录 copy + 目标预先不存在且已提交", crashed && planLooksRight && File.Exists(to));
            bool q02Ok = rec.Conflicts >= 1 && File.Exists(from) && File.ReadAllBytes(from).SequenceEqual(replacement) &&
                File.Exists(to) && MoveJournal.Exists &&
                string.Equals(MoveJournal.Load(svc.EncKey, svc.MacKey)?.Phase, MoveJournal.PhaseConflict, StringComparison.Ordinal) &&
                rec.Messages.Any(m => m.Contains("收尾告警", StringComparison.Ordinal));
            if (!q02Ok)
                Console.WriteLine($"  [Q02 diag] conflicts={rec.Conflicts} from={File.Exists(from)} " +
                                  $"bytesEq={(File.Exists(from) && File.ReadAllBytes(from).SequenceEqual(replacement))} to={File.Exists(to)} " +
                                  $"journal={MoveJournal.Exists} phase={MoveJournal.Load(svc.EncKey, svc.MacKey)?.Phase} msgs={string.Join("|", rec.Messages)}");
            check("Q02 跨卷旧路径内容不一致时保留旧文件并报告冲突、计划保留", q02Ok);
            var again = svc.RecoverAll();
            check("Q02 重复恢复幂等：冲突现场与替代文件保持不变",
                File.Exists(from) && File.ReadAllBytes(from).SequenceEqual(replacement) && File.Exists(to) && again.Conflicts >= 1);
        }

        // Q02（同卷改名未提交）：旧位置出现新内容时回退不得覆盖，保留现场
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q02-Same-Pass1");
            string src = s.NewSource("q02-same.txt", "same-payload");
            svc.Hide(src);
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveFaultHook = (p, _) => { if (p == "after-rename-before-save") throw new MoveSimulatedCrashException(p); };
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            byte[] replacement = Encoding.UTF8.GetBytes("reappeared-at-old-name");
            if (!File.Exists(from)) File.WriteAllBytes(from, replacement);
            var rec = svc.RecoverAll();
            check("Q02 同卷改名后旧名重现：回退不覆盖新文件，保留全部现场与计划",
                rec.Conflicts >= 1 && File.Exists(from) && File.ReadAllBytes(from).SequenceEqual(replacement) &&
                MoveJournal.Exists);
        }

        // Q03：复制后提交前取消，同时目标副本被占用 → 不得清除计划或误报已回退；释放后重试可完整回退
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q03-Rollback-11");
            string src = s.NewSource("q03.txt", "q03-payload");
            svc.Hide(src);
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveForceCrossVolume = true;
            var cts = new CancellationTokenSource();
            FileStream? hold = null;
            VaultService.MoveFaultHook = (p, _) =>
            {
                if (p != "before-commit") return;
                var plan = MoveJournal.Load(svc.EncKey, svc.MacKey)!;
                string to = plan.Items[0].To;
                hold = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.None);
                cts.Cancel();
            };
            var res = svc.MoveVaultRoot(s.Root1, null, cts.Token);
            VaultService.MoveFaultHook = null;
            VaultService.MoveForceCrossVolume = false;
            var planAfter = MoveJournal.Load(svc.EncKey, svc.MacKey);
            check("Q03 回退清理受阻时返回警告、保留计划且不误报已回退",
                res.Cancelled && !res.Ok && res.Warnings.Count > 0 && MoveJournal.Exists &&
                planAfter != null && planAfter.Phase == MoveJournal.PhaseConflict && File.Exists(from) && hold != null);
            hold?.Dispose();
            hold = null;
            var rec = svc.RecoverAll();
            check("Q03 解除占用后再次恢复完成回退、计划清除且源容器完好",
                !MoveJournal.Exists && File.Exists(from) && rec.Conflicts == 0);
            svc.RefreshFromDisk();
            var rest = svc.Restore(svc.Items.Single());
            check("Q03 回退后恢复原文内容正确", File.Exists(src) && File.ReadAllText(src) == "q03-payload" && rest != null);
        }

        // Q04：提交后旧副本被占用 → 结果必须携带具体警告；释放后续做清除
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q04-Warnings-1");
            string src = s.NewSource("q04.txt", "q04-payload");
            svc.Hide(src);
            string from = svc.Items.Single().ContainerPath;
            VaultService.MoveForceCrossVolume = true;
            FileStream? hold = null;
            VaultService.MoveFaultHook = (p, _) =>
            {
                if (p != "after-config-save") return;
                hold = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read);
            };
            var res = svc.MoveVaultRoot(s.Root1);
            VaultService.MoveFaultHook = null;
            VaultService.MoveForceCrossVolume = false;
            check("Q04 提交后旧副本清理受阻：返回非空警告并说明原因、计划保留",
                res.Committed && res.Ok && res.Warnings.Count > 0 &&
                res.Warnings.Any(w => w.Contains("旧副本", StringComparison.Ordinal) || w.Contains("占用", StringComparison.Ordinal)) &&
                MoveJournal.Exists && File.Exists(from));
            hold?.Dispose();
            hold = null;
            var rec = svc.RecoverAll();
            check("Q04 释放占用后续做完成清理并清计划", !MoveJournal.Exists && !File.Exists(from) && rec.Conflicts == 0);
            var unlocked = VaultService.TryUnlock("Q04-Warnings-1")!;
            unlocked.Restore(unlocked.Items.Single());
            check("Q04 清理旧副本后新位置容器可完整恢复", File.Exists(src) && File.ReadAllText(src) == "q04-payload");
        }
    }

    // ---------------- Q17 ----------------
    private static void TestQ17MoveEventBatchIsolation(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        var svc = VaultService.Create("Q17-Batch-Pass1");
        string src = s.NewSource("q17.txt", "q17-payload");
        svc.Hide(src);
        // 旧批：第一项已 ready，提交前中断 → move.plan + move.events 都带 BatchId
        VaultService.MoveForceCrossVolume = true;
        VaultService.MoveFaultHook = (p, _) => { if (p == "before-commit") throw new MoveSimulatedCrashException(p); };
        try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
        VaultService.MoveFaultHook = null;
        VaultService.MoveForceCrossVolume = false;
        string oldBatch = MoveJournal.Load(svc.EncKey, svc.MacKey)!.BatchId;
        check("Q17 前置：旧批计划有 BatchId 且事件含 ready", oldBatch.Length > 0 && File.Exists(MoveJournal.EventsPath));

        // 模拟旧批 Clear 只删掉了 move.plan，move.events 因占用残留
        File.Delete(MoveJournal.FilePath);
        var oldTarget = Directory.GetFiles(Path.Combine(s.Root1, AppPaths.UserVaultDirName), "*.fv").FirstOrDefault();
        if (oldTarget != null) File.Delete(oldTarget);

        // 新批：首项前中断（after-intent 在追加任何新事件前）
        VaultService.MoveFaultHook = (p, _) => { if (p == "after-intent") throw new MoveSimulatedCrashException(p); };
        try { svc.MoveVaultRoot(s.Root2); } catch (MoveSimulatedCrashException) { }
        VaultService.MoveFaultHook = null;
        var newPlan = MoveJournal.Load(svc.EncKey, svc.MacKey);
        check("Q17 新批获得不同 BatchId", newPlan != null && newPlan.BatchId.Length > 0 && newPlan.BatchId != oldBatch);

        var effective = MoveJournal.LoadEffective(svc.EncKey, svc.MacKey)!;
        check("Q17 遗留旧批 ready 事件不会污染新批第 0 项", effective.Items.Count == 1 &&
            !effective.Items[0].Done && effective.Items[0].State != "ready");
        var rec = svc.RecoverAll();
        check("Q17 清理旧事件后恢复可正常回退并完成", !MoveJournal.Exists && File.Exists(svc.Items.Single().ContainerPath) && rec.Conflicts == 0);
    }

    // ---------------- Q05 / Q06 / Q07 ----------------
    private static void TestQ05Q06Q07RebuildCompleteness(string work, Action<string, bool> check)
    {
        // Q05：一个容器被占用（瞬时不可读）不得被当作损坏或完整落盘
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q05-Busy-Pass1");
            string f1 = s.NewSource("q05-a.txt", "a-body");
            string f2 = s.NewSource("q05-b.txt", "b-body");
            svc.Hide(f1);
            svc.Hide(f2);
            string busy = svc.Items.Select(x => x.ContainerPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).First();
            DeleteIndexFiles();
            var missing = VaultService.TryUnlock("Q05-Busy-Pass1")!;
            check("Q05 前置：主备删除后索引缺失", missing.IndexMissing && missing.Items.Count == 0);
            bool incomplete = false;
            using (var hold = new FileStream(busy, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                try { missing.RebuildFromContainers(); }
                catch (InvalidOperationException ex) { incomplete = ex.Message.Contains("不完整", StringComparison.Ordinal) || ex.Message.Contains("占用", StringComparison.Ordinal); }
            }
            check("Q05 被占用容器判为暂不可读：重建报不完整且不落盘、不清缺失标记",
                incomplete && missing.IndexMissing && !File.Exists(AppPaths.IndexFile));
            var ok = missing.RebuildFromContainers();
            check("Q05 解除占用后重建补齐全部 2 条并落盘", ok.Persisted && ok.Added == 2 && !missing.IndexMissing && missing.Items.Count == 2);
        }

        // Q06：同 ID 多副本的确定选址与内容不一致阻断
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q06-Dup-Pass1");
            string f1 = s.NewSource("q06.txt", "q06-original");
            svc.Hide(f1);
            svc.MoveVaultRoot(s.Root1);
            var item = svc.Items.Single();
            string preferred = item.ContainerPath;
            string legacyDir = Path.Combine(s.Root1, AppPaths.VaultDirName);
            Directory.CreateDirectory(legacyDir);
            string dupPath = Path.Combine(legacyDir, item.Id + ".fv");
            File.Copy(preferred, dupPath);
            DeleteIndexFiles();
            var missing = VaultService.TryUnlock("Q06-Dup-Pass1")!;
            var r = missing.RebuildFromContainers();
            check("Q06 内容一致的多副本按确定优先级选址并报告重复数",
                r.Persisted && r.Added == 1 && r.ConfirmedDuplicates == 1 && r.AmbiguousPaths == 0 &&
                string.Equals(missing.Items.Single().ContainerPath, preferred, StringComparison.OrdinalIgnoreCase));

            // 换成同 ID 但内容不同的合法容器 → 必须阻断、不落盘
            DeleteIndexFiles();
            File.Delete(dupPath);
            WriteOrphanContainer(dupPath, item.Id, "q06-conflict.txt", f1, svc.EncKey, svc.MacKey);
            var missing2 = VaultService.TryUnlock("Q06-Dup-Pass1")!;
            bool blocked = false; string msg = "";
            try { missing2.RebuildFromContainers(); }
            catch (InvalidOperationException ex) { blocked = true; msg = ex.Message; }
            check("Q06 同 ID 内容不一致副本阻断重建、保留全部文件待人工选择",
                blocked && msg.Contains("不一致", StringComparison.Ordinal) && File.Exists(preferred) && File.Exists(dupPath) &&
                !File.Exists(AppPaths.IndexFile));
        }

        // Q07：旧“索引缺失”实例先采用磁盘新状态；扫描期间被其他实例写入时提交前中止
        using (var s = new Scope(work))
        {
            var creator = VaultService.Create("Q07-Base-Pass1");
            creator.Hide(s.NewSource("q07-a.txt", "q07-a"));
            creator.Hide(s.NewSource("q07-b.txt", "q07-b"));
            DeleteIndexFiles();
            var a = VaultService.TryUnlock("Q07-Base-Pass1")!;
            var b = VaultService.TryUnlock("Q07-Base-Pass1")!;
            check("Q07 前置：两个实例都以索引缺失打开", a.IndexMissing && b.IndexMissing);
            b.RebuildFromContainers();
            b.SetNote(b.Items[0], "persisted-note");
            var rA = a.RebuildFromContainers();
            var diskNote = Store.LoadIndex(a.EncKey, a.MacKey).First(x => x.Id == b.Items[0].Id).Note;
            check("Q07 旧实例重建前采用磁盘最新索引，不覆盖另一实例备注",
                rA.Persisted && rA.Added == 0 && diskNote == "persisted-note" && a.Items.Any(x => x.Note == "persisted-note"));

            // 提交前基线冲突：扫描期间 B 写入新备注 → A 必须中止，B 的备注保留
            bool injected = false;
            VaultService.RebuildScannedHook = n =>
            {
                if (injected || n < 1) return;
                injected = true;
                b.SetNote(b.Items[0], "concurrent-note");
            };
            bool aborted = false; string abortMsg = "";
            try { a.RebuildFromContainers(); }
            catch (InvalidOperationException ex) { aborted = true; abortMsg = ex.Message; }
            VaultService.RebuildScannedHook = null;
            var afterNote = Store.LoadIndex(a.EncKey, a.MacKey).First(x => x.Id == b.Items[0].Id).Note;
            check("Q07 提交前发现磁盘索引被他实例更新时中止且保留新备注",
                injected && aborted && abortMsg.Contains("其他 FolderVault", StringComparison.Ordinal) && afterNote == "concurrent-note");
        }
    }

    // ---------------- Q16 ----------------
    private static void TestQ16KnownDirectoryProbe(string work, Action<string, bool> check)
    {
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q16-Probe-Pass1");
            svc.Hide(s.NewSource("q16-a.txt", "q16-body"));
            svc.MoveVaultRoot(s.Root1);
            DeleteIndexFiles();
            var missing = VaultService.TryUnlock("Q16-Probe-Pass1")!;
            VaultService.VaultDirProbeHook = p =>
                p.StartsWith(s.Root1, StringComparison.OrdinalIgnoreCase)
                    ? VaultService.VaultDirPresence.Indeterminate
                    : (VaultService.VaultDirPresence?)null;

            RebuildResult? incomplete = null; string incMsg = "";
            VaultService.VaultDirProbeHook = p =>
                p.StartsWith(s.Root1, StringComparison.OrdinalIgnoreCase)
                    ? VaultService.VaultDirPresence.Indeterminate
                    : (VaultService.VaultDirPresence?)null;
            try { incomplete = missing.RebuildFromContainers(); }
            catch (InvalidOperationException ex) { incMsg = ex.Message; }
            check("Q16 已知目录暂不可判定：重建判不完整、不落盘、不清缺失标记",
                incomplete == null && incMsg.Contains("不完整", StringComparison.Ordinal) &&
                incMsg.Contains("无法读取", StringComparison.Ordinal) &&
                missing.IndexMissing && !File.Exists(AppPaths.IndexFile));

            // 恢复目录完成重建后，再模拟目录不可判定，验证改密清点被阻断
            VaultService.VaultDirProbeHook = null;
            var ok = missing.RebuildFromContainers();
            check("Q16 目录恢复后可完成重建并补齐记录",
                ok.Persisted && ok.Added == 1 && !ok.Incomplete && missing.Items.Count == 1);
            VaultService.VaultDirProbeHook = p =>
                p.StartsWith(s.Root1, StringComparison.OrdinalIgnoreCase)
                    ? VaultService.VaultDirPresence.Indeterminate
                    : (VaultService.VaultDirPresence?)null;

            bool rotBlocked = false; string rotMsg = "";
            try { missing.ChangePassword("Q16-New-Pass1", null, null); }
            catch (IOException ex) { rotBlocked = true; rotMsg = ex.Message; }
            check("Q16 已知目录暂不可判定：改密被阻断且不切换配置",
                rotBlocked && rotMsg.Contains("无法确认", StringComparison.Ordinal) &&
                !File.Exists(RotationManifest.FilePath));
            VaultService.VaultDirProbeHook = null;
        }
    }

    // ---------------- Q13 ----------------
    private static void TestQ13RotationInterruptionGuards(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        const string oldPw = "Old-Pass-Q13", newPw = "New-Pass-Q13";
        var svc = VaultService.Create(oldPw);
        for (int i = 0; i < 3; i++) svc.Hide(s.NewSource("q13-" + i + ".txt", "q13-body-" + i));
        var oldSession = VaultService.TryUnlock(oldPw)!;
        string oldWrapped = Store.LoadConfig(out _)!.WrappedKey;
        int done = 0;
        var ctsRot = new CancellationTokenSource();
        VaultService.RotationContainerDone = p =>
        {
            done++;
            if (done == 1) ctsRot.Cancel(); // 取消发生在第一份容器已轮换后：全部容器仍在原位，清单未完成
        };
        bool rotFailed = false;
        try { svc.ChangePassword(newPw, null, null, ctsRot.Token); } catch (Exception) { rotFailed = true; }
        VaultService.RotationContainerDone = null;
        check("Q13 前置：改密中途取消，配置未切换且 rotate.json 保留",
            rotFailed && done >= 1 && File.Exists(RotationManifest.FilePath) &&
            Store.LoadConfig(out _)!.WrappedKey == oldWrapped);

        // 旧会话不得继续新增/修改/更新锁台账
        string blockedSrc = s.NewSource("q13-late.txt", "late-body");
        var hideRes = oldSession.Hide(blockedSrc);
        bool lockBlocked = false;
        try { oldSession.RegisterLock(blockedSrc, false, 0); } catch (Exception) { lockBlocked = true; }
        check("Q13 未完成改密期间旧会话新增数据被拒绝且原文仍在",
            !hideRes.Ok && File.Exists(blockedSrc) &&
            !Store.LoadIndex(oldSession.EncKey, oldSession.MacKey).Any(x => x.OriginalPath == blockedSrc));
        check("Q13 未完成改密期间旧会话不得写入锁台账",
            lockBlocked && LockLedger.LoadStrict(oldSession.EncKey, oldSession.MacKey).All(e => e.Path != blockedSrc));

        // 模拟中断期间晚到的新容器（新 ID，未在持久化清单中）
        string lateId = Guid.NewGuid().ToString("N");
        string orphanDir = AppPaths.DefaultVaultDirFor(blockedSrc);
        string orphanPath = Path.Combine(orphanDir, lateId + ".fv");
        WriteOrphanContainer(orphanPath, lateId, "q13-orphan.txt", blockedSrc, oldSession.EncKey, oldSession.MacKey);
        bool resumeBlocked = false; string resumeMsg = "";
        VaultService? badUnlock = null;
        try
        {
            badUnlock = VaultService.TryUnlock(oldPw);
            if (badUnlock == null) resumeBlocked = true;
        }
        catch (Exception ex) { resumeBlocked = true; resumeMsg = ex.Message; }
        bool q13Ok = resumeBlocked && File.Exists(RotationManifest.FilePath) &&
            Store.LoadConfig(out _)!.WrappedKey == oldWrapped &&
            (resumeMsg.Length == 0 || resumeMsg.Contains("新增", StringComparison.Ordinal) || resumeMsg.Contains("清单", StringComparison.Ordinal));
        if (!q13Ok)
            Console.WriteLine($"  [Q13 diag] resumeBlocked={resumeBlocked} unlocked={(badUnlock != null)} msg={resumeMsg} " +
                              $"manifest={File.Exists(RotationManifest.FilePath)} oldWrappedSame={Store.LoadConfig(out _)!.WrappedKey == oldWrapped} " +
                              $"orphanExists={File.Exists(orphanPath)} orphanDir={orphanDir}");
        check("Q13 续做核对发现未纳入清单的新容器时阻止切换配置并保留 rotate.json", q13Ok);

        // 清除晚到容器 → 旧密码启动续做剩余容器并成功
        File.Delete(orphanPath);
        VaultService? resumed = null;
        try { resumed = VaultService.TryUnlock(oldPw); } catch { }
        check("Q13 清除晚到数据后旧密码可完成续做", resumed != null && !File.Exists(RotationManifest.FilePath));
        var withNew = VaultService.TryUnlock(newPw);
        bool allReadable = withNew != null && withNew.Items.All(it => withNew!.VerifyItemIntegrity(it).Ok);
        check("Q13 续做完成后新密码解锁、全部容器完整性校验通过", withNew != null && allReadable && withNew.Items.Count == 3);

        // 配置代际变化后旧会话同样被拒绝
        var staleHide = oldSession.Hide(blockedSrc);
        check("Q13 改密完成后旧会话因配置代际变化被拒绝写入", !staleHide.Ok && File.Exists(blockedSrc));
    }

    // ---------------- Q14 / Q15 ----------------
    private static void TestQ14Q15ConfigImportEvidenceAndRollback(string work, Action<string, bool> check)
    {
        // Q14：额外候选只有不可访问路径时不得进入“确为空保险箱”
        using (var s = new Scope(work))
        {
            const string pw = "Imp-Q14-Pass1";
            VaultService.Create(pw);
            string export = Path.Combine(s.CustomBase, "q14-empty-export.json");
            File.Copy(AppPaths.ConfigFile, export, true);
            string unavailable = Path.Combine(s.Root1, "cannot-access", "missing.fvlock");
            byte[] before = File.ReadAllBytes(AppPaths.ConfigFile);
            var res = VaultService.ImportConfigFile(export, pw, new List<string> { unavailable });
            check("Q14 唯一额外候选不可访问时不宣称空箱、不写配置",
                !res.Ok && res.Message.Contains("无法验证", StringComparison.Ordinal) &&
                File.ReadAllBytes(AppPaths.ConfigFile).SequenceEqual(before));
        }
        using (var s = new Scope(work))
        {
            const string pw = "Imp-Q14-Empty1";
            VaultService.Create(pw);
            string export = Path.Combine(s.CustomBase, "q14-real-empty.json");
            File.Copy(AppPaths.ConfigFile, export, true);
            var res = VaultService.ImportConfigFile(export, pw);
            check("Q14 真正无线索且扫描完整的空保险箱仍可导入", res.Ok && res.Message.Contains("空保险箱", StringComparison.Ordinal));
        }

        // Q15：同秒多次导入备份不覆盖；写失败锁内还原并回读；还原失败明确报告；验证后配置被改写则拒绝
        using (var s = new Scope(work))
        {
            const string pw = "Imp-Q15-Pass1";
            var svc = VaultService.Create(pw);
            svc.Hide(s.NewSource("q15.txt", "q15-body"));
            string export = Path.Combine(s.CustomBase, "q15-export.json");
            File.Copy(AppPaths.ConfigFile, export, true);

            var backups = new List<string>();
            bool allOk = true;
            for (int i = 0; i < 3; i++)
            {
                var okRes = VaultService.ImportConfigFile(export, pw);
                if (!okRes.Ok || okRes.BackupPath.Length == 0) allOk = false;
                else backups.Add(okRes.BackupPath);
            }
            check("Q15 同秒连续导入生成互不覆盖且存在的唯一备份",
                allOk && backups.Count == 3 && backups.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 &&
                backups.All(File.Exists));

            byte[] mainBefore = File.ReadAllBytes(AppPaths.ConfigFile);
            byte[] bakBefore = File.Exists(AppPaths.ConfigBackup) ? File.ReadAllBytes(AppPaths.ConfigBackup) : Array.Empty<byte>();
            VaultService.ConfigImportFaultHook = p => { if (p == "after-save") throw new IOException("模拟写入后失败"); };
            var rolled = VaultService.ImportConfigFile(export, pw);
            VaultService.ConfigImportFaultHook = null;
            check("Q15 主配置写入失败时在同一事务内还原并回读确认",
                !rolled.Ok && rolled.Message.Contains("已还原", StringComparison.Ordinal) &&
                File.ReadAllBytes(AppPaths.ConfigFile).SequenceEqual(mainBefore) &&
                (!File.Exists(AppPaths.ConfigBackup) || File.ReadAllBytes(AppPaths.ConfigBackup).SequenceEqual(bakBefore)));

            // 还原也失败：必须明说未确认并提供备份路径
            VaultService.ConfigImportFaultHook = p =>
            {
                if (p == "after-save" || p == "before-restore") throw new IOException("模拟写入/还原均失败");
            };
            var unconfirmed = VaultService.ImportConfigFile(export, pw);
            VaultService.ConfigImportFaultHook = null;
            check("Q15 自动还原失败时不谎称已还原，报告未确认与备份位置",
                !unconfirmed.Ok && unconfirmed.Message.Contains("未能确认", StringComparison.Ordinal) &&
                unconfirmed.Message.Contains(".imported-", StringComparison.Ordinal));
            // 恢复现场，避免后续检查受污染
            File.WriteAllBytes(AppPaths.ConfigFile, mainBefore);
            if (bakBefore.Length > 0) File.WriteAllBytes(AppPaths.ConfigBackup, bakBefore);

            // 验证后配置被另一实例改写 → 锁内指纹核对拒绝导入
            byte[] beforeRace = File.ReadAllBytes(AppPaths.ConfigFile);
            VaultService.ConfigImportFaultHook = p =>
            {
                if (p == "after-validation") File.AppendAllText(AppPaths.ConfigFile, " ");
            };
            var raced = VaultService.ImportConfigFile(export, pw);
            VaultService.ConfigImportFaultHook = null;
            check("Q15 验证后配置被其他实例更新时锁内核对拒绝导入且不改动现配置",
                !raced.Ok && raced.Message.Contains("其他 FolderVault 实例更新", StringComparison.Ordinal) &&
                File.ReadAllText(AppPaths.ConfigFile).TrimEnd() == Encoding.UTF8.GetString(beforeRace).TrimEnd());
            File.WriteAllBytes(AppPaths.ConfigFile, beforeRace);
        }
    }

    // ---------------- Q08 / Q09 / Q11(service part) ----------------
    private static void TestQ08Q09LockAndRefreshSnapshots(string work, Action<string, bool> check)
    {
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q08-Lock-Pass1");
            string f1 = s.NewSource("q08-a.txt", "a");
            string f2 = s.NewSource("q08-b.txt", "b");
            var lr1 = FileLock.Lock(f1);
            var lr2 = FileLock.Lock(f2);
            check("Q08 前置：文件加锁成功", lr1.Ok && lr2.Ok);
            svc.RegisterLock(f1, false, lr1.OriginalAttributes);
            svc.RegisterLock(f2, false, lr2.OriginalAttributes);

            // 单项解锁时台账保存失败 → 恢复原锁定并明确报告
            VaultService.LockLedgerSaveFaultHook = () => true;
            var outcome = svc.UnlockEntryDetailed(svc.LockedPaths.First(e => e.Path == f1));
            VaultService.LockLedgerSaveFaultHook = null;
            check("Q08 单项解锁台账保存失败：恢复原锁定、结果不可进入转换且提示原因",
                !outcome.Success && !outcome.LedgerSynced == false && outcome.Message.Length > 0 &&
                FileLock.IsLocked(f1) && svc.LockedPaths.Any(e => e.Path == f1));

            // 批量解锁时台账保存失败：不得假装解除，全部恢复/待复核均有逐项结果
            VaultService.LockLedgerSaveFaultHook = () => true;
            int ok = svc.UnlockAllLocked(out int failed);
            VaultService.LockLedgerSaveFaultHook = null;
            check("Q08 批量解锁台账保存失败：逐项返回不成功且台账记录不丢",
                ok == 0 && failed == 2 && svc.LastUnlockOutcomes.Count == 2 &&
                svc.LastUnlockOutcomes.All(o => !o.Success && o.Message.Length > 0) &&
                svc.LockedPaths.Count == 2);

            // 正常解锁（台账保存成功）返回完整成功
            var okOutcome = svc.UnlockEntryDetailed(svc.LockedPaths.First(e => e.Path == f1));
            check("Q08 正常解锁返回 Success + LedgerSynced 且文件已解锁",
                okOutcome.Success && okOutcome.LedgerSynced && !FileLock.IsLocked(f1) &&
                svc.LockedPaths.All(e => e.Path != f1));

            // Q09：锁台账不可读时快照单独报告失败，不破坏原有锁清单
            var beforeLocks = svc.LockedPaths.ToList();
            using (var hold = new FileStream(LockLedger.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var snap = svc.CaptureRefreshSnapshot();
                bool applied = svc.ApplyRefreshSnapshot(snap);
                check("Q09 锁台账不可读时刷新快照单独报告 LockFailed 且保留上次锁清单",
                    snap.Ok && snap.LockFailed && snap.LockError.Length > 0 && applied &&
                    svc.LockedPaths.Count == beforeLocks.Count &&
                    svc.LockedPaths.Any(e => e.Path == f2));
            }
            var snapOk = svc.CaptureRefreshSnapshot();
            check("Q09 台账恢复可读后快照正常且 LockFailed 清除",
                snapOk.Ok && !snapOk.LockFailed && snapOk.Locks.Count == beforeLocks.Count);

            // Q11（服务层）：配置代际不一致时拒绝应用快照，不改任何状态
            var snapOld = svc.CaptureRefreshSnapshot();
            var other = VaultService.TryUnlock("Q08-Lock-Pass1")!;
            string src3 = s.NewSource("q11-new.txt", "new");
            other.Hide(src3);
            var snapNew = other.CaptureRefreshSnapshot();
            bool wrongCfg = svc.ApplyRefreshSnapshot(new VaultService.VaultRefreshSnapshot
            {
                Ok = true, ConfigId = "another-config-id", Items = snapNew.Items, VaultRoot = snapNew.VaultRoot,
                VaultRoots = snapNew.VaultRoots, Locks = snapNew.Locks
            });
            check("Q11 配置代际不一致的快照被拒绝且现有清单不变",
                !wrongCfg && svc.Items.Count == 0 && svc.Items.All(x => x.Name != "q11-new.txt"));
            check("Q11 同代际快照一次应用包含另一实例新增项",
                svc.ApplyRefreshSnapshot(snapNew) && svc.Items.Any(x => x.Name == "q11-new.txt"));
        }
    }

    // ---------------- Q18 / Q19 ----------------
    private static void TestQ18Q19TempWorkspaceResultsAndMerge(string work, Action<string, bool> check)
    {
        using (var s = new Scope(work))
        {
            VaultService.Create("Q18-Temp-Pass1");
            Directory.CreateDirectory(AppPaths.TempRoot);
            string d1 = Path.Combine(AppPaths.TempRoot, "open_keep_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(d1);
            File.WriteAllText(Path.Combine(d1, "doc.txt"), "keep me");
            VaultService.RegisterAndMarkBaselineForTest(d1);

            // 保留标记路径被同名目录占用 → 写入失败必须报告 KeepFailed，不能假装已保留
            Directory.CreateDirectory(AppPaths.KeepDir);
            string marker = Path.Combine(AppPaths.KeepDir, Path.GetFileName(d1) + ".keep");
            Directory.CreateDirectory(marker);
            var failedKeep = VaultService.KeepOpenDirsDetailed(new[] { d1 });
            check("Q18 保留标记写入失败返回 KeepFailed 且不列入 Kept",
                failedKeep.KeepFailed.Contains(d1) && !failedKeep.Kept.Contains(d1) && !failedKeep.AllKept);
            Directory.Delete(marker, true);
            var okKeep = VaultService.KeepOpenDirsDetailed(new[] { d1 });
            check("Q18 修复可写后保留成功、标记可回读且再次删除被列为 Pending",
                okKeep.Kept.Contains(d1) && okKeep.AllKept && File.ReadAllText(marker).StartsWith(d1, StringComparison.OrdinalIgnoreCase));
            var keptNotDeleted = VaultService.DeleteOpenDirsExplicitlyDetailed(new[] { d1 });
            check("Q18 已保留目录不会被显式删除清理", keptNotDeleted.Pending.Contains(d1) &&
                keptNotDeleted.Deleted.Count == 0 && Directory.Exists(d1));

            // 删除失败（文件被占用）→ DeleteFailed；释放后可删
            string d2 = Path.Combine(AppPaths.TempRoot, "open_keep_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(d2);
            string inside = Path.Combine(d2, "locked.txt");
            File.WriteAllText(inside, "locked");
            var fh = new FileStream(inside, FileMode.Open, FileAccess.Read, FileShare.None);
            var delFail = VaultService.DeleteOpenDirsExplicitlyDetailed(new[] { d2 });
            fh.Dispose();
            check("Q18 临时目录被占用时返回 DeleteFailed 且目录保留",
                delFail.DeleteFailed.Contains(d2) && !delFail.AllDeleted && Directory.Exists(d2));
            var delOk = VaultService.DeleteOpenDirsExplicitlyDetailed(new[] { d2 });
            check("Q18 释放占用后删除成功并回读确认", delOk.Deleted.Contains(d2) && delOk.AllDeleted && !Directory.Exists(d2));

            string outside = Path.Combine(work, "outside-temp-dir");
            var outsideRes = VaultService.DeleteOpenDirsExplicitlyDetailed(new[] { outside });
            check("Q18 临时根之外路径列为 Pending 不删除", outsideRes.Pending.Contains(outside));
        }

        // Q19：清理期间另一实例更新/移除/新增登记 → 只应用已核实且版本未变的删除
        using (var s = new Scope(work))
        {
            VaultService.Create("Q19-Merge-Pass1");
            Directory.CreateDirectory(AppPaths.TempRoot);
            string d1 = Path.Combine(AppPaths.TempRoot, "open_merge1_" + Guid.NewGuid().ToString("N")[..6]);
            string d2 = Path.Combine(AppPaths.TempRoot, "open_merge2_" + Guid.NewGuid().ToString("N")[..6]);
            foreach (var d in new[] { d1, d2 })
            {
                Directory.CreateDirectory(d);
                File.WriteAllText(Path.Combine(d, "a.txt"), "same");
                VaultService.RegisterAndMarkBaselineForTest(d);
            }
            string d3 = Path.Combine(AppPaths.TempRoot, "open_merge3_" + Guid.NewGuid().ToString("N")[..6]);
            bool injected = false;
            var mergeProgress = new InlineProgress(msg =>
            {
                if (injected || !msg.Contains("正在核对临时副本 1/", StringComparison.Ordinal)) return;
                injected = true;
                var arr = JsonNode.Parse(File.ReadAllBytes(AppPaths.PendingFile))!.AsArray();
                for (int i = arr.Count - 1; i >= 0; i--)
                    if (arr[i]!["Path"]!.GetValue<string>() == d2) arr.RemoveAt(i);
                foreach (var node in arr)
                {
                    if (node!["Path"]!.GetValue<string>() == d1)
                        node["Time"] = DateTime.Now.AddMinutes(5).ToString("O");
                }
                var clone = arr[0]!.DeepClone();
                clone["Path"] = d3;
                clone["Time"] = DateTime.Now.ToString("O");
                clone["DecryptedAt"] = DateTime.Now.ToString("O");
                clone["BaselineHash"] = "";
                clone["BaselineComplete"] = false;
                arr.Add(clone);
                File.WriteAllBytes(AppPaths.PendingFile, JsonSerializer.SerializeToUtf8Bytes(arr));
            });
            int failed = VaultService.CleanupLeftovers(mergeProgress);
            var after = JsonNode.Parse(File.ReadAllBytes(AppPaths.PendingFile))!.AsArray()
                .Select(n => n!["Path"]!.GetValue<string>()).ToList();
            // T1：登记在核对期间被更新/移除时，旧清理任务必须跳过删除（不删、不回写旧值），新登记保留
            check("Q19/T1 清理期间被更新或移除的登记跳过删除（旧任务不删、不回写旧值）、新登记保留",
                injected && failed == 0 && Directory.Exists(d1) && Directory.Exists(d2) &&
                after.Contains(d1) && !after.Contains(d2) && after.Contains(d3));

            // 二次读取失败：放弃写回并计入待处理，pending.json 原样保留
            string d4 = Path.Combine(AppPaths.TempRoot, "open_merge4_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(d4);
            File.WriteAllText(Path.Combine(d4, "x.txt"), "x");
            VaultService.RegisterAndMarkBaselineForTest(d4);
            byte[] pendingBefore = File.ReadAllBytes(AppPaths.PendingFile);
            FileStream? holdPending = null;
            bool lockedSecondRead = false;
            var lockProgress = new InlineProgress(msg =>
            {
                if (lockedSecondRead || !msg.Contains("正在核对临时副本 1/", StringComparison.Ordinal)) return;
                lockedSecondRead = true;
                holdPending = new FileStream(AppPaths.PendingFile, FileMode.Open, FileAccess.Read, FileShare.None);
            });
            int failedSecond = VaultService.CleanupLeftovers(lockProgress);
            holdPending?.Dispose();
            holdPending = null;
            check("Q19 写回前二次读取失败时放弃覆盖并计入失败，原 pending.json 字节保持不变",
                lockedSecondRead && failedSecond > 0 && File.ReadAllBytes(AppPaths.PendingFile).SequenceEqual(pendingBefore));
            try { if (Directory.Exists(d4)) Directory.Delete(d4, true); } catch { }
            // 清除遗留登记，避免影响 Scope 后续清理
            try { File.Delete(AppPaths.PendingFile); } catch { }
        }
    }

    // ---------------- Q20 ----------------
    private static void TestQ20UninstallPendingOperations(string work, Action<string, bool> check)
    {
        // 损坏日志：不得按正常日志计数或漏报
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q20-BadJournal");
            Directory.CreateDirectory(AppPaths.JournalDir);
            File.WriteAllBytes(Path.Combine(AppPaths.JournalDir, "hide_broken_q20.bin"), new byte[] { 1, 2, 3, 4, 5 });
            var state = Uninstall.Inspect(svc);
            check("Q20 损坏恢复日志列入 BlockingIssues 并生效于 HasBlockingIssues",
                state.CorruptJournals.Count == 1 && state.HasBlockingIssues &&
                state.BlockingIssues.Any(x => x.Contains("损坏", StringComparison.Ordinal)));
        }

        // 未完成搬迁计划：必须先处理才能删除数据
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q20-MovePending");
            svc.Hide(s.NewSource("q20.txt", "q20"));
            VaultService.MoveFaultHook = (p, _) => { if (p == "before-root-config-save") throw new MoveSimulatedCrashException(p); };
            try { svc.MoveVaultRoot(s.Root1); } catch (MoveSimulatedCrashException) { }
            VaultService.MoveFaultHook = null;
            var ops = svc.InspectPendingOperations();
            var state = Uninstall.Inspect(svc);
            check("Q20 未完成搬迁计划被计入未收尾操作并阻断删除数据",
                ops.MovePending && ops.MoveItems >= 1 && ops.Issues.Count > 0 &&
                state.HasBlockingIssues && state.BlockingIssues.Any(x => x.Contains("迁移", StringComparison.Ordinal)));
            var rec = svc.RecoverAll();
            var clean = Uninstall.Inspect(svc);
            check("Q20 收尾完成后阻断项清除", rec.Conflicts == 0 && !clean.HasBlockingIssues);
        }

        // 未完成改密：阻断并保留原配置（现场归还后收尾）
        using (var s = new Scope(work))
        {
            var svc = VaultService.Create("Q20-RotPending");
            for (int i = 0; i < 2; i++) svc.Hide(s.NewSource("q20-rot-" + i + ".txt", "r" + i));
            var paths = svc.Items.Select(x => x.ContainerPath).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            string movedAway = paths[1] + ".moved";
            bool moved = false;
            VaultService.RotationContainerDone = p =>
            {
                if (!moved && File.Exists(paths[1])) { File.Move(paths[1], movedAway); moved = true; }
            };
            try { svc.ChangePassword("Q20-Rot-New1"); } catch { }
            VaultService.RotationContainerDone = null;
            var state = Uninstall.Inspect(svc);
            check("Q20 未完成改密列入 BlockingIssues", moved && state.HasBlockingIssues &&
                state.BlockingIssues.Any(x => x.Contains("改密", StringComparison.Ordinal) || x.Contains("轮换", StringComparison.Ordinal) || x.Contains("rotate", StringComparison.OrdinalIgnoreCase)));
            if (File.Exists(movedAway)) File.Move(movedAway, paths[1]);
            var resumed = VaultService.TryUnlock("Q20-RotPending");
            check("Q20 恢复现场后改密续做完成、阻断项清除", resumed != null && !Uninstall.Inspect(resumed).HasBlockingIssues);
        }
    }

    // ---------------- P-A ----------------
    private static void TestPACancelResponsiveness(string work, Action<string, bool> check)
    {
        using var s = new Scope(work);
        var svc = VaultService.Create("PA-Cancel-Pass1");
        string big = s.NewBinarySource("pa-big.bin", 24 * 1024 * 1024);
        var hideRes = svc.Hide(big);
        check("P-A 前置：24MB 大文件隐藏成功", hideRes.Ok);
        string from = svc.Items.Single().ContainerPath;

        // 1) 核对源文件阶段：进度先于磁盘读取出现，收到即取消
        var cts1 = new CancellationTokenSource();
        var stages1 = new List<string>();
        var sw1 = Stopwatch.StartNew();
        long firstStageMs = -1;
        var p1 = new InlineByteProgress(info =>
        {
            stages1.Add(info.Stage);
            if (firstStageMs < 0) firstStageMs = sw1.ElapsedMilliseconds;
            if (info.Stage.Contains("核对源文件", StringComparison.Ordinal)) cts1.Cancel();
        });
        var r1 = svc.MoveVaultRoot(s.Root1, p1, cts1.Token);
        long stop1 = sw1.ElapsedMilliseconds;
        check("P-A 核对源文件阶段先报告阶段再读盘，取消快速生效且不改索引",
            r1.Cancelled && !r1.Committed && stages1.Count > 0 &&
            stages1[0].Contains("核对源文件", StringComparison.Ordinal) &&
            stop1 - firstStageMs < 2000 && File.Exists(from) && !MoveJournal.Exists && svc.Items.Single().ContainerPath == from);
        Console.WriteLine($"  [P-A] 核对阶段取消：首进度 {firstStageMs}ms，总耗时 {stop1}ms");

        // 2) 复制阶段：强制跨卷，复制报告一出现即取消，应回滚且不残留目标
        VaultService.MoveForceCrossVolume = true;
        var cts2 = new CancellationTokenSource();
        var stages2 = new List<string>();
        var sw2 = Stopwatch.StartNew();
        long copyFirstMs = -1;
        var p2 = new InlineByteProgress(info =>
        {
            if (stages2.Count == 0 || stages2[^1] != info.Stage) stages2.Add(info.Stage);
            if (copyFirstMs < 0 && info.Stage.Contains("复制", StringComparison.Ordinal))
            {
                copyFirstMs = sw2.ElapsedMilliseconds;
                cts2.Cancel();
            }
        });
        var r2 = svc.MoveVaultRoot(s.Root1, p2, cts2.Token);
        long stop2 = sw2.ElapsedMilliseconds;
        VaultService.MoveForceCrossVolume = false;
        string root1Vault = Path.Combine(s.Root1, AppPaths.UserVaultDirName);
        bool targetLeft = Directory.Exists(root1Vault) && Directory.EnumerateFiles(root1Vault, "*.fv").Any();
        check("P-A 复制阶段取消有明确阶段反馈并安全回退，无半成品/目标残留",
            r2.Cancelled && !r2.Committed && stages2.Any(st => st.Contains("复制", StringComparison.Ordinal)) &&
            !targetLeft && File.Exists(from) && !MoveJournal.Exists);
        Console.WriteLine($"  [P-A] 复制阶段取消：{(copyFirstMs < 0 ? "未到" : copyFirstMs + "ms 到达")}，总耗时 {stop2}ms，阶段={string.Join("→", stages2)}");

        // 3) 校验阶段：中止后仍能恢复原文
        string restoreSrc = s.NewBinarySource("pa-restore.txt", 4096);
        var restoreHide = svc.Hide(restoreSrc);
        string from2 = svc.Items.Single(x => x.Name == "pa-restore.txt").ContainerPath;
        VaultService.MoveForceCrossVolume = true;
        var cts3 = new CancellationTokenSource();
        bool sawVerify = false;
        var p3 = new InlineByteProgress(info =>
        {
            if (info.Stage.Contains("校验", StringComparison.Ordinal))
            {
                sawVerify = true;
                cts3.Cancel();
            }
        });
        var r3 = svc.MoveVaultRoot(s.Root2, p3, cts3.Token);
        VaultService.MoveForceCrossVolume = false;
        var restoredItem = svc.Items.Single(x => x.Name == "pa-restore.txt");
        check("P-A 校验阶段收到取消立即回退且源容器完整",
            restoreHide.Ok && sawVerify && r3.Cancelled && !MoveJournal.Exists && File.Exists(from2) &&
            string.Equals(restoredItem.ContainerPath, from2, StringComparison.OrdinalIgnoreCase) &&
            svc.VerifyItemIntegrity(restoredItem).Ok);
    }
}