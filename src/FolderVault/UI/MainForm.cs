using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace FolderVault;

internal sealed class MainForm : Form
{
    private const string EmptyTitle = "这里就是「藏起来的东西」的列表";
    private const string EmptyBody =
        "① 把文件藏起来：点左下角「＋ 选择文件 / 文件夹…」，选好后选「隐藏到保险箱」，输入主密码。\n\n" +
        "② 藏到哪去了：原位置已经没有它了，只会出现在这个列表里（资源管理器里看不到是正常的）。\n\n" +
        "③ 怎么取回：在列表里选中那一行，点下方「恢复原位」，文件就会回到原来的位置。";
    private const string EmptyFilteredTitle = "没有匹配的记录";
    private const string EmptyFilteredBody =
        "顶部搜索框还有筛选词，清空后再看。隐藏的文件不会因为搜索而消失，点「刷新」也能重新加载。";

    private IVaultService _svc;
    private readonly ListView _list = new();
    private readonly Panel _listHost = new();
    private readonly Panel _emptyGuide = new();
    private readonly Label _emptyTitle = new();
    private readonly Label _emptyBody = new();
    private Button _emptyAddButton = new();
    private readonly ToolStripStatusLabel _statusLabel = new();
    private readonly ToolStripStatusLabel _howLink = new();
    private readonly ToolStripStatusLabel _qaLink = new();
    private readonly ToolStripStatusLabel _rkLink = new();
    private readonly System.Windows.Forms.Timer _idle = new() { Interval = 5 * 60 * 1000 };
    private readonly TextBox _search = new();
    private string _sortKey = "hidden";
    private bool _sortAsc;
    private bool _busy;
    private bool _emptyGuideShown;

    /// <summary>测试用：空列表引导卡是否处于显示状态（Control.Visible 还取决于窗体本身是否已显示）。</summary>
    internal bool EmptyGuideShown => _emptyGuideShown;

    public MainForm(IVaultService svc)
    {
        _svc = svc;

        Text = "FolderVault · 文件夹保险箱";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        ClientSize = new Size(940, 540);
        MinimumSize = new Size(780, 420);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();

        // 先加列表再加搜索栏：WinForms 按加入顺序的逆序停靠，搜索栏后加才会排在列表上方，
        // 否则会被 Fill 的列表整块盖住（搜索框实际点不到）。
        BuildList();
        BuildSearchBar();
        BuildToolbar();
        BuildStatus();
        BuildMenu();

        KeyPreview = true;
        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        MouseMove += (_, _) => Touch();
        KeyDown += (_, _) => Touch();
        _list.MouseMove += (_, _) => Touch();
        _list.KeyDown += (_, _) => Touch();
        _list.SelectedIndexChanged += (_, _) => Touch();

        FormClosing += OnFormClosing;

        _idle.Tick += (_, _) => LockNow();
        _idle.Start();

        Shown += (_, _) =>
        {
            FitToWorkingArea();
            SizeColumns();
        };
        RefreshList();
        UiScale.Apply(this);
    }

    /// <summary>避免高 DPI 下默认窗口大于屏幕工作区，导致底部按钮或边缘不可见。</summary>
    private void FitToWorkingArea()
    {
        var area = Screen.FromControl(this).WorkingArea;
        int maxWidth = Math.Max(600, area.Width - 24);
        int maxHeight = Math.Max(360, area.Height - 24);
        if (Width <= maxWidth && Height <= maxHeight) return;

        Size = new Size(Math.Min(Width, maxWidth), Math.Min(Height, maxHeight));
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    // ---------- UI ----------

    /// <summary>Q-17：顶部搜索框，按 名称/原位置/备注 即时过滤。</summary>
    private void BuildSearchBar()
    {
        var panel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 38,
            Padding = new Padding(12, 7, 12, 5),
            BackColor = Color.FromArgb(250, 250, 250)
        };

        var label = new Label
        {
            Text = "搜索",
            AutoSize = true,
            Location = new Point(12, 11),
            ForeColor = Color.FromArgb(90, 90, 90)
        };

        _search.Location = new Point(52, 7);
        _search.Width = 260;
        _search.PlaceholderText = "名称 / 原位置 / 备注（空格分隔多个关键词）";
        _search.TextChanged += (_, _) => RefreshList();

        var hint = new Label
        {
            Text = "点列标题可排序",
            AutoSize = true,
            Location = new Point(324, 11),
            ForeColor = Color.FromArgb(150, 150, 150)
        };

        panel.Controls.AddRange(new Control[] { label, _search, hint });
        Controls.Add(panel);
    }

    private void BuildList()
    {
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = true;
        _list.GridLines = false;
        _list.HideSelection = false;
        _list.Columns.Add("名称", 220);
        _list.Columns.Add("类型", 70);
        var sizeColumn = _list.Columns.Add("大小", 90, HorizontalAlignment.Right);
        sizeColumn.TextAlign = HorizontalAlignment.Center;
        _list.Columns.Add("原位置", 380);
        _list.Columns.Add("隐藏时间", 140);
        _list.Columns.Add("备注", 140);
        _list.ColumnClick += OnColumnClick;
        _list.DoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += OnListKeyDown;
        _list.Resize += (_, _) => SizeColumns();
        // Q-07：支持把文件/文件夹直接拖进主界面
        _list.AllowDrop = true;
        _list.DragEnter += OnDragEnter;
        _list.DragDrop += OnDragDrop;

        // A-10：列表为空时在同一区域显示新手引导卡（盖在列表上，不改变停靠顺序）
        BuildEmptyGuide();
        _listHost.Dock = DockStyle.Fill;
        _listHost.Controls.Add(_emptyGuide);
        _listHost.Controls.Add(_list);
        Controls.Add(_listHost);
        SizeColumns();
    }

    /// <summary>A-10：空列表引导卡——第一次用的人不点菜单也知道文件藏哪了、怎么取回。</summary>
    private void BuildEmptyGuide()
    {
        _emptyGuide.Dock = DockStyle.Fill;
        _emptyGuide.BackColor = Color.White;
        _emptyGuide.Visible = false;
        _emptyGuide.AllowDrop = true;
        _emptyGuide.DragEnter += OnDragEnter;
        _emptyGuide.DragDrop += OnDragDrop;

        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 1,
            BackColor = Color.White
        };
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var card = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 4,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.None,
            BackColor = Color.White
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 4; i++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _emptyTitle.AutoSize = true;
        _emptyTitle.Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
        _emptyTitle.ForeColor = Color.FromArgb(40, 40, 40);
        _emptyTitle.Text = EmptyTitle;
        _emptyTitle.Margin = new Padding(0, 0, 0, 10);

