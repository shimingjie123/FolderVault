using System.Reflection;
using System.Windows.Forms;
using FolderVault;

namespace FolderVault.Tests;

internal static class UiSmoke
{
    private static int _fail;

    [STAThread]
    private static int Main(string[] cliArgs)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        // V02：测试环境隔离——独立临时目录、数据目录、测试保险箱根与自定义根，未配置即停止。
        string work = Path.Combine(AppContext.BaseDirectory, "_uidata", Guid.NewGuid().ToString("N")[..6]);
        string temp = Path.Combine(work, "tmp");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(temp);
        string repoRootForTests = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
        string customRootForTests = Path.Combine(repoRootForTests, ".screenshots");
        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", Path.Combine(work, "appdata"));
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", Path.Combine(work, "vaultroot"));
        Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS",
            work + ";" + Path.Combine(AppContext.BaseDirectory, "_shotdata") + ";" + customRootForTests);
        TestIsolation.Configure(work, Path.Combine(AppContext.BaseDirectory, "_shotdata"), customRootForTests);

        if (cliArgs.Length > 0 && cliArgs[0] == "--shots-empty") { UiShots.Run(empty: true); return 0; }
        if (cliArgs.Length > 0 && cliArgs[0] == "--shots") { UiShots.Run(empty: false); return 0; }

        // V02：数据目录/保险箱根/样本源都必须位于已批准的隔离根（work）内，不能另建未批准的 _uidata 子目录
        string data = Path.Combine(work, "appdata");
        string vaultRoot = Path.Combine(work, "vaultroot");
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);
        string src = Path.Combine(work, "uisrc");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        Directory.CreateDirectory(src);

        try
        {
            var svc = VaultService.Create("smoke123456");

            // A-06：UI 只依赖 IVaultService，不再直接绑定实现类
            Check("服务实现 IVaultService", typeof(IVaultService).IsAssignableFrom(typeof(VaultService)));
            Check("接口只暴露只读清单",
                typeof(IVaultService).GetProperty("Items")?.PropertyType == typeof(IReadOnlyList<VaultItem>));
            Check("接口不暴露密钥材料",
                typeof(IVaultService).GetProperty("EncKey") == null &&
                typeof(IVaultService).GetProperty("MacKey") == null);
            var mainCtor = typeof(MainForm)
                .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Single(c => c.GetParameters().Length == 1);
            Check("主界面构造接受接口", mainCtor.GetParameters()[0].ParameterType == typeof(IVaultService));
            Check("主界面字段为接口类型",
                typeof(MainForm).GetField("_svc", BindingFlags.NonPublic | BindingFlags.Instance)?.FieldType ==
                typeof(IVaultService));
            Check("健康检查页与锁管理页接受接口",
                typeof(HealthForm).GetMethod("Show", BindingFlags.Public | BindingFlags.Static)!
                    .GetParameters()[1].ParameterType == typeof(IVaultService) &&
                typeof(LockManagerForm).GetMethod("Show", BindingFlags.Public | BindingFlags.Static)!
                    .GetParameters()[1].ParameterType == typeof(IVaultService));

            using var form = new MainForm(svc);
            form.CreateControl();
            form.PerformLayout();
            Check("主窗口构建成功", true);
            Check("标题正确", form.Text.Contains("FolderVault"));
            Check("菜单已挂载", form.MainMenuStrip != null && form.MainMenuStrip.Items.Count == 4);
            var toolsMenu = form.MainMenuStrip?.Items.OfType<ToolStripMenuItem>()
                .FirstOrDefault(x => (x.Text ?? "").Contains("工具", StringComparison.Ordinal));
            Check("工具菜单包含台账/日志维护入口",
                toolsMenu != null && toolsMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("扫描并登记", StringComparison.Ordinal) ||
                    (x.Text ?? "").Contains("清理离线磁盘", StringComparison.Ordinal) ||
                    (x.Text ?? "").Contains("处理恢复日志", StringComparison.Ordinal)));
            Check("工具菜单包含诊断导出与入口集成",
                toolsMenu != null && toolsMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("导出诊断信息", StringComparison.Ordinal)) &&
                toolsMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("入口与集成", StringComparison.Ordinal)));
            Check("工具菜单包含健康检查与锁管理",
                toolsMenu != null && toolsMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("健康检查", StringComparison.Ordinal)) &&
                toolsMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("防误删锁管理", StringComparison.Ordinal)));
            // A-11：数据位置可迁移
            var moveItem = toolsMenu?.DropDownItems.Cast<ToolStripItem>()
                .FirstOrDefault(x => (x.Text ?? "").Contains("更改保险箱数据位置", StringComparison.Ordinal));
            Check("工具菜单包含更改数据位置入口", moveItem != null);

            string shotBase = Path.Combine(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                @"..\..\..\..\..")), ".screenshots", "_ui-move", Guid.NewGuid().ToString("N")[..6]);
            using (var move = new MoveVaultForm(svc))
            {
                move.PumpUntilPreviewIdle();
                move.CreateControl();
                move.PerformLayout();
                Check("更改位置页构建成功", move.Controls.Count >= 2);
                Check("更改位置页显示当前位置", move.CurrentText.Contains("位置", StringComparison.Ordinal));

                // A-11 收尾 1：默认布局下「恢复默认」是禁用态，原因就地写在按钮旁边
                Check("默认布局时恢复默认不可点", !move.ResetEnabled);
                Check("默认布局时就地说明已是默认位置",
                    move.ResetHint.Contains("当前已经是默认位置", StringComparison.Ordinal));

                // A-11 收尾 1b：没有可搬的东西时不给可点的开始按钮
                Check("留空且无容器时没有可点的开始", !move.StartEnabled && !move.CanStart);
                Check("无搬迁时预览说明原因",
                    move.PreviewText.Contains("没有需要搬迁的容器", StringComparison.Ordinal));
                move.ResetToDefault();
                Check("恢复默认后仍是「无搬迁」状态", !move.StartEnabled && move.NewRoot.Length == 0);

                string emptyTarget = Path.Combine(shotBase, "empty");
                Directory.CreateDirectory(emptyTarget);
                move.SetNewRoot(emptyTarget);
                Check("选到空文件夹后可开始（无容器时只改设置）", move.CanStart && move.StartEnabled);

                string occupied = Path.Combine(shotBase, "occupied");
                Directory.CreateDirectory(occupied);
                File.WriteAllText(Path.Combine(occupied, "keep.txt"), "x");
                move.SetNewRoot(occupied);
                Check("已有内容的文件夹不能作为新位置", !move.CanStart);
                Check("拒绝时给出原因", move.PreviewText.Contains("其它内容", StringComparison.Ordinal));

                move.SetNewRoot("");
                Check("留空回到默认位置且不再可开始", !move.CanStart &&
                    move.PreviewText.Contains("默认位置", StringComparison.Ordinal));

                // A-11 收尾 2：进度必须能看出"第几个、搬哪个文件、到几成"
                move.ApplyProgress(new ProgressInfo(2_500_000, 10_000_000, "搬迁", "机密资料.zip", 3, 8));
                Check("进度行显示第几个", move.StatusText.Contains("3/8", StringComparison.Ordinal));
                Check("进度行显示当前文件名", move.StatusText.Contains("机密资料.zip", StringComparison.Ordinal));
                Check("进度行显示百分比", move.StatusText.Contains("25%", StringComparison.Ordinal));
                Check("进度条同步到 25%", move.ProgressVisible && move.BarValue == 250);
                Check("没有批次信息时不写 0/0",
                    !MoveVaultForm.DescribeProgress(new ProgressInfo(1, 2, "校验", "a.fv"))
                        .Contains("0/0", StringComparison.Ordinal));

                // A-11 收尾 2b：中止/结束走同一条恢复路径——进度区收起、按钮复位、能立刻再来一次
                move.SetNewRoot(emptyTarget);
                move.ApplyProgress(new ProgressInfo(1, 2, "搬迁", "a.fv", 1, 2));
                typeof(MoveVaultForm).GetMethod("EndBusy", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(move, null);
                Check("搬迁结束后进度区收起", !move.ProgressVisible);
                Check("搬迁结束后取消按钮复位",
                    move.CancelButtonControl.Text == "取消" && move.CancelButtonControl.Enabled);
                Check("搬迁结束后输入框恢复可用", move.PathBoxEnabled);
                Check("搬迁结束后可以立即再次开始", move.StartEnabled);

                // 中止/失败：结论必须留在界面上（不能只剩一个空界面），且能马上重来
                MoveVaultForm.SkipResultDialogs = true;
                try
                {
                    typeof(MoveVaultForm).GetMethod("ShowMoveFailure", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(move, new object[]
                        {
                            new MoveResult { Ok = false, Cancelled = true, SafeToRetry = true, Message = "已取消：数据仍在原来的位置。" }
                        });
                }
                finally
                {
                    MoveVaultForm.SkipResultDialogs = false;
                }
                Check("中止后进度区重新点亮", move.ProgressVisible);
                Check("中止后结论留在界面上",
                    move.StatusText.Contains("已取消", StringComparison.Ordinal) &&
                    move.StatusText.Contains("位置没有变化", StringComparison.Ordinal));

                // A-11 收尾 3：最小窗口下底部按钮不重叠、都在底栏内、输入框仍可用
                move.Size = move.MinimumSize;
                move.PerformLayout();
                var startBtn = move.StartButtonControl;
                var cancelBtn = move.CancelButtonControl;
                Check("最小窗口下开始/取消不重叠", !startBtn.Bounds.IntersectsWith(cancelBtn.Bounds));
                Check("最小窗口下两个按钮都在底栏内",
                    startBtn.Parent != null &&
                    startBtn.Parent.ClientRectangle.Contains(startBtn.Bounds) &&
                    startBtn.Parent.ClientRectangle.Contains(cancelBtn.Bounds));
                Check("最小窗口下位置输入框仍可用", move.PathBoxWidth >= 120);
            }

            // A-11 收尾 1c：自定义位置下「恢复默认」恢复可点，点一下就能搬回默认布局
            string customRoot = Path.Combine(shotBase, "custom");
            Directory.CreateDirectory(customRoot);
            Check("切到自定义位置成功", svc.MoveVaultRoot(customRoot).Ok);
            using (var moveBack = new MoveVaultForm(svc))
            {
                moveBack.PumpUntilPreviewIdle();
                moveBack.CreateControl();
                moveBack.PerformLayout();
                Check("自定义位置时恢复默认可点", moveBack.ResetEnabled);
                Check("自定义位置时不显示已是默认的提示", moveBack.ResetHint.Length == 0);
                moveBack.SetNewRoot(customRoot);
                Check("指向当前所在的自定义位置时不给可开始",
                    !moveBack.CanStart && !moveBack.StartEnabled);
                moveBack.ResetToDefault();
                Check("点恢复默认后可以搬回默认布局",
                    moveBack.NewRoot.Length == 0 && moveBack.CanStart && moveBack.StartEnabled);
            }
            Check("搬回默认布局成功", svc.MoveVaultRoot("").Ok);
            var helpMenu = form.MainMenuStrip?.Items.OfType<ToolStripMenuItem>()
                .FirstOrDefault(x => (x.Text ?? "").Contains("帮助", StringComparison.Ordinal));
            Check("帮助菜单包含卸载与清理向导",
                helpMenu != null && helpMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("卸载与清理向导", StringComparison.Ordinal)));
            Check("帮助菜单包含检查更新（A-09，默认不联网）",
                helpMenu != null && helpMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("检查更新", StringComparison.Ordinal)));
            var badFeed = UpdateCheck.CheckFromFeed("http://example.com/feed/", "-----BEGIN PUBLIC KEY-----", "2.10.0");
            Check("非 https 更新源被拒绝且不发起请求",
                !badFeed.Ok && badFeed.Url == null && badFeed.Headline.Contains("不可用", StringComparison.Ordinal));

            var list = (ListView)typeof(MainForm)
                .GetField("_list", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(form)!;
            Check("列表 7 列（含保护方式与备注）", list.Columns.Count == 7 &&
                list.Columns.Cast<ColumnHeader>().Any(c => c.Text.Contains("保护方式", StringComparison.Ordinal)) &&
                list.Columns.Cast<ColumnHeader>().Any(c => c.Text.Contains("备注", StringComparison.Ordinal)));
            Check("列表支持多选（Q-07 批量）", list.MultiSelect);
            Check("初始 0 行", list.Items.Count == 0);

            // A-10：空列表引导卡 + 状态栏「怎么找回？」（必须在隐藏任何项目之前检查）
            var emptyGuide = (Panel)typeof(MainForm)
                .GetField("_emptyGuide", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(form)!;
            Check("空列表显示新手引导卡", form.EmptyGuideShown);
            Check("引导卡说明怎么取回",
                AllControls(emptyGuide).OfType<Label>().Any(l =>
                    l.Text.Contains("恢复原位", StringComparison.Ordinal)));
            var strip = form.Controls.OfType<StatusStrip>().FirstOrDefault();
            Check("状态栏提供怎么找回入口",
                strip != null && strip.Items.OfType<ToolStripStatusLabel>().Any(i =>
                    (i.Text ?? "").Contains("找回", StringComparison.Ordinal)));

            string f = Path.Combine(src, "机密 文件.txt");
            File.WriteAllText(f, "secret-content");
            Check("隐藏成功", svc.Hide(f).Ok);

            typeof(MainForm).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).First(m => m.Name == "RefreshList" && m.GetParameters().Length == 0)
                .Invoke(form, null);
            Check("刷新生效 1 行", list.Items.Count == 1);
            Check("首行名称正确", list.Items[0].Text == "机密 文件.txt");
            Check("首行类型为文件", list.Items[0].SubItems[2].Text == "文件");
            Check("首行保护方式为已隐藏", list.Items[0].SubItems[1].Text == "已隐藏");
            Check("首行原路径正确", string.Equals(list.Items[0].SubItems[4].Text, f, StringComparison.OrdinalIgnoreCase));

            // 视觉层升级：自绘列表 + 空态与列表互斥 + 过滤刷新保留选中
            Check("列表为自绘列表", list is UiListView);
            Check("自绘列表已开启 OwnerDraw 且无网格线", ((UiListView)list).OwnerDraw && !list.GridLines);

            // 搜索过滤走内存路径（RefreshList(false)）：不重读磁盘、结果即时
            var search = (UiTextBox)typeof(MainForm)
                .GetField("_search", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(form)!;
            void FilterNow()
            {
                typeof(MainForm)
                    .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
                    .First(m => m.Name == "RefreshList" && m.GetParameters().Length == 1)
                    .Invoke(form, new object?[] { false });
            }

            search.Text = "机密";
            FilterNow();
            Check("内存过滤命中 1 行", list.Items.Count == 1);
            search.Text = "不存在的关键词";
            FilterNow();
            Check("过滤无结果时清空列表", list.Items.Count == 0);
            Check("过滤无结果时显示空态卡", form.EmptyGuideShown);
            search.Text = "";
            FilterNow();
            Check("清空搜索恢复全部", list.Items.Count == 1 && !form.EmptyGuideShown);

            var anyModal = typeof(MainForm).GetMethod("AnyModalDialogOpen",
                BindingFlags.NonPublic | BindingFlags.Instance);
            Check("无模态窗口时不拦截闲置锁定",
                anyModal != null && (bool)anyModal.Invoke(form, null)! == false);

            using (var probeHost = new Form { BackColor = Theme.Bg })
            {
                var transparentChild = new UiButton { Text = "x" };
                probeHost.Controls.Add(transparentChild);
                Check("透明父级也能解析出不透明底色（避免自绘控件黑块）",
                    Theme.ResolveBackColor(transparentChild).A == 255);
            }

            // A-10：主界面必须有"选择文件/文件夹"入口，且不依赖资源管理器右键
            var allButtons = AllControls(form).OfType<Button>().ToList();
            Check("主界面提供选择文件入口", allButtons.Any(b => b.Text.Contains("选择文件")));
            var fileMenu = form.MainMenuStrip?.Items.OfType<ToolStripMenuItem>()
                .FirstOrDefault(x => (x.Text ?? "").Contains("文件", StringComparison.Ordinal));
            Check("文件菜单提供添加文件/文件夹入口",
                fileMenu != null && fileMenu.DropDownItems.Cast<ToolStripItem>().Any(x =>
                    (x.Text ?? "").Contains("添加文件", StringComparison.Ordinal)));

            // A-10：一站式选择对话框——先选对象、再选操作，且拒绝保险箱内部目录
            using (var picker = new AddItemsForm(null))
            {
                picker.CreateControl();
                Check("选择对话框默认隐藏模式", picker.SelectedMode == AddMode.Hide);
                Check("选择对话框空列表不能开始", !picker.CanStart);
                Check("选择对话框三种方式齐全",
                    AllControls(picker).OfType<RadioButton>().Count() == 3);

                string probe = Path.Combine(src, "picker.txt");
                File.WriteAllText(probe, "picker");
                Check("选择对话框可加入文件",
                    picker.TryAddPath(probe, out _) && picker.PathCount == 1 && picker.CanStart);

                string vaultProbe = Path.Combine(src, ".fvaulthide-u-test", "a.txt");
                Directory.CreateDirectory(Path.GetDirectoryName(vaultProbe)!);
                File.WriteAllText(vaultProbe, "vault");
                Check("选择对话框拒绝保险箱内部目录", !picker.TryAddPath(vaultProbe, out _));

                // 先把子文件加进列表、再加它的父目录：父目录会连同子项一起处理，子项应被收编而不是重复处理
                string probeDir = Path.Combine(src, "picker-dir");
                Directory.CreateDirectory(probeDir);
                string probeChild = Path.Combine(probeDir, "child.txt");
                File.WriteAllText(probeChild, "child");
                bool addedChild = picker.TryAddPath(probeChild, out _);
                int afterChild = picker.PathCount;
                bool addedParent = picker.TryAddPath(probeDir, out _);
                Check("选择对话框：后加父目录收编已列出的子项且不重复计数",
                    addedChild && addedParent && afterChild == 2 && picker.PathCount == 2 &&
                    AllControls(picker).OfType<ListView>().First().Items.Cast<ListViewItem>()
                        .Any(r => (r.Tag as string) == probeDir) &&
                    AllControls(picker).OfType<ListView>().First().Items.Cast<ListViewItem>()
                        .All(r => (r.Tag as string) != probeChild));

                // A-10 走查修复：高 DPI 下 SizeColumns 的结果曾被 ScaleExtras 二次放大，
                // 「位置」列整列被挤到可视区外（200% DPI 实机可见）。
                picker.ClientSize = new Size(900, 700);
                picker.PerformLayout();
                var pickerList = AllControls(picker).OfType<ListView>().First();
                int colSum = pickerList.Columns.Cast<ColumnHeader>().Sum(c => c.Width);
                Check("选择对话框列宽不超出可视宽度",
                    pickerList.ClientSize.Width < 80 || colSum <= pickerList.ClientSize.Width + 4);
            }

            using (var guide = new GuideForm(null))
            {
                guide.CreateControl();
                guide.PerformLayout();
                Check("找回引导页构建成功", guide.Controls.Count >= 2);
                Check("找回引导页包含藏哪了与取回步骤",
                    AllControls(guide).OfType<Label>().Any(l => l.Text.Contains("fvaulthide", StringComparison.Ordinal)) &&
                    AllControls(guide).OfType<Label>().Any(l => l.Text.Contains("恢复原位", StringComparison.Ordinal)));
            }

            string addFile = Path.Combine(src, "add-entry.txt");
            File.WriteAllText(addFile, "add-entry-content");
            var runAdd = typeof(MainForm).GetMethod("RunAdd", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var okList = new List<string>();
            var failList = new List<string>();
            var warnList = new List<string>();
            runAdd.Invoke(form, new object?[]
            {
                AddMode.Hide,
                new List<string> { addFile },
                okList, failList, warnList,
                CancellationToken.None,
                new Progress<string>(_ => { })
            });
            Check("主界面入口可完成隐藏",
                okList.Count == 1 && failList.Count == 0 && !File.Exists(addFile));

            typeof(MainForm).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance).First(m => m.Name == "RefreshList" && m.GetParameters().Length == 0)
                .Invoke(form, null);
            Check("主界面添加后列表变为 2 行", list.Items.Count == 2);
            Check("有记录后引导卡自动隐藏", !form.EmptyGuideShown);

            form.Close();

            // A-06 第二步：长操作走 await，不再用 ShowDialog/GetResult 阻塞调用线程。
            // 这里用真实消息循环验证：调用立即返回 Task、等待期间窗口仍可处理消息、结束后 owner 恢复可用。
            using (var host = new Form { Text = "async-host", Width = 320, Height = 200 })
            {
                host.Show();
                using var timer = new System.Windows.Forms.Timer { Interval = 10 };
                int ticks = 0;
                timer.Tick += (_, _) => ticks++;
                timer.Start();

                var progressTask = BusyForm.RunProgressAsync(host, "异步测试", (_, status, bytes) =>
                {
                    status.Report("正在测试…");
                    bytes.Report(new ProgressInfo(5, 10, "测试"));
                    Thread.Sleep(150);
                });
                Check("异步入口立即返回 Task", !progressTask.IsCompleted);
                Check("等待期间 owner 被临时禁用", !host.Enabled);

                while (!progressTask.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                timer.Stop();

                Check("异步进度框正常完成", progressTask.GetAwaiter().GetResult());
                Check("等待期间消息循环仍在处理（窗口不假死）", ticks > 0);
                Check("完成后 owner 恢复可用", host.Enabled);

                var cancelTask = BusyForm.RunCancellableAsync(host, "取消测试",
                    (_, _) => throw new OperationCanceledException());
                while (!cancelTask.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                Check("取消被识别为 false 而不是异常", !cancelTask.GetAwaiter().GetResult());
                Check("取消后 owner 同样恢复可用", host.Enabled);

                // 真实服务 + 真实字节进度：确认异步链路不只是能跑空动作
                string busyFile = Path.Combine(src, "async-hide.txt");
                File.WriteAllText(busyFile, "async-hide-content");
                var hideTask = BusyForm.RunProgressAsync(host, "异步隐藏",
                    (ct, _, bytes) => svc.Hide(busyFile, bytes, ct));
                while (!hideTask.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                Check("异步进度链路可完成真实隐藏",
                    hideTask.GetAwaiter().GetResult() && !File.Exists(busyFile));

                host.Close();

                // 架构守卫：这些入口必须保持 async（改回同步会在这里失败）
                bool IsAsync(string name) =>
                    typeof(MainForm).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)?
                        .GetCustomAttribute<System.Runtime.CompilerServices.AsyncStateMachineAttribute>() != null;
                Check("打开/恢复/删除/改密/重建/解锁均为异步方法",
                    new[] { "OpenSelected", "ReleaseSelectedAsync", "RestoreItems", "DeleteSelected", "ChangePassword",
                            "RebuildIndex", "LockNow", "CheckForUpdate" }.All(IsAsync));
            }

            // Q-24：入口与集成页 + 首次启动向导（全部落在临时目录，不碰真实桌面与注册表）
            string entryDir = Path.Combine(src, "entries");
            Directory.CreateDirectory(entryDir);
            string deskLink = Path.Combine(entryDir, "desktop.lnk");
            string startLink = Path.Combine(entryDir, "start.lnk");
            WizardForm.DesktopLinkOverride = deskLink;
            WizardForm.StartMenuLinkOverride = startLink;
            WizardForm.SkipShellMenuRegister = true;
            IntegrationForm.DesktopLinkOverride = deskLink;
            IntegrationForm.StartMenuLinkOverride = startLink;
            IntegrationForm.SkipShellMenuActions = true;

            using (var integ = new IntegrationForm())
            {
                integ.CreateControl();
                Check("入口页构建成功", integ.Controls.Count >= 8);
                Check("入口页初始显示未创建", integ.DesktopStatusText.Contains("未创建"));
            }

            using (var wiz = new WizardForm())
            {
                wiz.CreateControl();
                Check("向导共 5 步", wiz.StepCount == 5);
                Check("向导从第 1 步开始", wiz.CurrentStep == 0);
                wiz.Next();
                Check("向导可前进", wiz.CurrentStep == 1);
                wiz.Back();
                Check("向导可后退", wiz.CurrentStep == 0);
                for (int i = 0; i < 4; i++) wiz.Next();
                Check("向导走到最后一步并应用选择", wiz.CurrentStep == 4 && wiz.Results.Count > 0);
            }
            Check("向导创建了桌面快捷方式", File.Exists(deskLink));
            Check("向导创建了开始菜单条目", File.Exists(startLink));

            WizardForm.MarkSeen();
            Check("向导已写首次启动标记", File.Exists(AppPaths.FirstRunMarker));

            using (var integ2 = new IntegrationForm())
            {
                integ2.CreateControl();
                Check("入口页显示已创建", integ2.DesktopStatusText.Contains("已创建"));
            }

            string other = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            if (File.Exists(other))
            {
                Shortcuts.Create(deskLink, other, null, out _);
                using var integ3 = new IntegrationForm();
                integ3.CreateControl();
                Check("入口页识别指向错误的快捷方式", integ3.DesktopStatusText.Contains("需要修复"));
            }

            WizardForm.DesktopLinkOverride = null;
            WizardForm.StartMenuLinkOverride = null;
            WizardForm.SkipShellMenuRegister = false;
            IntegrationForm.DesktopLinkOverride = null;
            IntegrationForm.StartMenuLinkOverride = null;
            IntegrationForm.SkipShellMenuActions = false;

            var pwdType = typeof(PasswordForm);
            foreach (var confirm in new[] { true, false })
            {
                var ctor = pwdType.GetConstructor(
                    BindingFlags.NonPublic | BindingFlags.Instance, null,
                    new[] { typeof(string), typeof(string), typeof(bool), typeof(string) }, null)!;
                using var pf = (Form)ctor.Invoke(new object?[] { "标题", "提示", confirm, null })!;
                pf.CreateControl();
                Check($"密码框构建成功 (confirm={confirm})", pf.Controls.Count >= 5);
            }

            var lockCtor = pwdType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(string), typeof(string), typeof(bool), typeof(string), typeof(bool) }, null)!;
            using (var pfRecovery = (Form)lockCtor.Invoke(new object?[] { "标题", "提示", false, null, true })!)
            {
                pfRecovery.CreateControl();
                var buttons = pfRecovery.Controls.OfType<Button>().ToList();
                var recoverButton = buttons.FirstOrDefault(b => b.Text.Contains("密保"));
                var okButton = buttons.FirstOrDefault(b => b.Text == "确定");
                Check("解锁框提供密保找回按钮", recoverButton != null);
                Check("密保按钮与确定不重叠",
                    recoverButton != null && okButton != null &&
                    !recoverButton.Bounds.IntersectsWith(okButton.Bounds));
                Check("按钮都在客户区内",
                    buttons.Count > 0 &&
                    buttons.All(b => pfRecovery.ClientRectangle.Contains(b.Bounds)));
            }

            // A-03：同时提供两种找回方式时，三个按钮都要在客户区内且互不重叠
            var bothCtor = pwdType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(string), typeof(string), typeof(bool), typeof(string), typeof(bool), typeof(bool) },
                null)!;
            using (var pfBoth = (Form)bothCtor.Invoke(new object?[] { "标题", "提示", false, null, true, true })!)
            {
                pfBoth.CreateControl();
                var buttons = pfBoth.Controls.OfType<Button>().ToList();
                var sq = buttons.FirstOrDefault(b => b.Text.Contains("密保"));
                var rk = buttons.FirstOrDefault(b => b.Text.Contains("恢复密钥"));
                var ok = buttons.FirstOrDefault(b => b.Text == "确定");
                Check("解锁框同时提供密保与恢复密钥入口", sq != null && rk != null && ok != null);
                Check("三个找回/确定按钮互不重叠",
                    sq != null && rk != null && ok != null &&
                    !sq.Bounds.IntersectsWith(rk.Bounds) &&
                    !sq.Bounds.IntersectsWith(ok.Bounds) &&
                    !rk.Bounds.IntersectsWith(ok.Bounds));
                Check("三按钮都在客户区内",
                    new[] { sq, rk, ok }.All(b => b != null && pfBoth.ClientRectangle.Contains(b.Bounds)));
            }

            // A-03：恢复密钥的两个表单只构建不显示
            var rkShowType = typeof(RecoveryKeyForm);
            var rkShowCtor = rkShowType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null)!;
            using (var rkForm = (Form)rkShowCtor.Invoke(new object?[] { "0123-4567-89AB" })!)
            {
                rkForm.CreateControl();
                Check("恢复密钥展示页构建成功", rkForm.Controls.Count >= 8);
            }
            var rkInputType = typeof(RecoveryKeyInputForm);
            var rkInputCtor = rkInputType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null)!;
            using (var rkInput = (Form)rkInputCtor.Invoke(new object?[] { null })!)
            {
                rkInput.CreateControl();
                Check("恢复密钥找回页构建成功", rkInput.Controls.Count >= 10);
            }

            var sqType = typeof(SecurityQuestionsForm);
            var sqCtor = sqType.GetConstructor(
                BindingFlags.NonPublic | BindingFlags.Instance, null,
                new[] { typeof(bool), typeof(IReadOnlyList<int>), typeof(string) }, null)!;
            using (var setupForm = (Form)sqCtor.Invoke(new object?[] { false, null, null })!)
            {
                setupForm.CreateControl();
                Check("密保设置表单构建成功", setupForm.Controls.Count >= 10);
            }
            using (var recoverForm = (Form)sqCtor.Invoke(new object?[] { true, new[] { 0, 1, 2 }, null })!)
            {
                recoverForm.CreateControl();
                Check("密保找回表单构建成功", recoverForm.Controls.Count >= 14);
            }

            var isWeak = pwdType.GetMethod("IsWeak", BindingFlags.NonPublic | BindingFlags.Static)!;
            Check("常见口令被判定为弱", (bool)isWeak.Invoke(null, new object[] { "password1234" })!);
            Check("键盘序列被判定为弱", (bool)isWeak.Invoke(null, new object[] { "qwertyuiop12" })!);
            Check("足够长的强口令通过", !(bool)isWeak.Invoke(null, new object[] { "Correct-Horse-9Battery" })!);
            Check("首尾空格的密码被拒绝",
                !PasswordForm.ValidateNewPassword(" Correct-Horse-9 ", null, out _));
            Check("不足 6 位的密码被拒绝",
                !PasswordForm.ValidateNewPassword("Ab1!x", null, out _));
            Check("连续数字 123456 被拒绝",
                !PasswordForm.ValidateNewPassword("123456", null, out _));
            Check("6 位普通密码通过",
                PasswordForm.ValidateNewPassword("Ab3!xy", null, out _));
            Check("6 位纯数字可用",
                PasswordForm.ValidateNewPassword("482917", null, out _));
            Check("12 位以上普通密码通过",
                PasswordForm.ValidateNewPassword("Zx7-Kite-4219", null, out _));
            Check("12 位纯数字可用",
                PasswordForm.ValidateNewPassword("739184620517", null, out _));

            var strength = typeof(PasswordForm).GetMethod("EvaluateStrength",
                BindingFlags.NonPublic | BindingFlags.Static)!;
            int ScoreOf(string p)
            {
                object r = strength.Invoke(null, new object[] { p })!;
                return (int)r.GetType().GetField("Item1")!.GetValue(r)!;
            }
            Check("强度评估：短密码低分", ScoreOf("abc") <= 1);
            Check("强度评估：长密码高分", ScoreOf("Correct-Horse-9Battery") >= 3);
            Check("强度评估：弱口令被压低", ScoreOf("password1234") <= 1);

            // P1 新增页面：只构建不显示，确认布局代码不会抛异常
            foreach (var (type, args, label) in new (Type, object?[], string)[]
                     {
                         (typeof(HealthForm), new object?[] { svc }, "健康检查页"),
                         (typeof(LockManagerForm), new object?[] { svc }, "锁管理页"),
                         (typeof(UninstallForm), new object?[] { svc }, "卸载向导"),
                         (typeof(BatchResultForm), new object?[] { "标题", "概要", new List<BatchRow>() }, "批量结果页")
                     })
            {
                var ctor = type.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
                    .First(c => c.GetParameters().Length == args.Length);
                using var uiForm = (Form)ctor.Invoke(args)!;
                uiForm.CreateControl();
                Check(label + "构建成功", uiForm.Controls.Count >= 3);
            }

            UiReviewRegressionTests.Run(svc, src, Check);
            MainRowsSmoke.Run(svc, src, Check);
        }
        catch (Exception ex)
        {
            _fail++;
            Console.WriteLine("!! 异常: " + ex);
        }
        finally
        {
            TryDelete(data);
            TryDelete(src);
            TryDelete(vaultRoot);
        }

        Console.WriteLine(_fail == 0 ? "\nUI SMOKE PASS" : $"\nUI SMOKE FAIL ({_fail})");
        return _fail == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  [PASS] " + name);
        else { _fail++; Console.WriteLine("  [FAIL] " + name); }
    }

    private static IEnumerable<Control> AllControls(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var child in AllControls(c)) yield return child;
        }
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
    }
}


