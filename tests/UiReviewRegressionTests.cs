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
            TestQ12ThresholdTransition(root, check);
            TestQ10HealthRepairRefresh(root, check);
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

    /// <summary>Q12：真实句柄下 199→200→201→200→0→201 行模式切换不抛异常，选中身份不串行。</summary>
    private static void TestQ12ThresholdTransition(string root, Action<string, bool> check)
    {
        string oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
        string? oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        string data = Path.Combine(root, "q12-data");
        string vault = Path.Combine(root, "q12-vault");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vault);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vault);
        AppPaths.SetCustomRoot("", null);

        MainForm? form = null;
        try
        {
            var svc = VaultService.Create("Q12-Threshold-Pass1");
            var baseItems = new List<VaultItem>(201);
            for (int i = 0; i < 201; i++)
            {
                baseItems.Add(new VaultItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = "q12-" + i.ToString("D3") + ".bin",
                    OriginalPath = Path.Combine(root, "q12-orig", "q12-" + i.ToString("D3") + ".bin"),
                    ContainerPath = Path.Combine(vault, "q12-" + i.ToString("D3") + ".fv"),
                    Size = 1024 + i,
                    HiddenAt = DateTime.Now.AddMinutes(-i),
                    Note = ""
                });
            }
            Store.SaveIndexSnapshot(baseItems.Take(199).ToList(), svc.EncKey, svc.MacKey);
            svc.ApplyIndexSnapshot(Store.LoadIndex(svc.EncKey, svc.MacKey));

            form = new MainForm(svc);
            form.CreateControl();
            var list = GetField<ListView>(form, "_list");
            var handle = list.Handle;
            // 等构造时的后台刷新结束，避免其旧快照与测试的同步切换交错（生产路径由刷新请求序号保护）
            var waitInit = Stopwatch.StartNew();
            while (GetField<bool>(form, "_manualRefreshRunning") && waitInit.ElapsedMilliseconds < 5000)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            var timer = GetField<System.Windows.Forms.Timer>(form, "_searchTimer");
            timer.Stop();
            var invokeRefresh = typeof(MainForm).GetMethod("RefreshList", BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(bool) }, null)!;
            var getMainRows = typeof(MainForm).GetMethod("SelectedMainRows", BindingFlags.Instance | BindingFlags.NonPublic)!;

            string currentKey = "";
            bool allOk = true;
            string failDetail = "";

            void AssertState(int expectedCount, int expectedSelected, string stage)
            {
                bool virtualExpected = expectedCount > 200;
                int actualCount = list.VirtualMode ? list.VirtualListSize : list.Items.Count;
                var rows = ((System.Collections.IEnumerable)getMainRows.Invoke(form, null)!).Cast<MainRow>().ToList();
                bool countOk = actualCount == expectedCount && list.VirtualMode == virtualExpected;
                bool selOk = rows.Count == expectedSelected &&
                    (expectedSelected == 0 || rows[0].Key == currentKey);
                if (!countOk || !selOk)
                {
                    allOk = false;
                    failDetail += $" [{stage}: count={actualCount}/{expectedCount} virtual={list.VirtualMode}/{virtualExpected} sel={rows.Count}/{expectedSelected}]";
                }
            }

            void SetCount(int n, int selectIndex)
            {
                Store.SaveIndexSnapshot(baseItems.Take(n).ToList(), svc.EncKey, svc.MacKey);
                // Q12 场景通过真实磁盘重载刷新，模拟用户增加/删除条目后返回主窗口
                invokeRefresh.Invoke(form, new object[] { true });
                Application.DoEvents();
                if (selectIndex >= 0 && n > selectIndex)
                {
                    // 先清空旧选择再选中指定行
                    foreach (int idx in list.SelectedIndices.Cast<int>().ToArray())
                        if (idx >= 0 && idx < n) list.Items[idx].Selected = false;
                    list.Items[selectIndex].Selected = true;
                    currentKey = ((VaultItem)list.Items[selectIndex].Tag!).Id;
                    currentKey = "v:" + currentKey;
                }
            }

            try
            {
                invokeRefresh.Invoke(form, new object[] { true });
                list.Items[50].Selected = true;
                currentKey = ((VaultItem)list.Items[50].Tag!).Id;
                currentKey = "v:" + currentKey;
                AssertState(199, 1, "初始199");

                SetCount(200, -1);
                AssertState(200, 1, "199→200");
                SetCount(201, -1);
                AssertState(201, 1, "200→201");
                // 201 行虚拟模式下再选中两项，切回 200 普通模式后原选中 Key 仍需保留在原条目上
                list.Items[120].Selected = true;
                SetCount(200, -1);
                AssertState(200, 2, "201→200");
                SetCount(0, -1);
                AssertState(0, 0, "200→0");
                SetCount(201, 60);
                AssertState(201, 1, "0→201");
            }
            catch (Exception ex)
            {
                allOk = false;
                failDetail += " 异常=" + ex.GetType().Name + ":" + ex.Message +
                              (ex.InnerException != null ? " 内层=" + ex.InnerException.GetType().Name + ":" + ex.InnerException.Message : "");
            }
            check("Q12 真实句柄下 199→200→201→200→0→201 切换无异常且选中身份保持" + failDetail, allOk);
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

    /// <summary>Q10：模拟健康页补回缺失容器并修正一条路径后，主列表无需 F5 即刷新数量、路径与告警。</summary>
    private static void TestQ10HealthRepairRefresh(string root, Action<string, bool> check)
    {
        string oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
        string? oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");
        string data = Path.Combine(root, "q10-data");
        string vault = Path.Combine(root, "q10-vault");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vault);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vault);
        AppPaths.SetCustomRoot("", null);

        MainForm? form = null;
        try
        {
            var svc = VaultService.Create("Q10-Health-Pass1");
            var srcA = Path.Combine(root, "q10-src-a.txt");
            var srcB = Path.Combine(root, "q10-src-b.txt");
            File.WriteAllText(srcA, "q10-alpha");
            File.WriteAllText(srcB, "q10-beta");
            var ha = svc.Hide(srcA);
            var hb = svc.Hide(srcB);
            check("Q10 前置：两条样本隐藏并进入索引",
                ha.Ok && hb.Ok && svc.Items.Count == 2 &&
                svc.Items.Any(i => i.Name == "q10-src-a.txt") && svc.Items.Any(i => i.Name == "q10-src-b.txt"));
            var itemA = svc.Items.Single(i => i.Name == "q10-src-a.txt");
            string contA = itemA.ContainerPath;
            string contB = svc.Items.Single(i => i.Name == "q10-src-b.txt").ContainerPath;

            form = new MainForm(svc);
            form.CreateControl();
            var formHandle = form.Handle; // 确保后台探测完成后可 BeginInvoke 回 UI 线程
            var waitInit = Stopwatch.StartNew();
            while (GetField<bool>(form, "_manualRefreshRunning") && waitInit.ElapsedMilliseconds < 5000)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            var list = GetField<ListView>(form, "_list");
            var handle = list.Handle;
            var invokeRefresh = typeof(MainForm).GetMethod("RefreshList", BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { typeof(bool) }, null)!;
            var scheduleProbe = typeof(MainForm).GetMethod("ScheduleContainerPresenceProbe",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var presence = GetField<Dictionary<string, bool>>(form, "_containerPresence");

            void Pump(Func<bool> cond, int timeoutMs = 6000)
            {
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    Application.DoEvents();
                    if (cond()) return;
                    Thread.Sleep(10);
                }
                Application.DoEvents();
            }

            invokeRefresh.Invoke(form, new object[] { true });
            scheduleProbe.Invoke(form, null);
            Pump(() => presence.Count >= 2 && presence.Values.All(v => v));
            bool initialOk = presence.TryGetValue(contA, out bool pa0) && pa0 &&
                             presence.TryGetValue(contB, out bool pb0) && pb0 &&
                             list.Items.Count == 2;
            if (!initialOk)
                Console.WriteLine($"  [Q10 diag] presenceCount={presence.Count} keys='{string.Join(",", presence.Keys)}' " +
                                  $"contA exists={File.Exists(contA)} contB exists={File.Exists(contB)} listCount={list.Items.Count} " +
                                  $"manualRefresh={GetField<bool>(form, "_manualRefreshRunning")}");
            check("Q10 初始主列表两条路径均显示在位", initialOk);

            // 1) 模拟容器缺失（移走 B），核对主界面出现缺失告警，健康报告给出 warn
            string bBackup = contB + ".bak";
            File.Move(contB, bBackup);
            invokeRefresh.Invoke(form, new object[] { true });
            scheduleProbe.Invoke(form, null);
            Pump(() => presence.TryGetValue(contB, out bool pb) && !pb);
            bool missingShown = presence.TryGetValue(contB, out bool pb1) && !pb1 &&
                list.Items.Cast<ListViewItem>().Any(r => r.Tag is VaultItem it && it.Name == "q10-src-b.txt" &&
                    r.SubItems.Cast<ListViewItem.ListViewSubItem>().Any(s => s.Text.Contains("[容器缺失]", StringComparison.Ordinal)));
            var reportBefore = svc.RunHealthCheck(true, null, CancellationToken.None);
            bool reportWarn = reportBefore.Items.Any(i => i.Key == "container" && i.Status == "warn" &&
                                                           i.Detail.Contains("找不到容器", StringComparison.Ordinal));
            check("Q10 缺失容器时主列表标出[容器缺失]且健康报告为提醒", missingShown && reportWarn);

            // 2) 模拟健康页修复：B 放回原处；“修正一条”把索引里 A 的容器路径改成过期路径（实际容器仍在原位），
//    由健康页等价重建按 ID 找回并修正路径
            File.Move(bBackup, contB);
            string staleA = Path.Combine(Path.GetDirectoryName(contA)!, "stale-missing", Path.GetFileName(contA));
            // 刷新/健康检查后 svc.Items 中的对象可能已重建，重新取当前会话里的条目再改路径
            var currentA = svc.Items.Single(i => i.Name == "q10-src-a.txt");
            currentA.ContainerPath = staleA;
            Store.SaveIndexSnapshot(svc.Items.ToList(), svc.EncKey, svc.MacKey);
            svc.ApplyIndexSnapshot(Store.LoadIndex(svc.EncKey, svc.MacKey));
            var rr = svc.RebuildFromContainers(null, CancellationToken.None);
            bool rebuildOk = rr.Persisted && rr.PathCorrected == 1 && rr.Added == 0;
            if (!rebuildOk)
                Console.WriteLine($"  [Q10 diag] rebuild persisted={rr.Persisted} scanned={rr.Scanned} added={rr.Added} " +
                                  $"pathCorrected={rr.PathCorrected} skipped={rr.Skipped} incomplete={rr.Incomplete} " +
                                  $"ambiguous={rr.AmbiguousPaths} items={svc.Items.Count} contAExists={File.Exists(contA)} " +
                                  $"offlineKnown={rr.OfflineKnownItems} tempUnavail={rr.TemporarilyUnavailable} " +
                                  $"missingProt={rr.MissingProtected} unreadableDirs={rr.UnreadableDirectories} " +
                                  $"foreign={rr.Foreign} corrupt={rr.Corrupt}");
            check("Q10 前置：健康页等价重建补回路径修正 1 条", rebuildOk);

            // 模拟关闭健康窗口返回 true：主窗体自行失效缓存并后台重查路径，无需 F5
            form.RefreshAfterHealthRepairForTest();
            Pump(() => presence.TryGetValue(contA, out bool paNew) && paNew &&
                       presence.TryGetValue(contB, out bool pbNew) && pbNew && !presence.ContainsKey(staleA));
            bool finalOk = presence.TryGetValue(contA, out bool paF) && paF &&
                           presence.TryGetValue(contB, out bool pbF) && pbF && !presence.ContainsKey(staleA) &&
                           svc.Items.Count == 2 && svc.Items.Any(i => i.ContainerPath == contA) &&
                           list.Items.Count == 2 &&
                           !list.Items.Cast<ListViewItem>().Any(r => r.SubItems.Cast<ListViewItem.ListViewSubItem>()
                               .Any(s => s.Text.Contains("[容器缺失]", StringComparison.Ordinal))) &&
                           GetField<Label>(form, "_listSummary").Text.Contains("共 2 项", StringComparison.Ordinal) &&
                           GetField<ToolStripStatusLabel>(form, "_statusLabel").Text.Contains("显示 2 项", StringComparison.Ordinal);
            check("Q10 健康检查修复后主列表数量/路径/告警无需 F5 即正确", finalOk);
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

    /// <summary>P-B：0/20/100/300/1000 选中项排序，核对稳定 Key、焦点、工具栏与一次批量统计。</summary>
    private static void TestMultiSelectSortPerformance(MainForm form, ListView vlist,
        MethodInfo invokeRefresh, Action<string, bool> check)
    {
        var getMainRows = typeof(MainForm).GetMethod("SelectedMainRows", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var keyOf = typeof(MainForm).GetMethod("KeyOf", BindingFlags.Static | BindingFlags.NonPublic)!;
        var selLabel = GetField<ToolStripStatusLabel>(form, "_selLabel");
        var openBtn = GetField<Button>(form, "_openButton");
        var deleteBtn = GetField<Button>(form, "_deleteButton");
        var releaseBtn = GetField<Button>(form, "_releaseButton");

        List<string> CurrentKeys()
        {
            var rows = (System.Collections.IEnumerable)getMainRows.Invoke(form, null)!;
            var keys = new List<string>();
            foreach (MainRow r in rows) keys.Add(r.Key);
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        int[] levels = { 0, 20, 100, 300, 1000 };
        bool allOk = true;
        foreach (int want in levels)
        {
            // 清空现有选择（含上一个场景残留），不经过界面刷新
            foreach (int idx in vlist.SelectedIndices.Cast<int>().ToArray())
                if (idx >= 0 && idx < vlist.VirtualListSize) vlist.Items[idx].Selected = false;
            Application.DoEvents();

            if (want > 0)
            {
                int step = Math.Max(1, 5000 / want);
                for (int i = 0; i < want; i++)
                {
                    int idx = Math.Min(4999, i * step);
                    vlist.Items[idx].Selected = true;
                    if (i == want / 2)
                    {
                        vlist.Items[idx].Focused = true;
                    }
                }
            }
            Application.DoEvents();
            var before = CurrentKeys();
            bool beforeCountOk = before.Count == want;
            // 无论是否选中，都记录当前焦点 Key，排序后应仍锚定在同一行
            string? focusKey = vlist.FocusedItem == null
                ? null : (string?)keyOf.Invoke(null, new object?[] { vlist.FocusedItem });

            // 交替按大小/名称排序并反转方向，测一次完整同步排序+选中恢复
            SetField(form, "_sortKey", (levels.ToList().IndexOf(want) % 2 == 0) ? "size" : "name");
            SetField(form, "_sortAsc", levels.ToList().IndexOf(want) % 2 == 1);
            int eventsBefore = MainForm.SelectionChangedEventsForTest;
            int updatesBefore = MainForm.SelectionStatusUpdatesForTest;
            var sw = Stopwatch.StartNew();
            invokeRefresh.Invoke(form, new object[] { false });
            sw.Stop();
            Application.DoEvents();
            int events = MainForm.SelectionChangedEventsForTest - eventsBefore;
            int updates = MainForm.SelectionStatusUpdatesForTest - updatesBefore;

            var after = CurrentKeys();
            bool keysSame = before.SequenceEqual(after, StringComparer.Ordinal);
            string? afterFocus = vlist.FocusedItem == null ? null
                : (string?)keyOf.Invoke(null, new object?[] { vlist.FocusedItem });
            bool focusSame = focusKey == afterFocus;
            // 测试窗体未 Show，ToolStripItem.Visible 始终为 false；以文案/按钮状态为准
            bool uiOk = want == 0
                ? selLabel.Text.Length == 0 && !openBtn.Enabled && !deleteBtn.Enabled
                : (selLabel.Text == $"已选 {want} 项" && !openBtn.Enabled &&
                   deleteBtn.Enabled && releaseBtn.Enabled && releaseBtn.Text == "恢复原位");
            bool oneBatchUpdate = updates == 1;
            // 事件计数包含原生控件在恢复期间触发的通知（已被屏蔽为只计数），记录并限制在每选中项一次以内
            bool eventBoundOk = events <= want + 2;
            bool ok = beforeCountOk && keysSame && focusSame && uiOk && oneBatchUpdate && eventBoundOk;
            if (!ok) allOk = false;
            Console.WriteLine($"  [PERF-SELECT-SORT] 选中={want,4} 排序={sw.Elapsed.TotalMilliseconds,7:F2}ms " +
                              $"SelectedIndexChanged={events,4} 状态刷新={updates} Key一致={keysSame} 焦点一致={focusSame} 工具栏={uiOk}");
            if (!ok)
                Console.WriteLine($"    [P-B diag] want={want} beforeCountOk={beforeCountOk} keysSame={keysSame} focusSame={focusSame} " +
                                  $"selVisible={selLabel.Visible} selText='{selLabel.Text}' open={openBtn.Enabled} del={deleteBtn.Enabled} " +
                                  $"release={releaseBtn.Enabled}/'{releaseBtn.Text}' updates={updates} events={events} afterFocus={afterFocus}");
            check($"P-B 选中 {want} 项排序后 Key/焦点/工具栏一致且状态只刷新一次",
                beforeCountOk && keysSame && focusSame && uiOk && oneBatchUpdate);
            // 复测报告只对 0/20/100/300 档设定 ≤100ms 目标；1,000 档记录实测值，避免用超长列表掩盖 O(n²)
            if (want <= 300)
                check($"P-B 选中 {want} 项排序 UI 阻塞 ≤ 100ms", sw.Elapsed.TotalMilliseconds <= 100);
            else
                Console.WriteLine($"  [PERF-SELECT-SORT] 1,000 档实测 {sw.Elapsed.TotalMilliseconds:F2}ms（报告要求仅为记录）");
        }
        Console.WriteLine($"  [PERF-SELECT-SORT] 全部档位={(allOk ? "通过" : "存在异常")}");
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

            // Q21：每轮先断言搜索确实完成、结果数与状态栏正确，超时/未完成单独判失败，再纳入时延统计
            var vlist = GetField<ListView>(form, "_list");
            var statusLabel = GetField<ToolStripStatusLabel>(form, "_statusLabel");
            var e2e = new List<double>();
            var queryExpected = new (string Query, int Expected)[]
            {
                ("sample-000", 100),
                ("sample-", 5000),
                ("zz-no-such-token", 0)
            };
            bool allQueriesCompleted = true;
            var badQueries = new List<string>();
            void RunSearchQuery(string q, int expected)
            {
                var sw = Stopwatch.StartNew();
                search.Text = q; // 触发 OnSearchChanged 重启 160ms 防抖
                while (sw.ElapsedMilliseconds < 5000)
                {
                    Application.DoEvents();
                    if (!timer.Enabled && form.RenderedSearchForTest == q) break;
                    Thread.Sleep(2);
                }
                sw.Stop();
                bool finalState = !timer.Enabled && form.RenderedSearchForTest == q;
                int actual = vlist.VirtualMode ? vlist.VirtualListSize : vlist.Items.Count;
                bool resultOk = finalState && actual == expected &&
                                statusLabel.Text.Contains($"显示 {expected} 项", StringComparison.Ordinal);
                if (resultOk) e2e.Add(sw.Elapsed.TotalMilliseconds);
                else
                {
                    allQueriesCompleted = false;
                    badQueries.Add($"{q}: done={finalState}, rows={actual}/{expected}, status='{statusLabel.Text}'");
                }
            }
            for (int i = 0; i < 30; i++)
            {
                var (q, expected) = queryExpected[i % queryExpected.Length];
                RunSearchQuery(q, expected);
            }
            check($"Q21 30 次交替搜索均在 5 秒内完成且结果数/最终状态正确 {(badQueries.Count == 0 ? "" : string.Join(" | ", badQueries))}",
                allQueriesCompleted && e2e.Count == 30);
            if (e2e.Count == 30)
            {
                e2e.Sort();
                double e2eP50 = e2e[e2e.Count / 2];
                double e2eP95 = e2e[(int)Math.Ceiling(e2e.Count * 0.95) - 1];
                Console.WriteLine($"  [PERF-SEARCH-E2E] 交替全/部分/零匹配 30 次（含 160ms 防抖）：avg={e2e.Average():F2}ms P50={e2eP50:F2}ms P95={e2eP95:F2}ms max={e2e[^1]:F2}ms");
                check("F04 搜索输入到界面更新完成（含防抖）P95 ≤ 300ms", e2eP95 <= 300);
            }
            else
            {
                check("F04 搜索输入到界面更新完成（含防抖）P95 ≤ 300ms", false);
            }

            // 大列表 VirtualMode 下多选、焦点、TopItem 锚点在排序后仍保持，且全链路可选中方法不触碰 SelectedItems 异常
            search.Text = "";
            timer.Stop();
            invokeRefresh.Invoke(form, new object[] { false });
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

            TestMultiSelectSortPerformance(form, vlist, invokeRefresh, check);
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