        _emptyBody.AutoSize = true;
        _emptyBody.MaximumSize = new Size(640, 0);
        _emptyBody.ForeColor = Color.FromArgb(70, 70, 70);
        _emptyBody.Text = EmptyBody;
        _emptyBody.Margin = new Padding(0, 0, 0, 14);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 12)
        };
        _emptyAddButton = ActionButton("＋ 选择文件 / 文件夹…", () => ShowAddDialog());
        _emptyAddButton.Margin = new Padding(0, 2, 10, 2);
        var guideButton = ActionButton("看详细步骤（藏哪了 / 怎么找回）",
            () => GuideForm.Show(this, () => ShowAddDialog()));
        guideButton.Margin = new Padding(0, 2, 0, 2);
        actions.Controls.Add(_emptyAddButton);
        actions.Controls.Add(guideButton);

        var foot = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(640, 0),
            Font = new Font("Microsoft YaHei UI", 8.5F),
            ForeColor = Color.FromArgb(150, 150, 150),
            Text = AppPaths.VaultLocationHint() + "，请不要手动删除或改名。"
        };

        card.Controls.Add(_emptyTitle, 0, 0);
        card.Controls.Add(_emptyBody, 0, 1);
        card.Controls.Add(actions, 0, 2);
        card.Controls.Add(foot, 0, 3);
        outer.Controls.Add(card, 0, 0);
        _emptyGuide.Controls.Add(outer);
    }

    /// <summary>按可用宽度分配列宽，避免高 DPI 或窄窗口下表头被截断。</summary>
    private void SizeColumns()
    {
        if (_list.Columns.Count < 6) return;
        int width = _list.ClientSize.Width;
        if (width <= 20) return;

        int typeW = Math.Max(
            TextRenderer.MeasureText("类型", _list.Font).Width,
            TextRenderer.MeasureText("文件夹 · 密码", _list.Font).Width) + 24;
        int sizeW = TextRenderer.MeasureText("大小", _list.Font).Width + 72;
        int timeW = Math.Max(
            TextRenderer.MeasureText("隐藏时间", _list.Font).Width,
            TextRenderer.MeasureText("2026-11-29 23:59", _list.Font).Width) + 24;
        int noteW = Math.Max(TextRenderer.MeasureText("备注", _list.Font).Width + 60, 120);
        int nameMin = TextRenderer.MeasureText("名称", _list.Font).Width + 80;
        int origMin = TextRenderer.MeasureText("原位置", _list.Font).Width + 100;

        int remaining = Math.Max(160, width - typeW - sizeW - timeW - noteW - 20);
        int nameW = Math.Max(nameMin, remaining * 35 / 100);
        int origW = Math.Max(origMin, remaining - nameW);

        int overflow = nameW + typeW + sizeW + origW + timeW + noteW - width;
        if (overflow > 0) origW = Math.Max(80, origW - overflow);

        _list.Columns[0].Width = nameW;
        _list.Columns[1].Width = typeW;
        _list.Columns[2].Width = sizeW;
        _list.Columns[3].Width = origW;
        _list.Columns[4].Width = timeW;
        _list.Columns[5].Width = noteW;
    }

    /// <summary>Q-17：点列标题排序，同一列再点切换升降序。</summary>
    private void OnColumnClick(object? sender, ColumnClickEventArgs e)
    {
        string key = e.Column switch
        {
            0 => "name",
            1 => "type",
            2 => "size",
            3 => "original",
            5 => "note",
            _ => "hidden"
        };
        (_sortKey, _sortAsc) = ItemQuery.NextSort(_sortKey, _sortAsc, key);
        RefreshList();
    }

    private void BuildToolbar()
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(12, 10, 12, 10),
            Margin = new Padding(0),
            BackColor = Color.FromArgb(248, 248, 248)
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var normal = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        normal.Controls.Add(ActionButton("打开", OpenSelected));
        normal.Controls.Add(ActionButton("恢复原位", RestoreSelected));
        normal.Controls.Add(ActionButton("刷新", RefreshList));

        // A-10：核心功能必须在主界面有入口，而且第一步就是"选文件"，不是先选操作
        // （Win11 还把右键菜单折叠在"显示更多选项"里，不能只依赖它）
        var addBtn = ActionButton("＋ 选择文件 / 文件夹…", () => ShowAddDialog());
        addBtn.Margin = new Padding(0, 2, 16, 2);
        normal.Controls.Add(addBtn);
        normal.Controls.SetChildIndex(addBtn, 0);

        // 危险操作单独放在右侧，避免和日常操作误点
        var danger = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        danger.Controls.Add(ActionButton("移除失效记录", PurgeMissingRecord));
        danger.Controls.Add(ActionButton("彻底删除", DeleteSelected));
        if (danger.Controls.Count > 0)
            danger.Controls[danger.Controls.Count - 1].Margin = new Padding(0, 2, 0, 2);

        bar.Controls.Add(normal, 0, 0);
        bar.Controls.Add(danger, 1, 0);
        Controls.Add(bar);
    }

    private static Button ActionButton(string text, Action handler)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(88, 32),
            Margin = new Padding(0, 2, 8, 2),
            FlatStyle = FlatStyle.System
        };
        b.Click += (_, _) => handler();
        return b;
    }

    // ---------- A-10 选择文件 / 文件夹 ----------

    /// <summary>
    /// 主界面唯一入口：先选文件/文件夹，再决定隐藏、加密码还是只锁定。
    /// 对话框期间暂停闲置锁定，避免后台清屏后对话框还在继续操作。
    /// </summary>
    private async void ShowAddDialog(List<string>? initial = null)
    {
        if (_busy) return;
        Touch();

        _idle.Stop();
        try
        {
            var request = AddItemsForm.Show(this, initial);
            if (request is not { } picked) return;

            // 只锁定不写索引；隐藏/加密前必须先确认索引可用
            if (picked.Mode != AddMode.LockOnly && !await EnsureIndexReady()) return;
            await RunAddFlow(picked.Mode, picked.Paths);
        }
        finally
        {
            if (!_busy) _idle.Start();
        }
    }

    private async Task RunAddFlow(AddMode mode, List<string> targets)
    {
        if (targets.Count == 0) return;

        string modeName = ModeName(mode);
        string list = string.Join("\n",
            targets.Take(8).Select(p => "  · " + Path.GetFileName(p.TrimEnd('\\'))));
        if (targets.Count > 8) list += "\n  …共 " + targets.Count + " 项";

        if (MessageBox.Show(
                $"即将{modeName}以下 {targets.Count} 项：\n\n{list}\n\n{ModeExplain(mode)}\n\n继续吗？",
                "添加到保险箱", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1) != DialogResult.OK)
            return;

        var ok = new List<string>();
        var fail = new List<string>();
        var warnings = new List<string>();

        bool completed = await RunBusyCancellableAsync($"正在{modeName}…", (ct, progress) =>
            RunAdd(mode, targets, ok, fail, warnings, ct, progress));

        RefreshList();

        var lines = new List<string>();
        if (!completed) lines.Add("操作已取消：已完成的项会保留，未完成的项保持原样。");
        if (ok.Count > 0)
        {
            lines.Add($"成功 {ok.Count} 项：\n" + string.Join("\n", ok.Take(10)));
            // A-10：成功之后第一件事是讲清楚"东西去哪了、怎么拿回来"
            lines.Add(mode switch
            {
                AddMode.Hide => "隐藏的文件都在本窗口的列表里。想取回：选中它 → 点下方「恢复原位」。",
                AddMode.ProtectInPlace => "原位置现在是「名字.fvlock」。想还原：双击查看，或在这里选中后点「恢复原位」。",
                _ => "锁定只防误删，文件仍在原处；要修改请先右键「解除防误删锁定」。"
            });
        }
        if (fail.Count > 0) lines.Add($"失败 {fail.Count} 项：\n" + string.Join("\n", fail.Take(10)));
        if (warnings.Count > 0) lines.Add("注意：\n" + string.Join("\n", warnings.Distinct().Take(5)));
        if (lines.Count == 0) lines.Add("没有处理任何项目。");

        MessageBox.Show(string.Join("\n\n", lines), "添加到保险箱",
            MessageBoxButtons.OK, fail.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>执行添加（不含任何对话框），UI 与自动化测试共用。</summary>
    private void RunAdd(AddMode mode, List<string> targets,
        List<string> ok, List<string> fail, List<string> warnings,
        CancellationToken ct, IProgress<string> progress)
    {
        int done = 0;
        foreach (var p in targets)
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(p.TrimEnd('\\'));
            progress.Report($"正在处理 {++done}/{targets.Count}：{name}");

            if (mode == AddMode.LockOnly)
            {
                var lr = FileLock.Lock(p);
                if (lr.Ok)
                {
                    ok.Add(name);
                    // Q-19：登记到加密台账，卸载向导与「锁管理」页才能找到它
                    try
                    {
                        _svc.RegisterLock(p, Directory.Exists(p), lr.OriginalAttributes);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add("已锁定，但没能记入台账（以后可在锁管理页手工解除）：" + ex.Message);
                    }
                }
                else fail.Add(name + " —— " + lr.Message);
                continue;
            }

            HideResult r = mode == AddMode.Hide ? _svc.Hide(p, ct: ct) : _svc.ProtectInPlace(p, ct: ct);
            if (r.Ok) ok.Add(name);
            else fail.Add(name + " —— " + r.Message);
            warnings.AddRange(r.Warnings);
        }
    }

    private static string ModeName(AddMode mode) => mode switch
    {
        AddMode.Hide => "隐藏到保险箱",
        AddMode.ProtectInPlace => "原地加密",
        _ => "锁定防误删"
    };

    private static string ModeExplain(AddMode mode) => mode switch
    {
        AddMode.Hide => "原位置不再有它，只有本程序输入主密码才能打开或取回。",
        AddMode.ProtectInPlace => "文件留在原目录，但会变成同名的 .fvlock，必须输入主密码才能查看。",
        _ => "只防止误删/误改，内容仍可正常打开（不加密）。"
    };

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = !_busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (_busy) return;
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        Touch();
        var list = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (list.Count == 0) return;
        ShowAddDialog(list);
    }

    private void BuildStatus()
    {
        var strip = new StatusStrip { SizingGrip = false };
        _statusLabel.Text = "";

        _qaLink.Text = "未设置密保问题，点击设置";
        _qaLink.ToolTipText = "打开「设置密保问题」窗口";
        _qaLink.IsLink = true;
        _qaLink.Visible = false;
        _qaLink.Click += (_, _) => ConfigureSecurityQuestions();

        // A-10：常驻找回入口，新手不用翻菜单也知道文件藏哪了
        _howLink.Text = "怎么找回？";
        _howLink.ToolTipText = "查看：隐藏的文件在哪、怎么恢复原位（含图文步骤）";
        _howLink.IsLink = true;
        _howLink.Click += (_, _) => GuideForm.Show(this, () => ShowAddDialog());

        // A-03：忘记主密码时最可靠的后路，值得在状态栏常驻提醒
        _rkLink.Text = "未设置恢复密钥，点击设置";
        _rkLink.ToolTipText = "生成一张 12 位恢复密钥，忘记主密码时用它重置";
        _rkLink.IsLink = true;
        _rkLink.Visible = false;
        _rkLink.Click += (_, _) => ConfigureRecoveryKey();

        strip.Items.Add(_statusLabel);
        strip.Items.Add(new ToolStripStatusLabel { Spring = true });
        strip.Items.Add(_howLink);
        strip.Items.Add(_rkLink);
        strip.Items.Add(_qaLink);
        Controls.Add(strip);
    }

    private void BuildMenu()
    {
        var menu = new MenuStrip();

        var file = new ToolStripMenuItem("文件(&F)");
        file.DropDownItems.Add("添加文件/文件夹(&A)…", null, (_, _) => ShowAddDialog());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("刷新(&R)", null, (_, _) => RefreshList());
        file.DropDownItems.Add("立即锁定(&L)", null, (_, _) => LockNow());
        file.DropDownItems.Add("打开数据目录(&D)", null, (_, _) => OpenDataFolder());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("退出(&X)", null, (_, _) => Close());

        var act = new ToolStripMenuItem("操作(&A)");
        act.DropDownItems.Add("打开(&O)", null, (_, _) => OpenSelected());
        act.DropDownItems.Add("取消加密 / 恢复原位(&R)", null, (_, _) => RestoreSelected());
        act.DropDownItems.Add("彻底删除(&D)", null, (_, _) => DeleteSelected());
        act.DropDownItems.Add("移除失效记录(&M)", null, (_, _) => PurgeMissingRecord());
        act.DropDownItems.Add(new ToolStripSeparator());
        act.DropDownItems.Add("编辑备注(&N)…", null, (_, _) => EditNote());
        act.DropDownItems.Add("复制原路径(&C)", null, (_, _) => CopyPath());

        var tools = new ToolStripMenuItem("工具(&T)");
        tools.DropDownItems.Add("注册右键菜单(&G)", null, (_, _) => RegisterMenu());
        tools.DropDownItems.Add("注销右键菜单(&U)", null, (_, _) => UnregisterMenu());
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add("修改主密码(&P)", null, (_, _) => ChangePassword());
        tools.DropDownItems.Add("设置/更新密保问题(&S)", null, (_, _) => ConfigureSecurityQuestions());
        tools.DropDownItems.Add("设置恢复密钥(&Y)…", null, (_, _) => ConfigureRecoveryKey());
        tools.DropDownItems.Add("从容器重建索引(&B)", null, (_, _) => _ = RebuildIndex());
        tools.DropDownItems.Add("更改保险箱数据位置(&R)…", null, (_, _) => ShowMoveVaultRoot());
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add("扫描并登记 .fvlock(&L)…", null, (_, _) => ScanProtected());
        tools.DropDownItems.Add("清理离线磁盘/失效登记(&V)…", null, (_, _) => DiscardUnavailable());
        tools.DropDownItems.Add("撤销上次清理(&U)…", null, (_, _) => UndoLastDiscard());
        tools.DropDownItems.Add("导出诊断信息(&D)…", null, (_, _) => ExportDiagnostics());
        tools.DropDownItems.Add("入口与集成(&I)…", null, (_, _) => ShowIntegration());
        tools.DropDownItems.Add("处理恢复日志冲突(&C)…", null, (_, _) => QuarantineJournals());
        tools.DropDownItems.Add("防误删锁管理(&K)…", null, (_, _) => ShowLockManager());
        tools.DropDownItems.Add("健康检查(&H)…", null, (_, _) => HealthForm.Show(this, _svc));
        tools.DropDownItems.Add("环境体检(&N)…", null, (_, _) => EnvironmentForm.ShowFor(this));
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add("导出配置恢复副本(&E)…", null, (_, _) => ExportConfigBackup());
        tools.DropDownItems.Add("从恢复副本导入(&M)…", null, (_, _) => ImportConfigBackup());
        tools.DropDownItems.Add("打开恢复日志目录(&J)", null, (_, _) => OpenJournalFolder());

        var help = new ToolStripMenuItem("帮助(&H)");
        help.DropDownItems.Add("隐藏的文件在哪 / 怎么找回(&W)…", null,
            (_, _) => GuideForm.Show(this, () => ShowAddDialog()));
        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add("检查更新(&C)…", null, (_, _) => CheckForUpdate());
        help.DropDownItems.Add(new ToolStripSeparator());
        help.DropDownItems.Add("使用说明(&H)", null, (_, _) => ShowHelp());
        help.DropDownItems.Add("卸载与清理向导(&U)…", null, (_, _) => ShowUninstall());
        help.DropDownItems.Add("关于(&A)", null, (_, _) => ShowAbout());

        menu.Items.AddRange(new ToolStripItem[] { file, act, tools, help });
        Controls.Add(menu);
        MainMenuStrip = menu;
    }

    private void Touch()
    {
        if (_busy) return;
        _idle.Stop();
        _idle.Start();
    }

    /// <summary>退出前让用户决定是否保留仍打开的临时明文副本，避免吞掉未保存的编辑。</summary>
    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy) return; // 后台操作失败触发的自动退出不打断

        var open = VaultService.ListOwnOpenDirs();
        if (open.Count > 0)
        {
            string list = string.Join("\n", open.Take(5));
            if (open.Count > 5) list += "\n…";

            var choice = MessageBox.Show(
                $"仍有 {open.Count} 个打开的临时明文副本：\n\n{list}\n\n" +
                "退出后会自动删除这些副本；如果其中还有未保存的修改（例如仍在编辑器里改），这些修改会丢失。\n\n" +
                "是：保留副本并退出（可稍后手动删除）\n" +
                "否：删除副本并退出\n" +
                "取消：返回程序",
                "FolderVault", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button1);

            if (choice == DialogResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (choice == DialogResult.Yes)
            {
                VaultService.KeepOpenDirs(open);
                return;
            }
        }

        VaultService.CleanupLeftovers();
    }

    private async Task RunBusyAsync(string text, Action work)
    {
        _busy = true;
        _idle.Stop();
        try
        {
            await BusyForm.RunAsync(this, text, work);
        }
        finally
        {
            _busy = false;
            Touch();
        }
    }

    /// <summary>可取消的后台操作；返回 false 表示用户取消。</summary>
    private async Task<bool> RunBusyCancellableAsync(string text,
        Action<CancellationToken, IProgress<string>> work)
    {
        _busy = true;
        _idle.Stop();
        try
        {
            return await BusyForm.RunCancellableAsync(this, text, work);
        }
        finally
        {
            _busy = false;
            Touch();
        }
    }

    /// <summary>Q-12：带真实字节进度的可取消操作；返回 false 表示用户取消。</summary>
    private async Task<bool> RunBusyProgressAsync(string text,
        Action<CancellationToken, IProgress<string>, IProgress<ProgressInfo>> work)
    {
        _busy = true;
        _idle.Stop();
        try
        {
            return await BusyForm.RunProgressAsync(this, text, work);
        }
        finally
        {
            _busy = false;
            Touch();
        }
    }

    /// <summary>闲置超时后清屏并重新验证密码。</summary>
    private async void LockNow()
    {
        _idle.Stop();
        if (_busy) { _idle.Start(); return; }

        Audit.Log("lock", "idle");
        _list.Items.Clear();
        _statusLabel.Text = "已锁定";
        _qaLink.Visible = false;
        _rkLink.Visible = false;

        bool hasQuestions = VaultService.TryGetSecurityQuestionIds(out _);
        bool hasRecoveryKey = VaultService.TryGetRecoveryKeyConfigured();
        string? error = "已闲置 5 分钟，请重新输入主密码。";
        int attempt = 0;
        int recoveryCancels = 0;

        // 与启动解锁一致：3 次机会，避免一次手滑就丢掉未保存的工作。
        while (attempt < 3)
        {
            string? pwd = PasswordForm.AskUnlock(error, hasQuestions, hasRecoveryKey, out UnlockRecovery recovery);
            if (recovery != UnlockRecovery.None)
            {
                var recovered = recovery == UnlockRecovery.RecoveryKey
                    ? RecoveryKeyForm.TryRecoverPassword()
                    : SecurityQuestionsForm.TryRecoverPassword();
                if (recovered != null)
                {
                    _svc.Forget();
                    _svc = recovered;
                    RefreshList();
                    _idle.Start();
                    return;
                }
                if (++recoveryCancels >= 3) { Close(); return; }
                error = "密码找回未完成，请输入主密码。";
                continue;
            }
            if (pwd == null) { Close(); return; }

            VaultService? svc = null;
            try
            {
                await BusyForm.RunAsync(this, "正在解锁…", () => svc = VaultService.TryUnlock(pwd));
            }
            catch (Exception ex)
            {
                MessageBox.Show("解锁失败：" + ex.Message, "FolderVault",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                Close();
                return;
            }

            if (svc != null)
            {
                _svc.Forget(); // 抹掉旧密钥；旧服务实例也会永久失效
                _svc = svc;
                RefreshList();
                _idle.Start();
                return;
            }

            attempt++;
            if (attempt >= 3)
            {
                MessageBox.Show("密码错误次数过多，程序将退出。\n\n" +
                                "如果确实记不清了，重新启动后可以点「用恢复密钥找回」或「使用密保问题找回」" +
                                "（前提是设置过其中一种）。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                Close();
                return;
            }

            error = $"密码不正确。还可以再试 {3 - attempt} 次，用完程序会退出。";
            await Task.Delay(300 + (attempt - 1) * 500);
        }
    }

    // ---------- 数据 ----------

    private void RefreshList()
    {
        string? refreshError = null;
        try
        {
            // 必须重读磁盘：另一个 --hide 进程可能刚提交了新记录。
            // 索引锁等待上限是 3 秒（见 RefreshFromDisk），配合等待光标，避免看起来像卡死。
            UseWaitCursor = true;
            _svc.RefreshFromDisk();
        }
        catch (Exception ex)
        {
            refreshError = ex.Message;
        }
        finally
        {
            UseWaitCursor = false;
        }

        _list.BeginUpdate();
        _list.Items.Clear();
        // Q-17：搜索 + 排序（默认按隐藏时间倒序）
        var visible = ItemQuery.Apply(_svc.Items, _search.Text, _sortKey, _sortAsc);
        foreach (var it in visible)
        {
            var row = new ListViewItem(it.Name) { Tag = it };
            string type = it.IsDirectory ? "文件夹" : "文件";
            if (it.Protected) type += " · 密码";
            row.SubItems.Add(type);
            row.SubItems.Add(it.IsDirectory ? FormatSize(it.Size) + "*" : FormatSize(it.Size));
            row.SubItems.Add(it.OriginalPath);
            row.SubItems.Add(it.HiddenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            row.SubItems.Add(it.Note);
            if (!File.Exists(it.ContainerPath))
            {
                row.ForeColor = Color.Firebrick;
                row.SubItems[3].Text = it.OriginalPath + "   [容器缺失]";
            }
            _list.Items.Add(row);
        }
        _list.EndUpdate();

        if (refreshError != null)
        {
            _statusLabel.Text = "刷新失败：" + refreshError;
            if (Visible) Error("刷新失败：" + refreshError);
        }
        else
        {
            string filter = visible.Count == _svc.Items.Count
                ? ""
                : $"（已筛选，共 {_svc.Items.Count} 项）";
            _statusLabel.Text = $"显示 {visible.Count} 项{filter} · 已解锁";
        }

        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
        // 之前只在设置完成后重新计算，导致「未设置恢复密钥」的提醒初始永远不显示
        _rkLink.Visible = !VaultService.TryGetRecoveryKeyConfigured();

        // A-10：空列表时给第一次用的人一张"藏哪了 / 怎么取回"的引导卡
        bool filtered = !string.IsNullOrWhiteSpace(_search.Text);
        _emptyTitle.Text = filtered ? EmptyFilteredTitle : EmptyTitle;
        _emptyBody.Text = filtered ? EmptyFilteredBody : EmptyBody;
        _emptyAddButton.Visible = !filtered;
        _emptyGuideShown = visible.Count == 0;
        _emptyGuide.Visible = _emptyGuideShown;
        if (_emptyGuideShown) _emptyGuide.BringToFront();
    }

    private VaultItem? Selected()
    {
        if (_list.SelectedItems.Count == 0) return null;
        return _list.SelectedItems[0].Tag as VaultItem;
    }

    /// <summary>Q-07：当前选中的全部条目（按列表顺序）。</summary>
    private List<VaultItem> SelectedItems() =>
        _list.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as VaultItem)
            .Where(i => i != null)
            .Select(i => i!)
            .ToList();

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.0} {units[i]}";
    }

    // ---------- 动作 ----------

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; }
        else if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
        else if (e.KeyCode == Keys.F5) { RefreshList(); e.Handled = true; }
    }

    private async void OpenSelected()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!await EnsureContainerPresent(item, "打开")) return;

        string path = "";
        bool isDir = false;

        try
        {
            // Q-12/Q-14：可取消 + 真实进度；目录流式解压，不再落 data.tar
            bool completed = await RunBusyProgressAsync("正在解密并打开…",
                (ct, _, bytes) => path = _svc.Open(item, out isDir, bytes, ct));
            if (!completed)
            {
                _statusLabel.Text = "已取消打开";
                Info("已取消打开。容器与索引保持原样，临时明文已清理。");
                return;
            }
            VaultService.Launch(path, isDir);
            _statusLabel.Text = "已打开：" + item.Name + "（临时副本，退出后会清理）";
        }
        catch (Exception ex)
        {
            Error(ex, "打开");
        }
    }

    private async void RestoreSelected()
    {
        var picked = SelectedItems();
        if (picked.Count == 0) { Info("请先选中一项。"); return; }
        if (picked.Count > 1) { await BatchRestore(picked); return; }

        var item = picked[0];
        if (!await EnsureIndexReady()) return;
        if (!await EnsureContainerPresent(item, "恢复")) return;

        if (MessageBox.Show(item.Protected
                    ? $"取消加密「{item.Name}」？\n\n会还原为原文件，并删除 .fvlock：\n{item.OriginalPath}"
                    : $"把「{item.Name}」放回原位？\n\n{item.OriginalPath}",
                item.Protected ? "取消加密" : "恢复原位",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        Cursor = Cursors.WaitCursor;
        try
        {
            RestoreResult? result = null;
            bool completed = await RunBusyProgressAsync("正在解密并还原…",
                (ct, _, bytes) => result = _svc.Restore(item, bytes, ct));
            if (!completed)
            {
                _statusLabel.Text = "已取消恢复";
                Info("已取消恢复。容器与索引保持原样，未写入半截明文。");
                return;
            }

            RefreshList();
            bool renamed = result != null &&
                           !string.Equals(result.Path, item.OriginalPath, StringComparison.OrdinalIgnoreCase);
            _statusLabel.Text = renamed ? "已恢复（原位置占用，已改名）" : "已恢复：" + item.Name;

            if (renamed)
            {
                // 自动改名是防覆盖的正确答案，但用户容易以为"恢复失败了"或"覆盖了原文件"
                Info("已恢复，但原位置已有同名项目，所以放到了：\n" + result!.Path +
                     "\n\n原同名项目没有被覆盖。确认内容无误后，可以自行改名或移动。");
            }
            else if (result != null && result.Warnings.Count > 0)
            {
                Info("已恢复，但有以下需要注意的事项：\n\n" + string.Join("\n", result.Warnings.Distinct()));
            }
        }
        catch (Exception ex)
        {
            Error(ex, "恢复");
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private async void DeleteSelected()
    {
        var picked = SelectedItems();
        if (picked.Count == 0) { Info("请先选中一项。"); return; }
        if (picked.Count > 1) { await BatchDelete(picked); return; }

        var item = picked[0];
        if (!await EnsureIndexReady()) return;
        if (!await EnsureContainerPresent(item, "删除")) return;

        if (MessageBox.Show(item.Protected
                    ? $"确定彻底删除「{item.Name}」的密码保护文件？\n\n.fvlock 将进入回收站，数据不会恢复到原位置。" +
                      "\n误删可在回收站把它还原，再用「从容器重建索引」找回。"
                    : $"确定彻底删除「{item.Name}」？\n\n它将进入回收站，不会回到原位置。" +
                      "\n误删可在回收站把 .fv 还原，再用「从容器重建索引」找回。",
                "彻底删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        try
        {
            // 送回收站可能等待 shell，且要拿全局操作锁：放后台并显示进度，避免窗口假死
            await RunBusyAsync("正在删除到回收站…", () => _svc.DeleteForever(item));
            RefreshList();
            _statusLabel.Text = "已删除：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ex, "删除");
        }
    }

    /// <summary>Q-07：批量恢复（串行执行、共享取消按钮、结果页收尾）。</summary>
    private async Task BatchRestore(List<VaultItem> targets)
    {
        if (!await EnsureIndexReady()) return;
        int protectedCount = targets.Count(i => i.Protected);
        if (MessageBox.Show(
                $"把选中的 {targets.Count} 项放回原位？\n" +
                (protectedCount > 0 ? $"其中 {protectedCount} 项是密码保护文件，会取消加密并还原为原文件。\n" : "") +
                "\n每项会依次处理；点「取消」只停下尚未开始的项目，已完成的不会回滚。",
                "批量恢复原位", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        BatchSummary? summary = null;
        bool completed = await RunBusyProgressAsync("正在批量恢复…",
            (ct, status, _) => summary = _svc.RestoreMany(targets, status, ct));

        RefreshList();
        summary ??= new BatchSummary();
        if (!completed) summary.Cancelled = true;
        _statusLabel.Text = $"批量恢复：成功 {summary.Success} 项" +
                            (summary.Failed > 0 ? $"，失败 {summary.Failed} 项" : "") +
                            (summary.Skipped > 0 ? $"，跳过 {summary.Skipped} 项" : "");
        BatchResultForm.Show(this, "批量恢复结果",
            $"共 {targets.Count} 项：成功 {summary.Success} 项" +
            (summary.Renamed > 0 ? $"（其中 {summary.Renamed} 项因原位置被占用而改名）" : "") +
            $"，失败 {summary.Failed} 项，跳过 {summary.Skipped} 项。" +
            (summary.Cancelled ? "\n操作被取消，未开始的项目没有改动。" : ""),
            ToRows(summary));
    }

    /// <summary>Q-07：批量彻底删除（进回收站），结果页列出每一项的去向。</summary>
    private async Task BatchDelete(List<VaultItem> targets)
    {
        if (!await EnsureIndexReady()) return;
        if (MessageBox.Show(
                $"确定彻底删除选中的 {targets.Count} 项？\n\n" +
                "容器（.fv / .fvlock）会进入回收站，数据不会回到原位置。\n" +
                "误删可在回收站还原，再用「从容器重建索引」找回。",
                "批量删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        BatchSummary? summary = null;
        bool completed = await RunBusyProgressAsync("正在批量删除…",
            (ct, status, _) => summary = _svc.DeleteMany(targets, status, ct));

        RefreshList();
        summary ??= new BatchSummary();
        if (!completed) summary.Cancelled = true;
        _statusLabel.Text = $"批量删除：成功 {summary.Success} 项" +
                            (summary.Failed > 0 ? $"，失败 {summary.Failed} 项" : "") +
                            (summary.Skipped > 0 ? $"，跳过 {summary.Skipped} 项" : "");
        BatchResultForm.Show(this, "批量删除结果",
            $"共 {targets.Count} 项：成功 {summary.Success} 项，失败 {summary.Failed} 项，跳过 {summary.Skipped} 项。" +
            (summary.Cancelled ? "\n操作被取消，未开始的项目没有改动。" : ""),
            ToRows(summary));
    }

    private static List<BatchRow> ToRows(BatchSummary summary) =>
        summary.Rows.Select(r => new BatchRow
        {
            Name = r.Name,
            Status = r.Status switch
            {
                "success" => "成功",
                "renamed" => "改名",
                "failed" => "失败",
                _ => "跳过"
            },
            Detail = r.Detail
        }).ToList();
    /// <summary>
    /// 索引不可用时，恢复/删除/改密一定会失败。先讲清原因并给出重建入口，
    /// 而不是让用户反复点、反复吃同一个错误。
    /// </summary>
    private async Task<bool> EnsureIndexReady()
    {
        string? why = _svc.IndexMissing
            ? "索引文件缺失（可能被删除，或所在磁盘当前不可用）。"
            : _svc.IndexDamaged
                ? "索引文件已损坏，且没有可用备份。"
                : _svc.IndexUnreadable
                    ? "索引文件当前无法读取（权限不足或被其他程序占用）。"
                    : null;
        if (why == null) return true;

        var choice = MessageBox.Show(
            why + "\n\n在索引恢复前，恢复/删除/移除记录/改密都会失败；容器本身仍然安全。\n\n" +
            "要现在用「工具 → 从容器重建索引」恢复列表吗？",
            "索引不可用", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button1);
        if (choice == DialogResult.Yes) await RebuildIndex();
        return false;
    }

    /// <summary>
    /// 容器不在了就别等底层抛异常：先讲清原因，再给两个能执行的下一步。
    /// 返回 false 表示本次操作不应继续。
    /// </summary>
    private async Task<bool> EnsureContainerPresent(VaultItem item, string action)
    {
        if (File.Exists(item.ContainerPath)) return true;

        var choice = MessageBox.Show(
            $"{action}无法继续：这个项目的容器文件已经找不到了。\n\n{item.ContainerPath}\n\n" +
            "常见原因：容器被移动/改名，或所在磁盘（移动硬盘、网络盘）当前没有接回。\n\n" +
            "· 如果只是挪走了：放回原处后点「刷新」；\n" +
            "· 如果确认丢失且卷已接回：可以移除这条失效记录（只删记录，不删任何文件）；\n" +
            "· 如果整块盘已经永久丢失：请用「工具 → 清理离线磁盘/失效登记」，确认后再清理。\n\n" +
            "现在要尝试移除这条失效记录吗？",
            "容器文件缺失", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (choice != DialogResult.Yes) return false;

        try
        {
            await RunBusyAsync("正在移除失效记录…", () => _svc.PurgeMissing(item));
            RefreshList();
            _statusLabel.Text = "已移除失效记录：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ex, "移除失效记录");
        }
        return false;
    }

    /// <summary>容器确认丢失时清除索引孤儿记录；不删除任何现有文件。</summary>
    private async void PurgeMissingRecord()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!await EnsureIndexReady()) return;

        if (File.Exists(item.ContainerPath))
        {
            Info("该项目的容器文件仍然存在，不能按失效记录移除。\n\n" +
                 "如需删除，请使用「彻底删除」或「恢复原位」。");
            return;
        }

        if (MessageBox.Show(
                $"确认移除「{item.Name}」的失效索引记录？\n\n" +
                "程序会再次确认容器确实不存在且所在磁盘已就绪。\n" +
                "此操作只移除列表记录，不会删除任何现有文件。",
                "移除失效记录", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        try
        {
            // 需要确认卷就绪并拿全局操作锁，放后台避免 UI 冻结
            await RunBusyAsync("正在移除失效记录…", () => _svc.PurgeMissing(item));
            RefreshList();
            _statusLabel.Text = "已移除失效记录：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ex, "移除失效记录");
        }
    }

    private void CopyPath()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        try { Clipboard.SetText(item.OriginalPath); _statusLabel.Text = "已复制原路径。"; }
        catch (Exception) { }
    }

    private void ConfigureSecurityQuestions()
    {
        if (_svc.SecurityQuestionsConfigured &&
            MessageBox.Show("密保问题已设置。重新设置会让旧答案立即失效，但不会影响保险箱数据。\n\n继续？",
                "设置密保问题", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        // 表单持有当前 VaultService；若闲置锁定在这期间把密钥清零，提交会用零密钥写坏密保包裹。
        // 整个设置流程暂停闲置定时器。
        _idle.Stop();
        try { SecurityQuestionsForm.ShowSetup(this, _svc); }
        finally
        {
            if (!_busy) _idle.Start();
        }
        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
    }

    /// <summary>A-03：生成/更换恢复密钥（12 位离线口令）。旧密钥会立即失效。</summary>
    private void ConfigureRecoveryKey()
    {
        bool existing = VaultService.TryGetRecoveryKeyConfigured();
        if (existing &&
            MessageBox.Show("已经设置过恢复密钥。重新生成会让旧密钥立即失效（数据不受影响）。\n\n继续？",
                "重设恢复密钥", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        // 与密保设置同样的原因：表单期间暂停闲置定时器，避免密钥被清零后用零密钥写配置
        _idle.Stop();
        try { RecoveryKeyForm.ShowSetup(this, _svc); }
        finally
        {
            if (!_busy) _idle.Start();
        }
        _rkLink.Visible = !VaultService.TryGetRecoveryKeyConfigured();
    }

    private async void ChangePassword()
    {        if (!await EnsureIndexReady()) return;

        // 改密会销毁旧数据密钥；任何无法轮换的容器都必须先处理，不能“继续但留下永久打不开的数据”。
        // Q-02：预检同时找出"存在但当前密码解不开"的容器——以前它们只会得到一行警告，然后被永久锁死。
        RotationPreflight preflight;
        try { preflight = _svc.PreflightRotation(); }
        catch (Exception ex)
        {
            Error(ex, "修改主密码");
            return;
        }
        if (preflight.Blockers.Count > 0)
        {
            string list = string.Join("\n", preflight.Blockers.Take(8));
            if (preflight.Blockers.Count > 8) list += "\n…共 " + preflight.Blockers.Count + " 项";
            Error("改密前必须先处理以下问题：\n\n" + list +
                  "\n\n处理方式：接回磁盘/找回文件；或使用「工具 → 清理离线磁盘/失效登记」" +
                  "明确放弃这些记录。容器仍在时也可以先恢复或删除它们。");
            return;
        }

        List<string>? abandoned = null;
        if (preflight.HasUndecryptable)
        {
            string list = string.Join("\n", preflight.Undecryptable.Take(10));
            if (preflight.Undecryptable.Count > 10) list += "\n…共 " + preflight.Undecryptable.Count + " 个";
            var choice = MessageBox.Show(
                "以下容器无法用当前主密码解开：\n\n" + list +
                "\n\n常见原因：从旧备份恢复回来的容器、上一代密钥的遗留容器、或已损坏的文件。\n\n" +
                "继续改密会销毁旧数据密钥，这些容器将【永久无法打开】。\n" +
                "如果你确认这些数据不再需要，请选择「是」放弃它们并继续；选择「否」则先不改动任何数据。",
                "修改主密码 · 需要确认", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (choice != DialogResult.Yes) return;
            abandoned = preflight.Undecryptable;
        }

        string? np = PasswordForm.AskSetPassword();
        if (np == null) return;

        if (MessageBox.Show(
                "修改主密码会轮换数据密钥，并重加密所有能找到的保险箱容器" +
                (abandoned != null ? $"（另有 {abandoned.Count} 个已确认放弃）" : "") + "。\n\n" +
                "请确认所有曾用于存放保险箱的磁盘都已接回。\n" +
                "如果曾把 .fvlock 复制到其他目录，请先执行「工具 → 扫描并登记 .fvlock」，\n" +
                "否则不在台账里的 .fvlock 不会被轮换，改密后将无法再打开。\n\n" +
                "确认继续？",
                "修改主密码", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        List<string> warnings = new();
        try
        {
            bool completed = await RunBusyCancellableAsync("正在轮换数据密钥并重加密全部容器…",
                (ct, progress) => warnings = _svc.ChangePassword(np, progress, abandoned, ct));
            if (!completed)
            {
                Info("已取消改密。部分容器可能已用新密钥写入。\n\n" +
                     "程序将退出；请使用原主密码重新启动，程序会自动完成剩余收尾。");
                Close();
                return;
            }

            string msg = "主密码已修改。数据密钥已轮换，旧密码连同旧配置副本都无法再解密现有容器。\n\n" +
                         "请在安全位置更新你的配置备份。";
            if (warnings.Count > 0)
                msg += "\n\n注意：\n" + string.Join("\n", warnings.Distinct().Take(5));
            Info(msg);
        }
        catch (UndecryptableContainersException ex)
        {
            // 预检与轮换之间有新容器出现（或被改动）：本次未改动任何数据
            Error("改密已中止，未改动任何数据：\n\n" + ex.Message);
        }
        catch (Exception ex)
        {
            string extra = File.Exists(RotationManifest.FilePath)
                ? "\n\n轮换尚未完成。程序将退出；请使用原主密码重新启动，程序会自动继续收尾。"
                : "";
            Error(ex, "修改主密码", extra);
            if (File.Exists(RotationManifest.FilePath)) Close();
        }
    }

    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    private async Task RebuildIndex()
    {
        if (MessageBox.Show("扫描所有固定磁盘的保险箱目录，从容器里恢复索引记录？\n\n已有记录不会重复添加。",
                "重建索引", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        RebuildResult? result = null;
        try
        {
            // 走 RunBusy：设置 _busy 并暂停闲置定时器，避免重建期间叠加解锁框。
            bool completed = await RunBusyCancellableAsync("正在扫描容器并从容器头恢复索引…",
                (ct, progress) => result = _svc.RebuildFromContainers(progress, ct));

            RefreshList();
            if (!completed)
            {
                _statusLabel.Text = "已取消索引重建";
                Info("已取消。已扫描的合法容器仍可从容器重建，不会影响容器本身。");
                return;
            }

            string msg = $"扫描 {result!.Scanned} 个容器，恢复 {result.Added} 条记录。";
            if (result.Skipped > 0) msg += $"\n已在索引中的容器：{result.Skipped} 个。";
            if (result.Corrupt > 0) msg += $"\n损坏或元数据非法、已跳过：{result.Corrupt} 个。";
            if (result.MissingProtected > 0)
                msg += $"\n台账中有 {result.MissingProtected} 个 .fvlock 当前找不到，未加入列表。";
            if (result.Foreign > 0)
                msg += $"\n属于本机其他 Windows 账户的容器：{result.Foreign} 个（已跳过，不会被计入损坏）。";
            if (!result.Persisted) msg += "\n\n警告：索引持久化失败，重启后这些记录可能再次丢失，请检查磁盘。";
            Info(msg);
        }
        catch (Exception ex)
        {
            Error(ex, "重建索引");
        }
    }

    /// <summary>扫描用户选择的目录，把外部复制/未入索引的 .fvlock 登记进配置台账。</summary>
    private async void ScanProtected()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择要扫描 .fvlock 的文件夹（会递归检查，跳过目录联接）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        (int Found, int Added, int Corrupt) result = default;
        try
        {
            bool completed = await RunBusyCancellableAsync("正在扫描并登记 .fvlock…",
                (ct, progress) => result = _svc.ScanProtectedContainers(dlg.SelectedPath, progress, ct));
            if (!completed)
            {
                _statusLabel.Text = "已取消扫描 .fvlock";
                return;
            }

            Info($"扫描完成：找到 {result.Found} 个 .fvlock，新登记 {result.Added} 个，" +
                 $"无法解密/损坏 {result.Corrupt} 个。\n\n" +
                 "登记后它们会参与改密轮换。若刚重建过索引，请再执行一次「从容器重建索引」把它们加入列表。");
            RefreshList();
        }
        catch (Exception ex)
        {
            Error(ex, "扫描 .fvlock");
        }
    }

    /// <summary>Q-06：区分“确定缺失”和“只是磁盘没接回”，并支持撤销。</summary>
    private async void DiscardUnavailable()
    {
        DiscardPlan plan;
        try { plan = _svc.PreviewDiscard(); }
        catch (Exception ex)
        {
            Error(ex, "清理失效登记");
            return;
        }

        if (!plan.HasWork)
        {
            Info("没有需要清理的登记：所有容器都在，或它们所在的磁盘只是暂时离线。");
            return;
        }

        bool includeOffline = false;
        if (plan.HasSafe)
        {
            var lines = new List<string>
            {
                "以下容器的文件确实已经不存在（所在磁盘在线），可以安全移除：",
                ""
            };
            lines.AddRange(plan.SafeToRemove.Take(10).Select(s => "  · " + s));
            if (plan.SafeToRemove.Count > 10) lines.Add("  …共 " + plan.SafeToRemove.Count + " 项");
            lines.Add("");
            lines.Add("被移除的登记会写入撤销清单，可用「工具 → 撤销上次清理」恢复。");
            lines.Add("");
            lines.Add("继续吗？");
            if (MessageBox.Show(string.Join("\n", lines), "清理失效登记",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
        }

        if (plan.HasOffline)
        {
            var lines = new List<string>
            {
                "以下登记所在的磁盘当前没有接回：",
                ""
            };
            lines.AddRange(plan.OfflineBlocked.Take(10).Select(s => "  · " + s));
            lines.AddRange(plan.OfflineVolumes.Take(5).Select(v => "  · 曾用过保险箱的磁盘：" + v));
            if (plan.OfflineBlocked.Count > 10) lines.Add("  …共 " + plan.OfflineBlocked.Count + " 项");
            lines.Add("");
            lines.Add("【重要】如果磁盘只是暂时拔掉，请选择「否」——记录保留着，接回后一切照常。");
            lines.Add("只有确认这些磁盘/文件已经永久丢失时，才选择「是」一并放弃。");
            lines.Add("");
            lines.Add("要一并放弃这些离线登记吗？");
            includeOffline = MessageBox.Show(string.Join("\n", lines), "清理离线磁盘",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        if (!plan.HasSafe && !includeOffline)
        {
            Info("已取消：没有移除任何登记。");
            return;
        }

        int records = 0, protectedEntries = 0, volumes = 0;
        try
        {
            await RunBusyAsync("正在清理失效登记…", () =>
                _svc.DiscardUnavailable(includeOffline, out records, out protectedEntries, out volumes));
            RefreshList();
            Info($"已移除索引记录 {records} 条、.fvlock 登记 {protectedEntries} 条、离线卷 {volumes} 个。\n\n" +
                 "这些容器不会再参与后续改密轮换。\n" +
                 "如果发现删错了，可用「工具 → 撤销上次清理」恢复登记。");
        }
        catch (Exception ex)
        {
            Error(ex, "清理失效登记");
        }
    }

    /// <summary>Q-24：入口与集成状态页（右键菜单 / 桌面快捷方式 / 开始菜单）。</summary>
    private void ShowIntegration()
    {
        using var form = new IntegrationForm();
        form.ShowDialog(this);
    }

    /// <summary>Q-10：导出诊断信息（不含完整路径、文件名、明文与密钥）。</summary>
    private void ExportDiagnostics()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "导出诊断信息",
            FileName = "FolderVault-诊断-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".txt",
            Filter = "文本文件 (*.txt)|*.txt"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (Diagnostics.Export(dlg.FileName, _svc, out string message)) Info(message);
        else Error(message);
    }

    /// <summary>Q-06：把上一次清理掉的登记恢复回来。</summary>
    private void UndoLastDiscard()
    {
        try
        {
            var (restored, skipped) = _svc.UndoLastDiscard();
            RefreshList();
            if (restored == 0 && skipped == 0)
            {
                Info("没有可撤销的清理记录。");
                return;
            }
            Info($"已恢复 {restored} 条登记。" +
                 (skipped > 0 ? $"\n跳过 {skipped} 条（容器已不存在，或登记已经存在）。" : ""));
        }
        catch (Exception ex)
        {
            Error(ex, "撤销上次清理");
        }
    }

    /// <summary>把剩余冲突/损坏日志改名隔离，解除改密阻塞。</summary>
    private async void QuarantineJournals()
    {
        if (MessageBox.Show(
                "会把无法自动处理的恢复日志改名为 .quarantined-*，让改密不再被它们阻塞。\n\n" +
                "容器、暂存副本和日志文件本身都不会删除；隔离文件留在恢复日志目录供人工核对。\n\n" +
                "继续吗？",
                "处理恢复日志冲突", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        int quarantined = 0, live = 0;
        try
        {
            await RunBusyAsync("正在隔离恢复日志…", () =>
                _svc.QuarantineRemainingJournals(out quarantined, out live));
            Info($"已隔离 {quarantined} 个恢复日志。" +
                 (live > 0 ? $"\n跳过 {live} 个仍被其他 FolderVault 进程使用的日志。" : "") +
                 "\n\n现在可以正常改密；隔离文件在恢复日志目录，请人工核对后再决定是否删除。");
            RefreshList();
        }
        catch (Exception ex)
        {
            Error(ex, "处理恢复日志");
        }
    }

    private static void RegisterMenu()
    {
        try
        {
            ShellMenu.Register(ExePath);
            Info("右键菜单已注册，共 5 个入口：\n\n" +
                 "· 隐藏到保险箱\n" +
                 "· 加密文件/文件夹（需要主密码）\n" +
                 "· 锁定防误删\n" +
                 "· 解除防误删锁定\n" +
                 "· 在文件夹空白处右键 →「打开 FolderVault 保险箱」\n\n" +
                 ".fvlock 双击即可输入主密码查看；右键它选「取消加密（恢复原文件）」可以还原。\n\n" +
                 "Windows 11 的右键菜单收在「显示更多选项」里，或按 Shift+F10 直接呼出经典菜单；" +
                 "不想找菜单时，用主界面的「+ 添加到保险箱」也行。");
        }
        catch (Exception ex)
        {
            Error("注册失败：" + ex.Message);
        }
    }

    private static void UnregisterMenu()
    {
        try
        {
            ShellMenu.Unregister();
            Info("右键菜单已注销。");
        }
        catch (Exception ex)
        {
            Error("注销失败：" + ex.Message);
        }
    }

    private static void OpenDataFolder()
    {
        try
        {
            AppPaths.EnsureRoot();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + AppPaths.Root + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error("打开失败：" + ex.Message);
        }
    }

    private static void OpenJournalFolder()
    {
        try
        {
            AppPaths.EnsureRoot();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + AppPaths.JournalDir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error("打开失败：" + ex.Message);
        }
    }

    private async void ExportConfigBackup()
    {
        if (!File.Exists(AppPaths.ConfigFile))
        {
            Error("配置文件不存在，无法导出。");
            return;
        }

        using var dlg = new SaveFileDialog
        {
            Title = "导出配置恢复副本",
            FileName = "FolderVault-config-" +
                       DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".json",
            Filter = "JSON 配置|*.json|所有文件|*.*",
            DefaultExt = "json"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            // 在全局锁内导出：避免改密轮换进行中导出到旧配置/旧包裹密钥。
            // 锁等待可能长达 10 秒，放后台进度框，避免窗口假死。
            await RunBusyAsync("正在导出配置恢复副本…", () =>
            {
                Store.WithGlobalLock(TimeSpan.FromSeconds(10), () =>
                {
                    if (!File.Exists(AppPaths.ConfigFile))
                        throw new IOException("配置文件在导出前被移走或不复存在。");
                    File.Copy(AppPaths.ConfigFile, dlg.FileName, true);
                });
            });
            Audit.Log("config", "export-ok");
            Info("配置恢复副本已导出。\n\n它只包含用主密码包裹的数据密钥，不包含容器本体，也不包含明文数据。" +
                 "\n请把它和主密码分开保管；拿到副本的人仍需要主密码才能解密。" +
                 "\n恢复时还需保险箱数据目录下的 .fv 容器（" + AppPaths.VaultLocationHint() + "），请一并备份。");
        }
        catch (Exception ex)
        {
            Audit.Log("config", "export-fail|" + ex.GetType().Name);
            Error("导出失败：" + ex.Message);
        }
    }

    /// <summary>Q-15：从恢复副本导入配置。先验证密钥能开容器，再备份、替换，失败自动还原。</summary>
    private async void ImportConfigBackup()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择配置恢复副本",
            Filter = "JSON 配置|*.json|所有文件|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string? pwd = PasswordForm.AskPassword("导入配置",
            "请输入这份恢复副本对应的主密码（不是当前保险箱的密码）。");
        if (pwd == null) return;

        ImportConfigResult? result = null;
        try
        {
            await RunBusyAsync("正在验证并导入配置…", () => result = VaultService.ImportConfigFile(dlg.FileName, pwd,
                _svc.Items.Select(i => i.ContainerPath)));
        }
        catch (Exception ex)
        {
            Error(ex, "导入配置");
            return;
        }

        if (result == null || !result.Ok)
        {
            Error("导入未完成：" + (result?.Message ?? "未知原因"));
            return;
        }

        MessageBox.Show(result.Message + "\n\n导入前的原配置已备份到：\n" + result.BackupPath,
            "配置已导入", MessageBoxButtons.OK, MessageBoxIcon.Information);

        // 当前进程仍持有旧密钥：继续操作会用旧密钥写新配置，必须重启
        if (MessageBox.Show("需要重启 FolderVault 才能用新配置解锁。现在重启吗？",
                "需要重启", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            Application.Restart();
        else
            Close();
    }

    /// <summary>Q-17：编辑备注（只存本机索引，不写进容器）。</summary>
    private void EditNote()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }

        string? note = PromptForm.Show(this, "编辑备注",
            "给「" + item.Name + "」写个备注，方便以后认出来。备注只存在本机索引里，不要写密码或敏感内容。",
            item.Note ?? "", 200);
        if (note == null) return;

        try
        {
            _svc.SetNote(item, note);
            RefreshList();
            _statusLabel.Text = string.IsNullOrWhiteSpace(note)
                ? "已清除备注：" + item.Name
                : "已保存备注：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ex, "保存备注");
        }
    }

    private void ShowLockManager() => LockManagerForm.Show(this, _svc);

    /// <summary>A-11：更换数据位置。迁移期间停掉闲置自动锁定，避免搬一半被自己锁上。</summary>
    private void ShowMoveVaultRoot()
    {
        _idle.Stop();
        try
        {
            MoveVaultForm.Show(this, _svc, () =>
            {
                RefreshList();
                _statusLabel.Text = "数据位置已更新";
            });
        }
        finally
        {
            _idle.Start();
        }
    }

    private void ShowUninstall()
    {
        if (UninstallForm.Run(this, _svc)) Close();
    }

    private static void ShowHelp()    {
        MessageBox.Show(
            "1) 添加：主界面左下角「＋ 选择文件 / 文件夹…」，选好文件或文件夹后，再选「隐藏到保险箱」「原地加密」或「只锁定防误删」。" +
            "也可以把文件/文件夹直接拖进窗口，或右键文件 →「显示更多选项」→「隐藏到保险箱（FolderVault）」。\n" +
            "仅支持 NTFS 固定磁盘；硬链接、EFS、符号链接/目录联接、以及带第三方备用数据流（ADS）的文件会被拒绝。\n\n" +
            "2) 查看：本窗口列出所有已隐藏项；点「刷新」会重新读取磁盘索引，可看到其他进程刚隐藏的项目。\n\n" +
            "3) 打开：选中后点「打开」或双击，文件会被解到临时目录并用默认程序打开；临时目录仅当前用户可读，" +
            "主界面退出时会询问保留或删除。双击 .fvlock 打开时也会单独询问是否保留临时副本。\n\n" +
            "4) 找回：藏起来的文件只在这个列表里（原位置已经没有了）。选中那一行 → 点下方「恢复原位」，" +
            "文件回到原来的位置；同名已存在时会自动加序号，绝不覆盖。更详细的图文步骤见「帮助 → 隐藏的文件在哪 / 怎么找回」，" +
            "或点窗口右下角的「怎么找回？」。\n\n" +
            "5) 删除：彻底删除会送进回收站；如果回收站不可用，操作会失败，不会静默永久删除。\n\n" +
            "6) 找回：忘记主密码时，可在解锁框点「用恢复密钥找回」（12 位离线密钥，推荐）或「使用密保问题找回」。" +
            "恢复密钥在「工具 → 设置恢复密钥」生成，只显示一次，请抄在纸上；" +
            "密保问题是父亲、母亲、自己的名字，答案支持中文，可在「工具 → 设置/更新密保问题」设置。" +
            "两者可以同时存在；都没有设置时，主密码就是唯一钥匙。\n\n" +
            "7) 加密文件/文件夹（不隐藏）：右键 →「加密文件/文件夹（需要主密码）」。原位置会变成同名的 .fvlock 文件，" +
            "文件夹也一样（加密后不再是文件夹）。双击 .fvlock 输入主密码即可查看；" +
            "右键它 →「取消加密（恢复原文件）」可还原，同样需要主密码。同名已存在时自动改名，不覆盖。" +
            "复制/改名后的 .fvlock 也可以直接恢复，恢复目标是容器元数据记录的原路径。\n\n" +
            "8) 防误删锁定：右键文件/文件夹 →「锁定防误删（FolderVault）」。锁定期间内容为只读，" +
            "不能修改、新建、删除、重命名或移出；需要修改时右键 →「解除防误删锁定（FolderVault）」。" +
            "仅支持 NTFS 磁盘，文件夹内会出现一个隐藏锁标记。\n\n" +
            "9) 改密与台账：程序会把每个 .fvlock 登记到加密配置旁的台账里；索引丢失后重建索引仍能找回它们。" +
            "如果曾把 .fvlock 复制到其他目录，请先用「工具 → 扫描并登记 .fvlock」把它们纳入台账。\n" +
            "改密前会检查所有索引记录/台账/已知磁盘；有容器找不到或磁盘离线时直接阻止，避免旧密钥销毁后永久打不开。\n" +
            "无法自动处理的恢复日志可在「工具 → 处理恢复日志冲突」中隔离，不再阻塞改密。\n\n" +
            "注意：保险箱内数据是加密的；既忘记主密码又未设置密保问题时无法恢复。重要文件请额外备份。\n" +
            "旧版本容器没有保存 ACL；还原时会明确提示，而不是静默放宽权限。",
            "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static string SelfSha256()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            using var fs = File.OpenRead(exe);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch (Exception)
        {
            return "(无法读取自身文件)";
        }
    }

    /// <summary>
    /// A-09：检查更新。只提示、不自动安装；清单必须通过发布方公钥验签，
    /// 且只有"签名通过 + 版本更高"才会给出下载地址。
    /// </summary>
    private async void CheckForUpdate()
    {
        if (!UpdateCheck.IsConfigured(out string feed, out string pem, out string reason))
        {
            Info("检查更新\n\n" + reason +
                 "\n\n内置更新源：\n· " + UpdateCheck.DefaultFeedUrl + "\n" +
                 "· 发布方公钥随程序内嵌（可用数据目录下的 update.pub 覆盖）\n\n" +
                 "覆盖方式（可选）：\n· 更新源地址写入 " + AppPaths.UpdateFeedFile + "（单行 https 地址）\n" +
                 "· 发布方公钥保存为 " + AppPaths.UpdateKeyFile + "（PEM）\n\n" +
                 "未配置时，程序不会联网，也不会读取任何本地路径之外的信息。");
            return;
        }

        UpdateCheckResult? result = null;
        try
        {
            await RunBusyAsync("正在检查更新…", () => result = UpdateCheck.CheckFromFeed(feed, pem,
                Application.ProductVersion));
        }
        catch (Exception ex)
        {
            Error(ex, "检查更新");
            return;
        }

        if (result == null) return;
        Audit.Log("update", (result.Ok ? "ok" : "fail") + "|newer=" + result.Newer +
                             "|v=" + (result.Version ?? "-"));

        if (!result.Ok || !result.Newer)
        {
            Info(result.Headline + "\n\n" + result.Detail);
            return;
        }

        var ask = MessageBox.Show(result.Headline + "\n\n" + result.Detail +
                                  "\n\n是否现在打开下载页？程序不会自动安装，也不会改动当前版本。",
            "FolderVault · 检查更新", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (ask != DialogResult.Yes || string.IsNullOrEmpty(result.Url)) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(result.Url)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error(ex, "打开下载页");
        }
    }

    /// <summary>
    /// A-09：报告自身是否带 Authenticode 签名。
    /// 这里只判断"有没有签名、签名主体是谁"，不校验证书链——链与时间戳以 Windows「数字签名」页为准，
    /// 免得自己写一套半吊子的信任判定。
    /// </summary>
    private static string SelfSignatureState()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
#pragma warning disable SYSLIB0057 // 读取 PE 里内嵌的 Authenticode 证书只有这一个内置入口；
            // X509CertificateLoader 只能读证书文件，替代方案要自己解析 WIN_CERTIFICATE，不值得。
            using var cert = System.Security.Cryptography.X509Certificates.X509Certificate
                .CreateFromSignedFile(exe);
#pragma warning restore SYSLIB0057
            return "本程序带有 Authenticode 签名。\n签名主体：" + cert.Subject +
                   "\n（证书链与时间戳是否可信，请看文件属性 →「数字签名」页。）";
        }
        catch (Exception)
        {
            return "当前构建没有 Authenticode 签名。\n" +
                   "个人自用/自编译的构建本来就没有代码签名证书，这是正常状态，不影响任何加密功能。\n" +
                   "Windows 首次运行可能提示「来源不明」或 SmartScreen 拦截：确认文件来自你信任的位置后，" +
                   "点「更多信息 → 仍要运行」；也可以用上面的 SHA256 与发布页比对。";
        }
    }

    private static void ShowAbout()
    {
        MessageBox.Show(
            "FolderVault " + Application.ProductVersion + "\n\n" +
            "本地文件夹保险箱：隐藏即移出原位并 AES-256 加密，只有输入主密码才能取回。\n\n" +
            "数据目录：" + AppPaths.Root + "\n" +
            "审计日志：同目录下 audit.log\n\n" +
            "程序 SHA256（仅用于完整性提示，不构成身份认证）：\n" + SelfSha256() + "\n\n" +
            SelfSignatureState() + "\n\n" +
            "自算哈希只能说明文件有没有被改动，不能证明来源可信；被替换过的程序也能显示一个自算哈希。" +
            "请只从可信来源获取发布包，并使用与安装包不同的独立渠道（代码仓库 tag、签名过的 release notes 等）" +
            "公布的哈希做比对。",
            "关于", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void Info(string text) =>
        MessageBox.Show(text, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private static void Error(string text) =>
        ErrorCardForm.ShowText(null, "操作没有完成", text);

    /// <summary>Q-23：统一错误卡（三段式 + 术语白话 + 复制诊断信息）。</summary>
    private static void Error(Exception ex, string action, string? extra = null) =>
        ErrorCardForm.Show(null, ex, action, extra);
}
