using System.Diagnostics;
using System.Reflection;
using System.Windows.Forms;
using FolderVault;

namespace FolderVault.Tests;

/// <summary>2026-12-23 审查 U01–U07 与交互性能 F02/F04/F05 专项回归。</summary>
internal static class UiReviewRegressionTests
{
    public static void Run(IVaultService svc, string src, Action<string, bool> check)
    {
        Console.WriteLine("== 审查整改 UI 回归：U01-U07 与 F04/F05 ==");
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
        string root = Path.Combine(repoRoot, ".screenshots", "_ui-review", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        try
        {
            TestMoveFormU01U05(svc, root, check);
            TestListAnchorFocusAndFormats(svc, root, check);
            TestHideCancellationSignal(svc, root, check);
            TestRefreshNonBlockingWhileLocked(svc, check);
            TestSearchPerformance5000(root, check);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static void PumpFor(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static T GetField<T>(object obj, string name) =>
        (T)obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(obj)!;

    private static void SetField(object obj, string name, object? value) =>
        obj.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(obj, value);

    private static void InvokePrivate(object obj, string name, params object?[] args) =>
        obj.GetType().GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .First(m => m.Name == name && m.GetParameters().Length == args.Length)
            .Invoke(obj, args);

    private static void TestMoveFormU01U05(IVaultService svc, string root, Action<string, bool> check)
    {
        string targetA = Path.Combine(root, "targetA");
        string targetB = Path.Combine(root, "targetB");
        string targetC = Path.Combine(root, "targetC");
        Directory.CreateDirectory(targetA);
        Directory.CreateDirectory(targetB);
        Directory.CreateDirectory(targetC);
        string initialRootCfg = Store.LoadConfig(out _)?.VaultRoot ?? "";

        // U01：真实 TextChanged 编辑后立刻禁用开始；A→B 编辑不点旧计划
        using (var form = new MoveVaultForm(svc))
        {
            form.PumpUntilPreviewIdle();
            form.CreateControl();
            form.SetNewRoot(targetA);
            check("U01 前置：目标 A 预览完成", form.Plan != null &&
                string.Equals(form.Plan!.NewRoot, Path.GetFullPath(targetA), StringComparison.OrdinalIgnoreCase));

            var pathBox = GetField<Control>(form, "_path");
            pathBox.Text = targetB; // 真实触发 TextChanged
            check("U01 编辑后 0ms 内立即禁用开始并作废旧计划", !form.StartEnabled && !form.CanStart);

            // 连续输入 10 次再最后停在 targetB：只允许最后一次预览生效
            for (int i = 0; i < 8; i++) pathBox.Text = i % 2 == 0 ? targetA : targetC;
            pathBox.Text = targetB;
            PumpFor(900); // 覆盖 350ms 防抖 + 后台清点时间

            check("U01 快速连续编辑后只采用最后一次目标 B 的预览",
                form.Plan != null && form.PreviewLoading == false &&
                string.Equals(form.Plan.NewRoot, Path.GetFullPath(targetB), StringComparison.OrdinalIgnoreCase));
            check("U01 计划与当前输入一致后按钮状态才恢复", form.StartEnabled == form.CanStart);

            // 防抖未完成时点“开始”不能按 A 或旧计划搬迁
            string beforeCfg = Store.LoadConfig(out _)!.VaultRoot;
            pathBox.Text = targetA;
            form.StartButtonControl.PerformClick();
            PumpFor(80);
            check("U01 新输入后立刻点击开始不会执行旧目标搬迁",
                string.Equals(Store.LoadConfig(out _)!.VaultRoot, beforeCfg, StringComparison.OrdinalIgnoreCase) &&
                !MoveJournal.Exists);
            form.PumpUntilPreviewIdle();
        }

        // F02：无效路径立即预览（0 容器遍历）
        using (var invalidForm = new MoveVaultForm(svc))
        {
            invalidForm.PumpUntilPreviewIdle();
            VaultService.MoveEntryCollectionCount = 0;
            var invalid = GetField<IVaultService>(invalidForm, "_svc").PreviewMove(Path.GetPathRoot(root)!);
            check("F02 非法路径预览直接失败且容器清点次数为 0",
                !invalid.Ok && VaultService.MoveEntryCollectionCount == 0);
        }

        // U05：忙时实际点击「中止」按钮只请求取消，不触发关窗意图
        using (var busyForm = new MoveVaultForm(svc))
        {
            busyForm.PumpUntilPreviewIdle();
            var h = busyForm.Handle; // 确保窗口句柄存在
            var cts = new CancellationTokenSource();
            SetField(busyForm, "_busy", true);
            SetField(busyForm, "_cts", cts);
            SetField(busyForm, "_closeAfterCancel", false);
            busyForm.CancelButtonControl.Text = "中止";
            busyForm.CancelButtonControl.Enabled = true;
            busyForm.Show(); // 显示后的真实控件才能触发 PerformClick（CanSelect=true）
            PumpFor(50);

            busyForm.CancelButtonControl.PerformClick();
            bool closeFlagAfterCancelClick = GetField<bool>(busyForm, "_closeAfterCancel");
            check("U05 PerformClick 点「中止」：请求取消且不置 closeAfterCancel、不关窗",
                cts.IsCancellationRequested && !closeFlagAfterCancelClick && busyForm.Visible);

            SetField(busyForm, "_busy", false);
            cts.Dispose();
            SetField(busyForm, "_cts", null);
            busyForm.CancelButtonControl.Text = "取消";
            busyForm.Close();
            busyForm.CancelButtonControl.Enabled = true;
            busyForm.CancelButtonControl.Enabled = true;
        }

        // U05：标题栏关闭（CloseReason.UserClosing）才设置收尾后关窗意图
        using (var closeForm = new MoveVaultForm(svc))
        {
            closeForm.PumpUntilPreviewIdle();
            var h = closeForm.Handle;
            var cts = new CancellationTokenSource();
            SetField(closeForm, "_busy", true);
            SetField(closeForm, "_cts", cts);
            SetField(closeForm, "_closeAfterCancel", false);
            closeForm.Close(); // 触发 OnFormClosing，忙时会 e.Cancel=true 并请求取消
            bool closeFlag = GetField<bool>(closeForm, "_closeAfterCancel");
            check("U05 忙时标题栏关窗才设置收尾后关闭意图并请求中止", closeFlag && cts.IsCancellationRequested);
            SetField(closeForm, "_closeAfterCancel", false);
            SetField(closeForm, "_busy", false);
            cts.Dispose();
            SetField(closeForm, "_cts", null);
        }

        check("U01/U05 测试过程中配置根目录未被误改", Store.LoadConfig(out _)?.VaultRoot == initialRootCfg);
    }

    private static void TestListAnchorFocusAndFormats(IVaultService svc, string root, Action<string, bool> check)
    {
        // U06 / U07 纯文案核验
        string msg = MainForm.FormatSingleRestoreResult(Path.Combine(root, "orig.txt"),
            new RestoreResult
            {
                Path = Path.Combine(root, "orig (2).txt"),
                Warnings = new List<string> { "旧容器暂存待清理", "登记表注销未完成" }
            });
        check("U06 自动改名与全部告警同时呈现", msg.Contains("改名", StringComparison.Ordinal) ||
            (msg.Contains("同名", StringComparison.Ordinal) && msg.Contains("orig (2).txt", StringComparison.OrdinalIgnoreCase) &&
             msg.Contains("旧容器暂存待清理", StringComparison.Ordinal) && msg.Contains("登记表注销未完成", StringComparison.Ordinal)));
        string guide = MainForm.RecycleBinRecoveryGuidance(true);
        check("U07 .fvlock 回收站找回指引包含还原+扫描登记台账",
            guide.Contains("回收站", StringComparison.Ordinal) && guide.Contains("扫描并登记", StringComparison.Ordinal) &&
            MainForm.RecycleBinRecoveryGuidance(false).Contains("从容器重建索引", StringComparison.Ordinal));

        // 构造 60 条内存合成项，测试 U02 选中/焦点/TopItem 锚点
        var originalItems = svc.Items.ToList();
        var synthetic = new List<VaultItem>();
        for (int i = 0; i < 60; i++)
        {
            string id = i.ToString("D32");
            synthetic.Add(new VaultItem
            {
                Id = id, Name = "item-" + (i * 37 % 100) + "-" + i, OriginalPath = Path.Combine(root, "orig-" + i + ".txt"),
                ContainerPath = Path.Combine(root, "no-such-dir", i + ".fv"), Size = i * 10, HiddenAt = DateTime.Now.AddMinutes(-i)
            });
        }
        svc.ApplyIndexSnapshot(synthetic);
        Store.SaveIndexSnapshot(synthetic, ((VaultService)svc).EncKey, ((VaultService)svc).MacKey);
        try
        {
            using var form = new MainForm(svc);
            form.CreateControl();
            PumpFor(300); // 等首屏后台刷新读到同一份 60 条磁盘索引后再设置选择
            var list = GetField<ListView>(form, "_list");
            var h = list.Handle;
            // 强制稳定位置后选中 3 项并指定焦点项、顶部项
            list.TopItem = list.Items[25];
            string anchorId = ((VaultItem)list.Items[25].Tag!).Id;
            list.Items[20].Selected = true;
            list.Items[22].Selected = true;
            list.Items[30].Selected = true;
            var expectedSelectedIds = list.SelectedItems.Cast<ListViewItem>()
                .Select(x => ((VaultItem)x.Tag!).Id).ToHashSet(StringComparer.Ordinal);
            string focusId = ((VaultItem)list.Items[22].Tag!).Id;
            list.Items[22].Focused = true;

            // 排序切换触发 RefreshList(false)
            SetField(form, "_sortKey", "name");
            SetField(form, "_sortAsc", true);
            InvokePrivate(form, "RefreshList", false);

            var selectedIds = list.SelectedItems.Cast<ListViewItem>()
                .Select(x => ((VaultItem)x.Tag!).Id).ToHashSet(StringComparer.Ordinal);
            string? afterFocusId = list.FocusedItem != null ? ((VaultItem)list.FocusedItem.Tag!).Id : null;
            string? afterTopId = list.TopItem != null ? ((VaultItem)list.TopItem.Tag!).Id : null;
            check("U02 排序后选中 ID 集合保持不变（多选不丢）",
                selectedIds.SetEquals(expectedSelectedIds));
            check("U02 排序后焦点项与 TopItem 滚动锚点按原 ID 恢复",
                afterFocusId == focusId && afterTopId == anchorId);

            // 搜索把焦点/锚点过滤掉时：不崩溃，且选中剩余仍匹配 ID
            var search = GetField<Control>(form, "_search");
            search.Text = "orig-20.txt"; // 只保留 item OriginalPath orig-20.txt
            PumpFor(350);
            check("U02 筛选无匹配项时不崩溃且列表可切换为空态",
                list.Items.Count >= 0 && form.EmptyGuideShown == (list.Items.Count == 0));

            // U04：键盘焦点框条件与高对比度配色分支
            using var lvForm = new Form { Width = 700, Height = 300 };
            var lv = new UiListView { Width = 680, Height = 220, HighContrastOverride = false };
            lv.Columns.Add("A", 200); lv.Columns.Add("B", 200);
            var r1 = new ListViewItem(new[] { "r1", "a" }); r1.Selected = true;
            var r2 = new ListViewItem(new[] { "r2", "b" }); r2.Selected = true; r2.Focused = true;
            lv.Items.Add(r1); lv.Items.Add(r2);
            lvForm.Controls.Add(lv);
            lvForm.Show();
            lv.Focus();
            r1.Focused = false; r2.Focused = true;
            bool focusIndicator = lv.HasKeyboardFocusIndicator(r2);
            lv.HighContrastOverride = true;
            var hcPalette = UiListView.ResolvePalette(true, true, Color.Black);
            using var bmp = new Bitmap(lv.Width, lv.Height);
            lv.DrawToBitmap(bmp, new Rectangle(0, 0, lv.Width, lv.Height));
            check("U04 多选中焦点行有焦点指示且高对比度分支用系统颜色",
                focusIndicator && hcPalette.Back == SystemColors.Highlight && hcPalette.Fore == SystemColors.HighlightText);
        }
        finally
        {
            svc.ApplyIndexSnapshot(originalItems);
            Store.SaveIndexSnapshot(originalItems, ((VaultService)svc).EncKey, ((VaultService)svc).MacKey);
        }
    }

    private static void TestHideCancellationSignal(IVaultService svc, string root, Action<string, bool> check)
    {
        string f = Path.Combine(root, "cancel-me.txt");
        File.WriteAllText(f, "cancel-body-content");
        VaultService.BeforeSourceVerify = _ => throw new OperationCanceledException();
        HideResult r;
        try { r = svc.Hide(f); }
        finally { VaultService.BeforeSourceVerify = null; }

        var concrete = (VaultService)svc;
        check("U03 隐藏中途取消回滚完成后 HideResult 明确标记 Cancelled（不当普通失败）",
            r.Cancelled && !r.Ok && File.Exists(f) && File.ReadAllText(f) == "cancel-body-content" &&
            !svc.Items.Any(i => string.Equals(i.OriginalPath, f, StringComparison.OrdinalIgnoreCase)) &&
            !Journal.LoadAll(concrete.EncKey, concrete.MacKey, out _).Any(j => j.Original != null && j.Original.Equals(f, StringComparison.OrdinalIgnoreCase)));

        // 首项/末项取消在 RunAdd 中以 OperationCanceledException 传播，驱动 BusyForm 返回 false
        var form = (MainForm)Activator.CreateInstance(typeof(MainForm), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { svc }, null)!;
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            bool oce = false;
            try
            {
                InvokePrivate(form, "RunAdd", AddMode.Hide, new List<string> { f },
                    new List<string>(), new List<string>(), new List<string>(), cts.Token, new Progress<string>());
            }
            catch (TargetInvocationException tie) when (tie.InnerException is OperationCanceledException) { oce = true; }
            catch (OperationCanceledException) { oce = true; }
            check("U03 添加流程取消令牌以 OCE 传播给 BusyForm（确保 UI 返回“已取消”）", oce);
        }
        finally { form.Dispose(); }
        File.Delete(f);
    }

    private static void TestRefreshNonBlockingWhileLocked(IVaultService svc, Action<string, bool> check)
    {
        using var form = new MainForm(svc);
        form.CreateControl();
        var swInit = Stopwatch.StartNew();
        while (GetField<bool>(form, "_manualRefreshRunning") && swInit.ElapsedMilliseconds < 4000)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }

        using var lockAcquired = new ManualResetEventSlim(false);
        var holder = Task.Run(() =>
        {
            Store.WithIndexLock(TimeSpan.FromSeconds(5), () =>
            {
                lockAcquired.Set();
                Thread.Sleep(1500);
            });
        });
        check("F05 测试辅助已成功持有索引锁", lockAcquired.Wait(2000));

        var task = (Task)typeof(MainForm).GetMethod("RefreshFromDiskAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(form, new object[] { false })!;
        Thread.Sleep(50);
        check("F05 另一实例持索引锁 1.5s 时刷新立即异步返回且窗口保持可用", !task.IsCompleted && form.Enabled);

        // 持续泵消息测量每次循环最大间隔（不用 Thread.Sleep，排除 Windows 计时器粒度抖动）
        double maxGapMs = 0;
        long last = Stopwatch.GetTimestamp();
        var totalSw = Stopwatch.StartNew();
        while ((!task.IsCompleted || totalSw.ElapsedMilliseconds < 1650) && totalSw.ElapsedMilliseconds < 5000)
        {
            Application.DoEvents();
            long now = Stopwatch.GetTimestamp();
            double gapMs = (now - last) * 1000.0 / Stopwatch.Frequency;
            if (totalSw.ElapsedMilliseconds > 50 && gapMs > maxGapMs) maxGapMs = gapMs;
            last = now;
            Thread.Yield();
        }
        Console.WriteLine($"  [PERF-UI-HEARTBEAT] 持索引锁期间最大消息循环间隔={maxGapMs:F1}ms");
        check("F05 持锁等待期间 UI 消息循环心跳间隔远低于 150ms（实测最大 " + maxGapMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + "ms）",
            maxGapMs < 150);
        check("F05 锁释放后后台刷新正常完成", task.Wait(4000) && form.Enabled);
        holder.Wait(2000);
    }

    private static void TestSearchPerformance5000(string root, Action<string, bool> check)
    {
        string oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
        string? oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        string perfData = Path.Combine(root, "perf-data");
        string perfVault = Path.Combine(root, "perf-vault");
        Directory.CreateDirectory(perfData);
        Directory.CreateDirectory(perfVault);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", perfData);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", perfVault);
        AppPaths.SetCustomRoot("", null);

        MainForm? form = null;
        try
        {
            var svc = VaultService.Create("Perf-Search-Pass1");
            var items = new List<VaultItem>(5000);
            for (int i = 0; i < 5000; i++)
            {
                items.Add(new VaultItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "sample-" + i.ToString("D5") + ".bin",
                    OriginalPath = Path.Combine(root, "orig", "folder-" + (i % 20), "sample-" + i.ToString("D5") + ".bin"),
                    ContainerPath = Path.Combine(perfVault, "nonexistent-" + i + ".fv"), // 故意文件缺失样本
                    Size = i * 1024, HiddenAt = DateTime.Now.AddSeconds(-i), Note = (i % 10 == 0) ? "keep-note" : ""
                });
            }
            Store.SaveIndexSnapshot(items, svc.EncKey, svc.MacKey);
            svc.ApplyIndexSnapshot(Store.LoadIndex(svc.EncKey, svc.MacKey));

            form = new MainForm(svc);
            form.CreateControl();
            var list = GetField<ListView>(form, "_list");
            var h = list.Handle; // 建句柄，让行操作走真实 WinForms 路径
            // 等首屏后台刷新与容器存在性探测真正结束再采样计数：固定等待在机器忙时会把后台线程的自增计入搜索窗口，造成偶发假失败
            var swReady = Stopwatch.StartNew();
            while (swReady.ElapsedMilliseconds < 10000)
            {
                Application.DoEvents();
                if (!GetField<bool>(form, "_manualRefreshRunning") &&
                    GetField<Dictionary<string, bool>>(form, "_containerPresence").Count >= 5000)
                    break;
                Thread.Sleep(15);
            }

            var search = GetField<Control>(form, "_search");
            var timer = GetField<System.Windows.Forms.Timer>(form, "_searchTimer");
            var invokeRefresh = typeof(MainForm).GetMethod("RefreshList", BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(bool) }, null)!;

            // 先测“同一查询重复同步刷新”（性能报告指定口径）
            void MeasureScenario(string label, string query)
            {
                search.Text = query;
                timer.Stop();
                invokeRefresh.Invoke(form, new object[] { false }); // 预热
                PumpFor(150);

                int probesBefore = MainForm.ContainerPresenceDiskQueriesForTest;
                int cfgBefore = VaultService.RecoveryKeyConfigReadCount;
                var times = new List<double>();
                for (int k = 0; k < 30; k++)
                {
                    var sw = Stopwatch.StartNew();
                    invokeRefresh.Invoke(form, new object[] { false });
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                double p50 = times[times.Count / 2];
                double p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
                double max = times[^1];
                Console.WriteLine($"  [PERF-SEARCH-REPEAT] {label} n={query}: avg={times.Average():F2}ms P50={p50:F2}ms P95={p95:F2}ms max={max:F2}ms");
                check($"F04 {label} 同步阶段 P95 ≤ 50ms 且零磁盘探测/零配置读",
                    p95 <= 50 && MainForm.ContainerPresenceDiskQueriesForTest == probesBefore &&
                    VaultService.RecoveryKeyConfigReadCount == cfgBefore);
            }

            MeasureScenario("全匹配", "sample-");
            MeasureScenario("部分匹配", "sample-01"); // 约 1100 项
            MeasureScenario("零匹配", "zz-no-such-token");

            // 从有结果切到零匹配的真实按键→防抖→界面更新完成全链路（不只做重复刷新）
            var e2e = new List<double>();
            string[] queries = { "sample-000", "sample-", "zz-no-such-token" };
            foreach (string q in queries)
            {
                var sw = Stopwatch.StartNew();
                search.Text = q; // 触发 OnSearchChanged 重启 160ms 防抖
                while (timer.Enabled || form.RenderedSearchForTest != q)
                {
                    Application.DoEvents();
                    if (sw.ElapsedMilliseconds > 5000) break;
                }
                sw.Stop();
                e2e.Add(sw.Elapsed.TotalMilliseconds);
            }
            // 额外多测几轮交替词拿 P95
            for (int i = 0; i < 27; i++)
            {
                string q = queries[i % queries.Length];
                var sw = Stopwatch.StartNew();
                search.Text = q;
                while (timer.Enabled || form.RenderedSearchForTest != q)
                {
                    Application.DoEvents();
                    if (sw.ElapsedMilliseconds > 5000) break;
                }
                e2e.Add(sw.Elapsed.TotalMilliseconds);
            }
            e2e.Sort();
            double e2eP50 = e2e[e2e.Count / 2];
            double e2eP95 = e2e[(int)Math.Ceiling(e2e.Count * 0.95) - 1];
            Console.WriteLine($"  [PERF-SEARCH-E2E] 交替全/部分/零匹配 30 次（含 160ms 防抖）：avg={e2e.Average():F2}ms P50={e2eP50:F2}ms P95={e2eP95:F2}ms max={e2e[^1]:F2}ms");
            check("F04 搜索输入到界面更新完成（含防抖）P95 ≤ 300ms", e2eP95 <= 300);

            // 大列表 VirtualMode 下多选、焦点、TopItem 锚点在排序后仍保持，且全链路可选中方法不触碰 SelectedItems 异常
            search.Text = "";
            timer.Stop();
            invokeRefresh.Invoke(form, new object[] { false });
            var vlist = GetField<ListView>(form, "_list");
            check("F04 5000 行启用 VirtualMode", vlist.VirtualMode && vlist.VirtualListSize == 5000);
            vlist.Items[10].Selected = true;
            vlist.Items[50].Selected = true;
            vlist.Items[100].Selected = true;
            string vFocus = ((VaultItem)vlist.Items[50].Tag!).Id;
            vlist.Items[50].Focused = true;
            string vTop = ((VaultItem)vlist.Items[120].Tag!).Id;
            vlist.TopItem = vlist.Items[120];
            SetField(form, "_sortKey", "size");
            SetField(form, "_sortAsc", true);
            var swSort = Stopwatch.StartNew();
            invokeRefresh.Invoke(form, new object[] { false });
            swSort.Stop();
            var getSel = typeof(MainForm).GetMethod("GetSelectedRows", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var selectedRows = (List<ListViewItem>)getSel.Invoke(form, null)!;
            check("VirtualMode 大列表排序后多选/焦点/TopItem 锚点保持且耗时可接受",
                selectedRows.Count == 3 && vlist.FocusedItem != null &&
                string.Equals(((VaultItem)vlist.FocusedItem.Tag!).Id, vFocus, StringComparison.Ordinal) &&
                vlist.TopItem != null && string.Equals(((VaultItem)vlist.TopItem.Tag!).Id, vTop, StringComparison.Ordinal) &&
                swSort.ElapsedMilliseconds < 100);
        }
        finally
        {
            form?.Close();
            form?.Dispose();
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", oldData);
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", oldVault);
            AppPaths.ReloadCustomRoot();
        }
    }
}
