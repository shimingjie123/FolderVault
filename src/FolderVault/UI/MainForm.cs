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
    private readonly UiListView _list = new();
    private readonly Panel _listHost = new();
    private readonly Panel _emptyGuide = new();
    private readonly Label _emptyTitle = new();
    private readonly Label _emptyBody = new();
    private Button _emptyAddButton = new();
    private readonly ToolStripStatusLabel _statusLabel = new();
    private readonly ToolStripStatusLabel _selLabel = new();
    private readonly ToolStripStatusLabel _howLink = new();
    private readonly ToolStripStatusLabel _qaLink = new();
    private readonly ToolStripStatusLabel _rkLink = new();
    private readonly System.Windows.Forms.Timer _idle = new() { Interval = 5 * 60 * 1000 };
    /// <summary>搜索防抖：连续输入时只在停顿后过滤一次，避免每敲一个字都重读磁盘。</summary>
    private readonly System.Windows.Forms.Timer _searchTimer = new() { Interval = 160 };
    private readonly UiTextBox _search = new();
    private readonly UiButton _clearSearch = new();
    private Label? _searchHint;
    private string _sortKey = "hidden";
    private bool _sortAsc;
    private bool _busy;
    private bool _emptyGuideShown;

    // F04/F05：纯内存渲染快照与后台探测状态（搜索阶段绝不读盘或读配置）
    private readonly Dictionary<string, bool> _containerPresence = new(StringComparer.OrdinalIgnoreCase);
    private bool _hasRecoveryKey = true; // 初值不触发读盘，后台刷新完成后校正
    private int _itemsRevision = 1;
    private int _renderedRevision = -1;
    private int _renderedPresenceRevision = -1;
    private int _presenceRevision;
    private string _renderedSearch = "";
    private string _renderedSortKey = "";
    private bool _renderedSortAsc;
    private bool _manualRefreshRunning;
    private bool _noteSaving;
    private CancellationTokenSource? _presenceCts;
    /// <summary>超过阈值后启用 VirtualMode：只按可视窗口创建行对象，5000 行切换从 ~1.3s 降到 ~20-40ms。</summary>
    private const int VirtualRowThreshold = 200;
    private List<VaultItem> _virtualItems = new();
    private ListViewItem?[] _virtualRowCache = Array.Empty<ListViewItem?>();
    private readonly System.Diagnostics.Stopwatch _searchClock = System.Diagnostics.Stopwatch.StartNew();
    internal static int ContainerPresenceDiskQueriesForTest;
    internal string LastSearchSyncMsForTest { get; private set; } = "0";
    internal string RenderedSearchForTest => _renderedSearch;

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
        Theme.ApplyForm(this);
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
        _list.SelectedIndexChanged += (_, _) => { Touch(); UpdateSelectionStatus(); };

        FormClosing += OnFormClosing;

        _idle.Tick += (_, _) =>
        {
            // 有模态对话框（添加、引导、密码…）时不要抢锁：用户正在里面操作，
            // 后台清屏 + 弹解锁框会把正在填的表单顶掉。等对话框关掉后再重新计时。
            if (AnyModalDialogOpen())
            {
                Touch();
                return;
            }
            LockNow();
        };
        _idle.Start();

        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            RefreshList(false);
        };

        Shown += (_, _) =>
        {
            FitToWorkingArea();
            SizeColumns();
        };
        RefreshList(false); // 首屏先用解锁时已有的内存索引渲染，不在 UI 线程再读一次磁盘
        _ = RefreshFromDiskAsync(false); // 后台核对其它实例新增项与恢复密钥标志
        UiScale.Apply(this);
    }

    /// <summary>是否有模态窗口正处于打开状态（闲置锁定据此让路）。</summary>
    private bool AnyModalDialogOpen()
    {
        foreach (Form f in Application.OpenForms)
            if (f != this && f.Visible && f.Modal) return true;
        foreach (Form f in OwnedForms)
            if (f.Visible && f.Modal) return true;
        return false;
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
            Height = 56,
            Padding = new Padding(16, 11, 16, 11),
            BackColor = Theme.Surface
        };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, panel.Height - 1, panel.Width, panel.Height - 1);
        };

        _search.Location = new Point(16, 11);
        _search.Width = 360;
        _search.Height = 34;
        _search.InsetLeft = 32;
        _search.InsetRight = 30;
        _search.PlaceholderText = "搜索名称 / 原位置 / 备注";
        _search.TextChanged += (_, _) => OnSearchChanged();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _search.TextLength > 0)
            {
                _search.Text = "";
                e.SuppressKeyPress = true;
            }
        };

        var glyph = new UiIcon
        {
            Kind = UiIconKind.Search,
            IconColor = Theme.TextMuted,
            Size = new Size(14, 14),
            Location = new Point(10, 10)
        };

        _clearSearch.Text = "×";
        _clearSearch.Kind = UiButtonKind.Subtle;
        _clearSearch.Font = Theme.Ui(11F);
        _clearSearch.MinimumSize = Size.Empty;
        _clearSearch.AutoSize = false;
        _clearSearch.Padding = new Padding(0);
        _clearSearch.Size = new Size(22, 22);
        _clearSearch.Location = new Point(332, 6);
        _clearSearch.TabStop = false;
        _clearSearch.Visible = false;
        _clearSearch.AccessibleName = "清空搜索";
        _clearSearch.Click += (_, _) =>
        {
            _search.Text = "";
            _search.Focus();
        };

        _searchHint = Theme.Label("点列标题排序 · 双击打开 · Delete 删除", Theme.Caption, Theme.TextMuted);
        _searchHint.Anchor = AnchorStyles.Top | AnchorStyles.Right;

        void LayoutHint()
        {
            if (_searchHint == null) return;
            _searchHint.Left = panel.Width - _searchHint.Width - 16;
            _searchHint.Top = (panel.Height - _searchHint.Height) / 2;
            _searchHint.Visible = panel.Width >= _searchHint.Width + 420;
        }
        panel.Resize += (_, _) => LayoutHint();
        // 图标与清除按钮放进输入框内部，才能盖在输入框背景之上（同级控件会被输入框挡住）
        _search.Controls.Add(glyph);
        _search.Controls.Add(_clearSearch);
        panel.Controls.AddRange(new Control[] { _search, _searchHint });
        Controls.Add(panel);
        LayoutHint();
    }

    /// <summary>搜索框内容变化：只做防抖过滤，不重读磁盘（磁盘刷新交给显式刷新/操作结束后）。</summary>
    private void OnSearchChanged()
    {
        _clearSearch.Visible = _search.TextLength > 0;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void BuildList()
    {
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = true;
        _list.GridLines = false;
        _list.HideSelection = false;
        Theme.StyleList(_list, 30);
        _list.BorderStyle = BorderStyle.None;
        _list.Columns.Add("名称", 220);
        _list.Columns.Add("类型", 70);
        _list.Columns.Add("大小", 90, HorizontalAlignment.Right);
        _list.Columns.Add("原位置", 380);
        _list.Columns.Add("隐藏时间", 140);
        _list.Columns.Add("备注", 140);
        // 默认按隐藏时间倒序，与 _sortKey/_sortAsc 保持一致
        _list.SortColumn = 4;
        _list.SortAscending = false;
        _list.AccessibleName = "保险箱内容列表";
        _list.ShowItemToolTips = true;
        _list.ColumnClick += OnColumnClick;
        _list.RetrieveVirtualItem += OnRetrieveVirtualItem;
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
        // 1px 外框由宿主底色透出，列表与空态卡共用同一块内容区
        _listHost.BackColor = Theme.Border;
        _listHost.Padding = new Padding(1);
        _listHost.Controls.Add(_emptyGuide);
        _listHost.Controls.Add(_list);
        Controls.Add(_listHost);
        SizeColumns();
    }

    /// <summary>A-10：空列表引导卡——第一次用的人不点菜单也知道文件藏哪了、怎么取回。</summary>
    private void BuildEmptyGuide()
    {
        _emptyGuide.Dock = DockStyle.Fill;
        _emptyGuide.BackColor = Theme.Surface;
        _emptyGuide.Visible = false;
        _emptyGuide.AllowDrop = true;
        _emptyGuide.DragEnter += OnDragEnter;
        _emptyGuide.DragDrop += OnDragDrop;

        var outer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 1,
            BackColor = Theme.Surface
        };
        outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var card = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 5,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Anchor = AnchorStyles.None,
            BackColor = Theme.Surface,
            Padding = new Padding(28, 26, 28, 22)
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 5; i++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            var bounds = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
            using var path = Theme.RoundRect(bounds, UiScale.Px(Theme.RadiusLg));
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        };

        var emblem = new UiIcon
        {
            Kind = UiIconKind.Vault,
            IconColor = Theme.Accent,
            Size = new Size(UiScale.Px(42), UiScale.Px(42)),
            Margin = new Padding(0, 0, 0, 14)
        };

        _emptyTitle.AutoSize = true;
        _emptyTitle.Font = Theme.Ui(14F, FontStyle.Bold);
        _emptyTitle.ForeColor = Theme.Text;
        _emptyTitle.Text = EmptyTitle;
        _emptyTitle.Margin = new Padding(0, 0, 0, 10);

        _emptyBody.AutoSize = true;
        _emptyBody.MaximumSize = new Size(640, 0);
        _emptyBody.Font = Theme.Ui(9.5F);
        _emptyBody.ForeColor = Theme.TextSecondary;
        _emptyBody.Text = EmptyBody;
        _emptyBody.Margin = new Padding(0, 0, 0, 16);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 14),
            BackColor = Theme.Surface
        };
        _emptyAddButton = ActionButton("＋ 选择文件 / 文件夹…", () => ShowAddDialog(), UiButtonKind.Primary);
        _emptyAddButton.Margin = new Padding(0, 2, 10, 2);
        var guideButton = ActionButton("看详细步骤（藏哪了 / 怎么找回）",
            () => GuideForm.Show(this, () => ShowAddDialog()), UiButtonKind.Secondary);
        guideButton.Margin = new Padding(0, 2, 0, 2);
        actions.Controls.Add(_emptyAddButton);
        actions.Controls.Add(guideButton);

        var foot = Theme.Label(AppPaths.VaultLocationHint() + "，请不要手动删除或改名。",
            Theme.Caption, Theme.TextMuted);
        foot.MaximumSize = new Size(640, 0);

        card.Controls.Add(emblem, 0, 0);
        card.Controls.Add(_emptyTitle, 0, 1);
        card.Controls.Add(_emptyBody, 0, 2);
        card.Controls.Add(actions, 0, 3);
        card.Controls.Add(foot, 0, 4);
        outer.Controls.Add(card, 0, 0);
        _emptyGuide.Controls.Add(outer);
    }

    /// <summary>按可用宽度分配列宽，避免高 DPI 或窄窗口下表头被截断。</summary>
    private void SizeColumns()
    {
        if (_list.Columns.Count < 6) return;
        int width = _list.Visible ? _list.ClientSize.Width : Math.Max(0, _listHost.ClientSize.Width - 2);
        if (width <= 20) return;

        // 行数多到会出现竖向滚动条时，先把它的宽度让出来，否则最后一列会被挤出横向滚动条
        if (CurrentRowCount > 0)
        {
            int bodyHeight = Math.Max(0, _list.ClientSize.Height - UiScale.Px(30));
            if (CurrentRowCount * UiScale.Px(30) + UiScale.Px(30) > bodyHeight)
                width -= SystemInformation.VerticalScrollBarWidth;
        }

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
        _list.SortColumn = e.Column;
        _list.SortAscending = _sortAsc;
        _list.Invalidate();
        RefreshList(false);
    }

    private void BuildToolbar()
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 62,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(16, 12, 16, 12),
            Margin = new Padding(0),
            BackColor = Theme.Surface
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0);
        };

        var normal = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0),
            BackColor = Theme.Surface
        };
        normal.Controls.Add(ActionButton("打开", OpenSelected));
        normal.Controls.Add(ActionButton("恢复原位", RestoreSelected));
        normal.Controls.Add(ActionButton("刷新", () => _ = RefreshFromDiskAsync(true)));
        var separator = VerticalSeparator();
        normal.Controls.Add(separator);

        // A-10：核心功能必须在主界面有入口，而且第一步就是"选文件"，不是先选操作
        // （Win11 还把右键菜单折叠在"显示更多选项"里，不能只依赖它）
        var addBtn = ActionButton("＋ 选择文件 / 文件夹…", () => ShowAddDialog(), UiButtonKind.Primary);
        addBtn.Margin = new Padding(0, 2, 16, 2);
        normal.Controls.Add(addBtn);
        normal.Controls.SetChildIndex(addBtn, 0);
        normal.Controls.SetChildIndex(separator, 1);

        // 危险操作单独放在右侧，避免和日常操作误点
        var danger = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
            Padding = new Padding(0),
            BackColor = Theme.Surface
        };
        danger.Controls.Add(ActionButton("移除失效记录", PurgeMissingRecord));
        danger.Controls.Add(ActionButton("彻底删除", DeleteSelected, UiButtonKind.Danger));
        if (danger.Controls.Count > 0)
            danger.Controls[danger.Controls.Count - 1].Margin = new Padding(0, 2, 0, 2);

        bar.Controls.Add(normal, 0, 0);
        bar.Controls.Add(danger, 1, 0);
        Controls.Add(bar);
    }

    private static UiButton ActionButton(string text, Action handler, UiButtonKind kind = UiButtonKind.Secondary)
    {
        var b = Theme.Button(text, kind);
        b.MinimumSize = new Size(88, 34);
        b.Margin = new Padding(0, 2, 8, 2);
        b.Click += (_, _) => handler();
        return b;
    }

    /// <summary>工具栏里的分组竖线：把主操作、日常操作、危险操作在视觉上分开。</summary>
    private static Panel VerticalSeparator() => new()
    {
        Width = 1,
        Height = 18,
        BackColor = Theme.Border,
        Margin = new Padding(6, 10, 14, 10)
    };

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

        RefreshAfterDataChange();

        var lines = new List<string>();
        if (!completed)
            lines.Add($"操作已取消：已完成并保留 {ok.Count} 项；其余 {Math.Max(0, targets.Count - ok.Count)} 项未处理或已安全回滚，原文件/容器状态已核对。");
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
            if (r.Cancelled)
            {
                // U03：HideCore 已完成回滚后显式返回 Cancelled；转成协作式取消让进度框返回 false，避免混进失败列表
                throw new OperationCanceledException(ct);
            }
            if (r.Ok) ok.Add(name);
            else fail.Add(name + " —— " + r.Message);
            warnings.AddRange(r.Warnings);
        }
        // 最后一项结束时也检查一次取消：末项触发的取消同样按“已取消”如实报告
        ct.ThrowIfCancellationRequested();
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
        var strip = new StatusStrip
        {
            SizingGrip = false,
            BackColor = Theme.SurfaceAlt,
            ForeColor = Theme.TextSecondary,
            Padding = new Padding(10, 2, 10, 2)
        };
        strip.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, strip.Width, 0);
        };
        _statusLabel.Text = "";
        _statusLabel.ForeColor = Theme.TextSecondary;

        _selLabel.ForeColor = Theme.Accent;
        _selLabel.Font = Theme.Ui(9F, FontStyle.Bold);
        _selLabel.Margin = new Padding(8, 3, 0, 2);
        _selLabel.Visible = false;

        _qaLink.Text = "未设置密保问题，点击设置";
        _qaLink.ToolTipText = "打开「设置密保问题」窗口";
        _qaLink.IsLink = true;
        _qaLink.LinkColor = Theme.Warning;
        _qaLink.ActiveLinkColor = Theme.Danger;
        _qaLink.VisitedLinkColor = Theme.Warning;
        _qaLink.Visible = false;
        _qaLink.Click += (_, _) => ConfigureSecurityQuestions();

        // A-10：常驻找回入口，新手不用翻菜单也知道文件藏哪了
        _howLink.Text = "怎么找回？";
        _howLink.ToolTipText = "查看：隐藏的文件在哪、怎么恢复原位（含图文步骤）";
        _howLink.IsLink = true;
        _howLink.LinkColor = Theme.Accent;
        _howLink.ActiveLinkColor = Theme.AccentPressed;
        _howLink.VisitedLinkColor = Theme.Accent;
        _howLink.Click += (_, _) => GuideForm.Show(this, () => ShowAddDialog());

        // A-03：忘记主密码时最可靠的后路，值得在状态栏常驻提醒
        _rkLink.Text = "未设置恢复密钥，点击设置";
        _rkLink.ToolTipText = "生成一张 12 位恢复密钥，忘记主密码时用它重置";
        _rkLink.IsLink = true;
        _rkLink.LinkColor = Theme.Warning;
        _rkLink.ActiveLinkColor = Theme.Danger;
        _rkLink.VisitedLinkColor = Theme.Warning;
        _rkLink.Visible = false;
        _rkLink.Click += (_, _) => ConfigureRecoveryKey();

        strip.Items.Add(_statusLabel);
        strip.Items.Add(_selLabel);
        strip.Items.Add(new ToolStripStatusLabel { Spring = true });
        strip.Items.Add(_howLink);
        strip.Items.Add(_rkLink);
        strip.Items.Add(_qaLink);
        Controls.Add(strip);
    }

    private void BuildMenu()
    {
        var menu = new MenuStrip { BackColor = Theme.Surface, ForeColor = Theme.Text };

        var file = new ToolStripMenuItem("文件(&F)");
        file.DropDownItems.Add("添加文件/文件夹(&A)…", null, (_, _) => ShowAddDialog());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("刷新(&R)", null, (_, _) => _ = RefreshFromDiskAsync(true));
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

    /// <summary>退出时停掉两个计时器，避免窗体释放后仍有 Tick 回调访问已销毁的控件。</summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _idle.Stop();
            _idle.Dispose();
            _searchTimer.Stop();
            _searchTimer.Dispose();
            try { _presenceCts?.Cancel(); } catch { }
            _presenceCts?.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>退出前让用户决定是否保留仍打开的临时明文副本，避免吞掉未保存的编辑。</summary>
    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.Cancel == false) { try { _presenceCts?.Cancel(); } catch { } }
        if (_uninstallExitApproved) return; // 卸载清理器已就绪，临时副本已在此前的门禁里确认完毕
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
            // 用户明确选择“删除副本并退出”：只删这批 open 目录，与自动清扫的保守保留语义分开
            VaultService.DeleteOpenDirsExplicitly(open);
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
        try { _presenceCts?.Cancel(); } catch { }
        _itemsRevision++; // 让在途后台刷新/搜索回调失效，不重新点亮已锁定界面
        _renderedRevision = -1;
        _containerPresence.Clear();
        ClearListRows();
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
                    RefreshAfterDataChange();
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
                RefreshAfterDataChange();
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

    /// <summary>同步读盘入口仅保留给自动化测试与内部直接调用；真实用户手动刷新走非模态 RefreshFromDiskAsync。</summary>
    private void RefreshList() => RefreshList(true);

    /// <summary>本地操作已更新服务 Items 后的界面同步：只做内存渲染 + 后台容器在位探测。</summary>
    private void RefreshAfterDataChange()
    {
        _itemsRevision++;
        RefreshList(false);
        ScheduleContainerPresenceProbe();
    }

    /// <summary>
    /// 纯内存搜索/排序渲染。reloadFromDisk=false 时零磁盘文件探测、零配置读取；
    /// 连续重复同一筛选/排序且数据未变时直接返回，不重复 Clear/重建行对象。
    /// </summary>
    private void RefreshList(bool reloadFromDisk)
    {
        long startMs = _searchClock.ElapsedMilliseconds;
        if (reloadFromDisk)
        {
            try
            {
                _svc.RefreshFromDisk();
                _hasRecoveryKey = VaultService.TryGetRecoveryKeyConfigured();
                _itemsRevision++;
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "刷新未完成：" + ex.Message;
                if (Visible) Error("刷新未完成，已保留当前列表：" + ex.Message);
            }
            finally { }
        }

        string search = _search.Text;
        if (_renderedRevision == _itemsRevision && _renderedPresenceRevision == _presenceRevision &&
            string.Equals(_renderedSearch, search, StringComparison.Ordinal) &&
            string.Equals(_renderedSortKey, _sortKey, StringComparison.Ordinal) &&
            _renderedSortAsc == _sortAsc)
        {
            LastSearchSyncMsForTest = (_searchClock.ElapsedMilliseconds - startMs).ToString("F1", CultureInfo.InvariantCulture);
            return;
        }

        // U02：以记录 ID 记锚点，而不是只看旧行号
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (ListViewItem row in GetSelectedRows())
            if ((row.Tag as VaultItem)?.Id is { Length: > 0 } id) selectedIds.Add(id);
        string? focusedId = (_list.FocusedItem?.Tag as VaultItem)?.Id;
        string? topAnchorId = null;
        int oldTopIndex = 0;
        try
        {
            if (_list.TopItem != null)
            {
                topAnchorId = (_list.TopItem.Tag as VaultItem)?.Id;
                oldTopIndex = _list.TopItem.Index;
            }
        }
        catch (Exception) { }

        var visible = ItemQuery.Apply(_svc.Items, search, _sortKey, _sortAsc);
        _list.BeginUpdate();
        try
        {
            // 大数据集的子筛选（含 0 命中）保持 VirtualMode，避免在筛选过程中来回切换句柄模式
            bool wantVirtual = _list.VirtualMode
                ? _svc.Items.Count > VirtualRowThreshold
                : visible.Count > VirtualRowThreshold;
            if (_list.VirtualMode != wantVirtual) _list.VirtualMode = wantVirtual; // 切换模式会重建句柄并清空原生项

            var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < visible.Count; i++) indexById[visible[i].Id] = i;

            if (wantVirtual)
            {
                _virtualItems = visible;
                _virtualRowCache = new ListViewItem?[visible.Count];
                _list.VirtualListSize = 0; // 强制失效 WinForms 内部行缓存
                _list.VirtualListSize = visible.Count;
                _list.Invalidate();
            }
            else
            {
                _virtualItems = new List<VaultItem>();
                _virtualRowCache = Array.Empty<ListViewItem?>();
                _list.Items.Clear();
                foreach (var it in visible) _list.Items.Add(BuildRow(it));
            }

            // 恢复选中集合（VirtualMode 下通过 SelectedIndices/Items[i] 访问，不碰会抛异常的 SelectedItems）
            var restoredSelectedIndices = new List<int>();
            if (selectedIds.Count > 0)
            {
                for (int i = 0; i < visible.Count; i++)
                    if (selectedIds.Contains(visible[i].Id))
                    {
                        _list.Items[i].Selected = true;
                        restoredSelectedIndices.Add(i);
                    }
            }

            int focusIndex = focusedId != null && indexById.TryGetValue(focusedId, out int fi)
                ? fi
                : restoredSelectedIndices.Count > 0 ? restoredSelectedIndices[0] : -1;
            if (focusIndex >= 0) _list.Items[focusIndex].Focused = true;

            int topIndexToRestore = topAnchorId != null && indexById.TryGetValue(topAnchorId, out int ti)
                ? ti
                : visible.Count > 0 ? Math.Clamp(oldTopIndex, 0, visible.Count - 1) : -1;
            if (topIndexToRestore >= 0) _list.TopItem = _list.Items[topIndexToRestore];

            _renderedRevision = _itemsRevision;
            _renderedPresenceRevision = _presenceRevision;
            _renderedSearch = search;
            _renderedSortKey = _sortKey;
            _renderedSortAsc = _sortAsc;
        }
        finally { _list.EndUpdate(); }

        string filter = visible.Count == _svc.Items.Count ? "" : $"（已筛选，共 {_svc.Items.Count} 项）";
        _statusLabel.Text = $"显示 {visible.Count} 项{filter} · 已解锁";

        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
        _rkLink.Visible = !_hasRecoveryKey; // 用缓存标志，不在搜索时读 config.json

        bool filtered = !string.IsNullOrWhiteSpace(search);
        _emptyTitle.Text = filtered ? EmptyFilteredTitle : EmptyTitle;
        _emptyBody.Text = filtered ? EmptyFilteredBody : EmptyBody;
        _emptyAddButton.Visible = !filtered;
        _emptyGuideShown = visible.Count == 0;
        _list.Visible = !_emptyGuideShown;
        _emptyGuide.Visible = _emptyGuideShown;
        UpdateSelectionStatus();
        LastSearchSyncMsForTest = (_searchClock.ElapsedMilliseconds - startMs).ToString("F1", CultureInfo.InvariantCulture);
    }

    /// <summary>F05：后台读独立快照，窗口可重绘可关闭；只在请求仍最新且未本地变更时回 UI 线程应用一次。</summary>
    private async Task RefreshFromDiskAsync(bool notifyOnError)
    {
        if (_manualRefreshRunning) return;
        _manualRefreshRunning = true;
        var svc = _svc;
        int localVersionAtStart = _itemsRevision;
        int requestRevision = localVersionAtStart;
        if (notifyOnError) _statusLabel.Text = "正在后台从磁盘刷新…";
        try
        {
            var snapshot = await Task.Run(() => svc.ReadIndexSnapshotFromDisk());
            bool hasRk = await Task.Run(VaultService.TryGetRecoveryKeyConfigured);
            if (IsDisposed || Disposing || !ReferenceEquals(_svc, svc)) return;
            // 若等待期间用户做了本地数据变更或切换了服务，直接丢弃过期快照
            if (_itemsRevision != localVersionAtStart) return;
            svc.ApplyIndexSnapshot(snapshot);
            _hasRecoveryKey = hasRk;
            _itemsRevision++;
            _renderedRevision = -1;
            RefreshList(false);
            ScheduleContainerPresenceProbe();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && _itemsRevision == requestRevision)
            {
                _statusLabel.Text = "刷新未完成：" + ex.Message;
                if (notifyOnError && Visible) Error("刷新未完成（已保留当前列表）：" + ex.Message);
            }
        }
        finally { _manualRefreshRunning = false; }
    }

    /// <summary>F04：容器 File.Exists 移到后台分批探测，按 ContainerPath 缓存；搜索时直接查字典。</summary>
    private void ScheduleContainerPresenceProbe()
    {
        try { _presenceCts?.Cancel(); } catch { }
        _presenceCts?.Dispose();
        _presenceCts = new CancellationTokenSource();
        var token = _presenceCts.Token;
        var snapshot = _svc.Items.Select(i => (i.Id, i.ContainerPath)).ToList();
        int revAtStart = _itemsRevision;

        _ = Task.Run(() =>
        {
            var results = new List<KeyValuePair<string, bool>>(snapshot.Count);
            foreach (var (id, path) in snapshot)
            {
                if (token.IsCancellationRequested) return;
                bool exists = false;
                try { exists = File.Exists(path); } catch { exists = false; }
                ContainerPresenceDiskQueriesForTest++;
                results.Add(new KeyValuePair<string, bool>(path, exists));
            }
            if (token.IsCancellationRequested || IsDisposed || Disposing) return;
            try
            {
                if (IsHandleCreated) BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || token.IsCancellationRequested) return;
                    // 若路径列表在探测期间变了，仅更新仍然匹配的 ContainerPath
                    var stillCurrent = new HashSet<string>(_svc.Items.Select(i => i.ContainerPath), StringComparer.OrdinalIgnoreCase);
                    bool changed = false;
                    foreach (var kv in results)
                    {
                        if (!stillCurrent.Contains(kv.Key)) continue;
                        if (!_containerPresence.TryGetValue(kv.Key, out bool old) || old != kv.Value)
                        {
                            _containerPresence[kv.Key] = kv.Value;
                            changed = true;
                        }
                    }
                    if (changed) { _presenceRevision++; RefreshList(false); }
                }));
            }
            catch (Exception) { }
        }, token);
    }

    private int CurrentRowCount => _list.VirtualMode ? _list.VirtualListSize : _list.Items.Count;

    private List<ListViewItem> GetSelectedRows()
    {
        var list = new List<ListViewItem>();
        if (_list.VirtualMode)
        {
            foreach (int idx in _list.SelectedIndices)
                if (idx >= 0 && idx < _list.VirtualListSize) list.Add(_list.Items[idx]);
        }
        else
        {
            foreach (ListViewItem row in _list.SelectedItems) list.Add(row);
        }
        return list;
    }

    private void ClearListRows()
    {
        if (_list.VirtualMode)
        {
            _list.VirtualListSize = 0;
            _virtualItems = new List<VaultItem>();
            _virtualRowCache = Array.Empty<ListViewItem?>();
        }
        else _list.Items.Clear();
        _renderedRevision = -1;
    }

    private ListViewItem BuildRow(VaultItem it)
    {
        string type = it.IsDirectory ? "文件夹" : "文件";
        if (it.Protected) type += " · 密码";
        bool? present = _containerPresence.TryGetValue(it.ContainerPath, out bool p) ? p : null;
        string origText = present == false ? it.OriginalPath + "   [容器缺失]" : it.OriginalPath;
        var row = new ListViewItem(new[] { it.Name, type, it.IsDirectory ? FormatSize(it.Size) + "*" : FormatSize(it.Size), origText,
            it.HiddenAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), it.Note })
        {
            Tag = it, ToolTipText = it.OriginalPath
        };
        if (present == false) row.ForeColor = Theme.RowMissing;
        return row;
    }

    private void OnRetrieveVirtualItem(object? sender, RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _virtualItems.Count) return;
        var row = e.ItemIndex < _virtualRowCache.Length ? _virtualRowCache[e.ItemIndex] : null;
        if (row == null)
        {
            row = BuildRow(_virtualItems[e.ItemIndex]);
            if (e.ItemIndex < _virtualRowCache.Length) _virtualRowCache[e.ItemIndex] = row;
        }
        e.Item = row;
    }

    /// <summary>状态栏显示多选数量（单选或未选时不占地方）。</summary>
    private void UpdateSelectionStatus()
    {
        int count = GetSelectedRows().Count;
        _selLabel.Text = count > 1 ? $"已选 {count} 项" : "";
        _selLabel.Visible = count > 1;
    }

    private VaultItem? Selected()
    {
        var rows = GetSelectedRows();
        return rows.Count == 0 ? null : rows[0].Tag as VaultItem;
    }

    /// <summary>Q-07：当前选中的全部条目（按列表顺序）。</summary>
    private List<VaultItem> SelectedItems() =>
        GetSelectedRows()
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
        else if (e.KeyCode == Keys.F5) { _ = RefreshFromDiskAsync(true); e.Handled = true; }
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

            RefreshAfterDataChange();
            bool renamed = result != null &&
                           !string.Equals(result.Path, item.OriginalPath, StringComparison.OrdinalIgnoreCase);
            _statusLabel.Text = renamed ? "已恢复（原位置占用，已改名）" : "已恢复：" + item.Name;
            if (result != null) Info(FormatSingleRestoreResult(item.OriginalPath, result));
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
                    ? $"确定彻底删除「{item.Name}」的密码保护文件？\n\n.fvlock 将进入回收站，数据不会恢复到原位置。\n\n{RecycleBinRecoveryGuidance(true)}"
                    : $"确定彻底删除「{item.Name}」？\n\n它将进入回收站，不会回到原位置。\n\n{RecycleBinRecoveryGuidance(false)}",
                "彻底删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        try
        {
            // 送回收站可能等待 shell，且要拿全局操作锁：放后台并显示进度，避免窗口假死
            await RunBusyAsync("正在删除到回收站…", () => _svc.DeleteForever(item));
            RefreshAfterDataChange();
            _statusLabel.Text = "已删除：" + item.Name + (item.Protected ? "（若从回收站还原，请先扫描并登记 .fvlock）" : "");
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

        RefreshAfterDataChange();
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
                "容器（.fv / .fvlock）会进入回收站，数据不会回到原位置。\n\n" +
                RecycleBinRecoveryGuidance(targets.Any(t => t.Protected)),
                "批量删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        BatchSummary? summary = null;
        bool completed = await RunBusyProgressAsync("正在批量删除…",
            (ct, status, _) => summary = _svc.DeleteMany(targets, status, ct));

        RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
        _hasRecoveryKey = VaultService.TryGetRecoveryKeyConfigured(); // 显式设置流程结束后更新缓存标志
        _rkLink.Visible = !_hasRecoveryKey;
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

            RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
            RefreshAfterDataChange();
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
    private async void EditNote()
    {
        if (_noteSaving) { _statusLabel.Text = "上一条备注仍在保存，请稍候…"; return; }
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }

        string? note = PromptForm.Show(this, "编辑备注",
            "给「" + item.Name + "」写个备注，方便以后认出来。备注只存在本机索引里，不要写密码或敏感内容。",
            item.Note ?? "", 200);
        if (note == null) return;

        _noteSaving = true;
        try
        {
            // F05：备注写入放后台（SetNote 内部只改最新磁盘记录的 Note 字段），窗口不弹模态锁可正常重绘/关闭
            _statusLabel.Text = "正在保存备注…";
            await Task.Run(() => _svc.SetNote(item, note));
            if (IsDisposed || Disposing) return;
            _itemsRevision++;
            _renderedRevision = -1;
            RefreshList(false);
            _statusLabel.Text = string.IsNullOrWhiteSpace(note)
                ? "已清除备注：" + item.Name
                : "已保存备注：" + item.Name;
        }
        catch (Exception ex)
        {
            if (!IsDisposed) Error(ex, "保存备注");
        }
        finally { _noteSaving = false; }
    }

    /// <summary>U06：单项与批量一致的恢复结果格式——改名原因、最终路径与全部收尾告警同时呈现。</summary>
    internal static string FormatSingleRestoreResult(string originalPath, RestoreResult result)
    {
        bool renamed = !string.Equals(result.Path, originalPath, StringComparison.OrdinalIgnoreCase);
        var lines = new List<string>
        {
            renamed
                ? "已恢复，但原位置已有同名项目，所以放到了：\n" + result.Path + "\n（原同名项目没有被覆盖。）"
                : "已恢复完成，位置：\n" + result.Path
        };
        if (result.Warnings.Count > 0)
            lines.Add("还需要注意以下事项（恢复已完成，但收尾未全部完成）：\n· " +
                      string.Join("\n· ", result.Warnings.Distinct()));
        return string.Join("\n\n", lines);
    }

    /// <summary>U07：区分 .fv 与 .fvlock 的回收站找回路径；.fvlock 删除时已注销台账，必须先扫描登记。</summary>
    internal static string RecycleBinRecoveryGuidance(bool protectedItem) => protectedItem
        ? "误删找回步骤：① 在回收站把 .fvlock 还原回原位置；② 在「工具 → 扫描并登记 .fvlock」选择它所在文件夹重新纳入台账；③ 若还需显示在主列表，再执行「从容器重建索引」（也可直接右键还原后的 .fvlock 选「取消加密」恢复原文件）。"
        : "误删找回步骤：① 在回收站把 .fv 还原回原来的保险箱目录（不要改名）；② 执行「工具 → 从容器重建索引」找回列表记录。";

    private void ShowLockManager() => LockManagerForm.Show(this, _svc);

    /// <summary>A-11：更换数据位置。迁移期间停掉闲置自动锁定，避免搬一半被自己锁上。</summary>
    private void ShowMoveVaultRoot()
    {
        _idle.Stop();
        try
        {
            MoveVaultForm.Show(this, _svc, () =>
            {
                RefreshAfterDataChange();
                _statusLabel.Text = "数据位置已更新";
            });
        }
        finally
        {
            _idle.Start();
        }
    }

    private bool _uninstallExitApproved;

    private void ShowUninstall()
    {
        var (exitRequested, dataRemovalApproved) = UninstallForm.Run(this, _svc);
        if (!exitRequested) return;
        if (!dataRemovalApproved)
        {
            Close();
            return;
        }

        // D04：删除计划晚于真正的退出决定。先在这里完成临时副本的保留/删除/取消选择：
        // 取消退出 → 不创建计划、不启动清理器；选择保留 → 加入保护集合，绝不进入清理清单。
        var open = VaultService.ListOwnOpenDirs();
        var approved = new List<string>();
        var protectedDirs = new List<string>();
        if (open.Count > 0)
        {
            string list = string.Join("\n", open.Take(5)) + (open.Count > 5 ? "\n…" : "");
            var choice = MessageBox.Show(
                $"退出前还有 {open.Count} 个打开的临时副本：\n\n{list}\n\n" +
                "是：保留副本并退出（清理器也不会删除它们）\n" +
                "否：删除这些副本并退出\n" +
                "取消：放弃退出和删除数据",
                "确认卸载并删除数据", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button1);
            if (choice == DialogResult.Cancel)
            {
                _statusLabel.Text = "已取消退出：保险箱配置与数据未删除。";
                return;
            }
            if (choice == DialogResult.Yes)
            {
                VaultService.KeepOpenDirs(open);
                protectedDirs.AddRange(open);
            }
            else approved.AddRange(open);
        }

        try
        {
            var plan = Uninstall.CreateRemovalPlan(Environment.ProcessId, Store.CurrentProcessStartTicks(),
                AppPaths.Root, approved, protectedDirs);
            if (!Uninstall.LaunchExternalCleaner(plan))
            {
                MessageBox.Show("无法启动退出后清理器，数据目录尚未删除。请关闭本程序后手动处理。\n" + AppPaths.Root,
                    "清理未启动", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("创建清理计划失败，未删除任何数据：" + ex.Message, "清理未启动",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        _uninstallExitApproved = true;
        Close();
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
