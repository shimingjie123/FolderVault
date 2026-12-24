using System.Drawing;
using System.Drawing.Drawing2D;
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
    private const int MainRowHeightDesign = 34;

    private IVaultService _svc;

    // ---- 主界面外框 ----
    private readonly Panel _canvas = new();
    private readonly Panel _header = new();
    private readonly Panel _overviewPanel = new();
    private readonly Panel _listCard = new();
    private readonly Panel _listHead = new();
    private readonly Panel _toolbar = new();
    private readonly UiButton _lockButton = new();
    private readonly UiChip _stateChip = new();
    private readonly UiStatCard _cardAll = new();
    private readonly UiStatCard _cardHidden = new();
    private readonly UiStatCard _cardProtected = new();
    private readonly UiStatCard _cardLocked = new();
    private readonly Label _listTitle = new();
    private readonly Label _listSummary = new();
    private MenuStrip _menu = new();
    private ContextMenuStrip _rowMenu;

    // ---- 列表与空态 ----
    private readonly UiListView _list = new();
    private readonly Panel _listHost = new();
    private readonly Panel _emptyGuide = new();
    private readonly Label _emptyTitle = new();
    private readonly Label _emptyBody = new();
    private Button _emptyAddButton = new();
    private UiButton _emptyResetButton = new();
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
    private readonly UiButton _openButton = new();
    private readonly UiButton _releaseButton = new();
    private readonly UiButton _deleteButton = new();
    private readonly UiButton _purgeButton = new();
    private readonly UiButton _refreshButton = new();
    private string _sortKey = "hidden";
    private bool _sortAsc;
    private bool _busy;
    private bool _emptyGuideShown;
    private MainRowFilter _kindFilter = MainRowFilter.All;
    private MainRowFilter _renderedKindFilter = MainRowFilter.All;

    // F04/F05：纯内存渲染快照与后台探测状态（搜索阶段绝不读盘或读配置）
    private readonly Dictionary<string, bool> _containerPresence = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _lockedSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, LockPresence> _lockedPresence = new(StringComparer.OrdinalIgnoreCase);
    private List<MainRow> _rowsCache = new();
    private int _rowsCacheRevision = -1;
    private bool _hasRecoveryKey = true; // 初值不触发读盘，后台刷新完成后校正
    private int _itemsRevision = 1;
    private int _renderedRevision = -1;
    private int _renderedPresenceRevision = -1;
    private int _presenceRevision;
    private string _renderedSearch = "";
    private string _renderedSortKey = "";
    private bool _renderedSortAsc;
    private bool _manualRefreshRunning;
    /// <summary>Q11：刷新请求序号，只有最新请求可应用快照。</summary>
    private int _refreshRequestSeq;
    private bool _noteSaving;
    /// <summary>P-B：批量恢复选中/切换模式期间屏蔽逐项 SelectedIndexChanged，避免 O(n²) 统计与重绘。</summary>
    private bool _suppressSelectionEvents;
    internal static int SelectionChangedEventsForTest;
    internal static int SelectionStatusUpdatesForTest;
    /// <summary>处于“已锁定、等待重新输入主密码”的遮罩阶段：期间任何后台回调都不得重绘列表。</summary>
    private bool _lockedOut;
    private CancellationTokenSource? _presenceCts;
    private CancellationTokenSource? _cleanupCts;
    /// <summary>超过阈值后启用 VirtualMode：只按可视窗口创建行对象，5000 行切换从 ~1.3s 降到 ~20-40ms。</summary>
    private const int VirtualRowThreshold = 200;
    private List<MainRow> _virtualItems = new();
    private ListViewItem?[] _virtualRowCache = Array.Empty<ListViewItem?>();
    private readonly System.Diagnostics.Stopwatch _searchClock = System.Diagnostics.Stopwatch.StartNew();
    internal static int ContainerPresenceDiskQueriesForTest;
    internal string LastSearchSyncMsForTest { get; private set; } = "0";
    internal string RenderedSearchForTest => _renderedSearch;

    /// <summary>防误删锁定项目的磁盘状态：正常 / 文件已不存在 / 所在磁盘暂不可用。</summary>
    private enum LockPresence { Present = 0, Missing = 1, Offline = 2 }

    /// <summary>测试用：空列表引导卡是否处于显示状态（Control.Visible 还取决于窗体本身是否已显示）。</summary>
    internal bool EmptyGuideShown => _emptyGuideShown;

    public MainForm(IVaultService svc)
    {
        _svc = svc;

        Text = "FolderVault · 文件夹保险箱";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        ClientSize = new Size(1080, 680);
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Theme.ApplyForm(this);
        BackColor = Theme.Canvas;
        Icon = AppIcon.Get();
        _rowMenu = Theme.NewContextMenu();

        // 停靠顺序：先加 Fill 的画布，再加顶栏（Top）与状态栏（Bottom）。
        // WinForms 按控件集合逆序停靠，后加的 Top/Bottom 才会占据外圈。
        BuildCanvas();
        BuildHeader();
        BuildStatus();

        KeyPreview = true;
        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        MouseMove += (_, _) => Touch();
        KeyDown += (_, _) => Touch();
        _list.MouseMove += (_, _) => Touch();
        _list.KeyDown += (_, _) => Touch();
        _list.SelectedIndexChanged += (_, _) => OnListSelectionChanged();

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
            _ = RunStartupCleanupAsync(); // P-E：启动临时副本清理后台执行 + 状态栏进度
        };
        RefreshList(false); // 首屏先用解锁时已有的内存索引渲染，不在 UI 线程再读一次磁盘
        _ = RefreshFromDiskAsync(false); // 后台核对其它实例新增项、锁台账与恢复密钥标志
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

    private void BuildCanvas()
    {
        _canvas.Dock = DockStyle.Fill;
        _canvas.BackColor = Theme.Canvas;
        _canvas.Padding = new Padding(UiScale.Px(16), UiScale.Px(14), UiScale.Px(16), UiScale.Px(12));

        BuildOverview();
        BuildListCard();

        // 先加 Fill 的列表卡，再加 Top 的总览卡，停靠逆序才会让总览在上方
        _canvas.Controls.Add(_listCard);
        _canvas.Controls.Add(_overviewPanel);
        Controls.Add(_canvas);
    }

    /// <summary>顶部四张总览卡：全部 / 隐藏 / 密码保护 / 防误删锁定；点卡片即可按保护方式筛选。</summary>
    private void BuildOverview()
    {
        _overviewPanel.Dock = DockStyle.Top;
        _overviewPanel.Height = UiScale.Px(92);
        _overviewPanel.BackColor = Theme.Canvas;
        _overviewPanel.Margin = Padding.Empty;
        _overviewPanel.Padding = Padding.Empty;

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 4,
            RowCount = 1,
            BackColor = Theme.Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        for (int i = 0; i < 4; i++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25F));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        ConfigureCard(_cardAll, MainRowFilter.All, "全部", "隐藏 / 密码 / 锁定", UiIconKind.Layers,
            Theme.NeutralTone, Theme.NeutralSoft, Theme.NeutralBorder);
        ConfigureCard(_cardHidden, MainRowFilter.Hidden, "隐藏", "原位置已移走", UiIconKind.Vault,
            Theme.HiddenTone, Theme.HiddenSoft, Theme.HiddenBorder);
        ConfigureCard(_cardProtected, MainRowFilter.Protected, "密码保护", "原地加密 .fvlock", UiIconKind.Key,
            Theme.ProtectedTone, Theme.ProtectedSoft, Theme.ProtectedBorder);
        ConfigureCard(_cardLocked, MainRowFilter.Locked, "防误删锁定", "原处只读防删", UiIconKind.Shield,
            Theme.LockedTone, Theme.LockedSoft, Theme.LockedBorder);

        int gap = UiScale.Px(10);
        int bottomGap = UiScale.Px(12);
        _cardAll.Margin = new Padding(0, 0, gap, bottomGap);
        _cardHidden.Margin = new Padding(0, 0, gap, bottomGap);
        _cardProtected.Margin = new Padding(0, 0, gap, bottomGap);
        _cardLocked.Margin = new Padding(0, 0, 0, bottomGap);

        foreach (UiStatCard card in new[] { _cardAll, _cardHidden, _cardProtected, _cardLocked })
        {
            card.Dock = DockStyle.Fill;
            grid.Controls.Add(card);
        }
        _overviewPanel.Controls.Add(grid);
    }

    private void ConfigureCard(UiStatCard card, MainRowFilter filter, string title, string caption,
        UiIconKind icon, Color tone, Color soft, Color border)
    {
        card.Title = title;
        card.Caption = caption;
        card.IconKind = icon;
        card.Tone = tone;
        card.ToneSoft = soft;
        card.ToneBorder = border;
        card.AccessibleName = $"只看「{title}」项目";
        card.Activated += (_, _) =>
        {
            Touch();
            if (_kindFilter == filter) return;
            _kindFilter = filter;
            RefreshList(false);
        };
    }

    private void BuildListCard()
    {
        _listCard.Dock = DockStyle.Fill;
        _listCard.BackColor = Theme.Surface;
        _listCard.Padding = new Padding(1);
        _listCard.Paint += (_, e) =>
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var bounds = new Rectangle(0, 0, Math.Max(4, _listCard.Width - 1), Math.Max(4, _listCard.Height - 1));
            using var path = Theme.RoundRect(bounds, UiScale.Px(10));
            using var pen = new Pen(Theme.CardBorder, 1f);
            g.DrawPath(pen, path);
        };
        _listCard.Resize += (_, _) => ApplyRoundedRegion(_listCard, UiScale.Px(10));

        BuildListHead();
        BuildList();
        BuildToolbar();

        _listCard.Controls.Add(_listHost); // Fill
        _listCard.Controls.Add(_listHead); // Top
        _listCard.Controls.Add(_toolbar);  // Bottom
    }

    private static void ApplyRoundedRegion(Control control, int radius)
    {
        if (control.Width <= 0 || control.Height <= 0) return;
        Region? old = control.Region;
        using var path = Theme.RoundRect(new Rectangle(0, 0, control.Width, control.Height), radius);
        control.Region = new Region(path);
        old?.Dispose();
    }

    /// <summary>列表卡片头部：标题 + 分类数量摘要 + 搜索框。</summary>
    private void BuildListHead()
    {
        _listHead.Dock = DockStyle.Top;
        _listHead.Height = UiScale.Px(62);
        _listHead.BackColor = Theme.Surface;
        _listHead.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.RowLine);
            e.Graphics.DrawLine(pen, 0, _listHead.Height - 1, _listHead.Width, _listHead.Height - 1);
        };

        _listTitle.Text = "受保护项目";
        _listTitle.Font = Theme.Ui(10.5F, FontStyle.Bold);
        _listTitle.ForeColor = Theme.Text;
        _listTitle.AutoSize = true;
        _listTitle.BackColor = Color.Transparent;

        _listSummary.Text = "";
        _listSummary.Font = Theme.Caption;
        _listSummary.ForeColor = Theme.TextMuted;
        _listSummary.AutoSize = true;
        _listSummary.BackColor = Color.Transparent;

        _search.PlaceholderText = "搜索名称 / 位置 / 备注";
        _search.InsetLeft = 32;
        _search.InsetRight = 30;
        _search.Font = Theme.Ui(9F);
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
            BackColor = Color.Transparent
        };

        _clearSearch.Text = "×";
        _clearSearch.Kind = UiButtonKind.Subtle;
        _clearSearch.Font = Theme.Ui(11F);
        _clearSearch.MinimumSize = Size.Empty;
        _clearSearch.AutoSize = false;
        _clearSearch.Padding = new Padding(0);
        _clearSearch.Size = new Size(22, 22);
        _clearSearch.TabStop = false;
        _clearSearch.Visible = false;
        _clearSearch.AccessibleName = "清空搜索";
        _clearSearch.Click += (_, _) =>
        {
            _search.Text = "";
            _search.Focus();
        };
        // 图标与清除按钮放进输入框内部，才能盖在输入框背景之上（同级控件会被输入框挡住）
        _search.Controls.Add(glyph);
        _search.Controls.Add(_clearSearch);

        _listHead.Controls.Add(_listTitle);
        _listHead.Controls.Add(_listSummary);
        _listHead.Controls.Add(_search);

        void LayoutHead()
        {
            int pad = UiScale.Px(18);
            _listTitle.Location = new Point(pad, UiScale.Px(10));
            _listSummary.Location = new Point(pad, UiScale.Px(34));

            int height = UiScale.Px(34);
            int searchW = Math.Min(UiScale.Px(320), Math.Max(UiScale.Px(190), _listHead.Width - UiScale.Px(380)));
            int searchX = Math.Max(pad, _listHead.Width - pad - searchW);
            _search.SetBounds(searchX, Math.Max(0, (_listHead.Height - height) / 2), searchW, height);
            glyph.Location = new Point(UiScale.Px(10), Math.Max(0, (height - glyph.Height) / 2));
            _clearSearch.Location = new Point(Math.Max(0, searchW - UiScale.Px(28)), Math.Max(0, (height - _clearSearch.Height) / 2));
        }
        _listHead.Resize += (_, _) => LayoutHead();
        LayoutHead();
    }

    /// <summary>自定义顶栏：品牌 + 内联菜单 + 解锁状态胶囊 + 立即锁定。</summary>
    private void BuildHeader()
    {
        _header.Dock = DockStyle.Top;
        _header.Height = UiScale.Px(64);
        _header.BackColor = Theme.Surface;
        _header.Paint += (_, e) =>
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var tile = new Rectangle(UiScale.Px(20), UiScale.Px(15), UiScale.Px(34), UiScale.Px(34));
            using (var path = Theme.RoundRect(tile, UiScale.Px(9)))
            using (var brush = new SolidBrush(Theme.Accent))
                g.FillPath(brush, path);
            float pad = tile.Width * 0.27f;
            UiDraw.Icon(g, UiIconKind.Vault,
                new RectangleF(tile.X + pad, tile.Y + pad, tile.Width - pad * 2, tile.Height - pad * 2), Color.White);
            using var pen = new Pen(Theme.Border);
            g.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        };

        var brand = Theme.Label("FolderVault", Theme.Ui(12.5F, FontStyle.Bold), Theme.Text);
        brand.Name = "BrandTitle";
        var sub = Theme.Label("文件夹保险箱", Theme.Caption, Theme.TextMuted);
        sub.Name = "BrandSub";

        _menu = BuildMenu();
        _menu.Dock = DockStyle.None;
        _menu.AutoSize = true;
        _menu.BackColor = Theme.Surface;

        _stateChip.Text = "已解锁";
        _stateChip.AccessibleName = "保险箱状态：已解锁";
        _stateChip.Size = new Size(UiScale.Px(78), UiScale.Px(26));

        _lockButton.Text = "立即锁定";
        _lockButton.Kind = UiButtonKind.Secondary;
        _lockButton.AutoSize = false;
        _lockButton.Font = Theme.Ui(9F);
        _lockButton.MinimumSize = Size.Empty;
        _lockButton.Size = new Size(UiScale.Px(92), UiScale.Px(32));
        _lockButton.Padding = new Padding(0);
        _lockButton.AccessibleName = "立即锁定保险箱";
        _lockButton.Click += (_, _) => LockNow();

        _header.Controls.Add(brand);
        _header.Controls.Add(sub);
        _header.Controls.Add(_menu);
        _header.Controls.Add(_stateChip);
        _header.Controls.Add(_lockButton);

        void LayoutHeader()
        {
            int pad = UiScale.Px(20);
            brand.Location = new Point(UiScale.Px(64), UiScale.Px(10));
            sub.Location = new Point(UiScale.Px(65), UiScale.Px(34));
            _lockButton.Location = new Point(_header.Width - pad - _lockButton.Width,
                Math.Max(0, (_header.Height - _lockButton.Height) / 2));
            _stateChip.Location = new Point(_lockButton.Left - UiScale.Px(10) - _stateChip.Width,
                Math.Max(0, (_header.Height - _stateChip.Height) / 2));
            int menuH = _menu.Height > 0 ? _menu.Height : _menu.PreferredSize.Height;
            int menuX = Math.Max(brand.Right + UiScale.Px(28), UiScale.Px(196));
            _menu.Location = new Point(menuX, Math.Max(0, (_header.Height - menuH) / 2));
        }
        _header.Resize += (_, _) => LayoutHeader();
        LayoutHeader();
        Controls.Add(_header);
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
        Theme.StyleList(_list, MainRowHeightDesign);
        _list.BorderStyle = BorderStyle.None;
        _list.BadgeColumn = 1;
        _list.Columns.Add("名称", 230);
        _list.Columns.Add("保护方式", 112);
        _list.Columns.Add("类型", 68);
        _list.Columns.Add("大小", 86, HorizontalAlignment.Right);
        _list.Columns.Add("原位置 / 路径", 320);
        _list.Columns.Add("时间", 140);
        _list.Columns.Add("备注", 120);
        // 默认按隐藏/锁定时间倒序，与 _sortKey/_sortAsc 保持一致
        _list.SortColumn = 5;
        _list.SortAscending = false;
        _list.AccessibleName = "受保护项目列表（隐藏 / 密码保护 / 防误删锁定）";
        _list.ShowItemToolTips = true;
        _list.ColumnClick += OnColumnClick;
        _list.RetrieveVirtualItem += OnRetrieveVirtualItem;
        _list.DoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += OnListKeyDown;
        _list.Resize += (_, _) => SizeColumns();
        _list.MouseDown += OnListMouseDown;
        _list.ContextMenuStrip = _rowMenu;
        _rowMenu.Opening += (_, _) => PopulateRowMenu();
        // Q-07：支持把文件/文件夹直接拖进主界面
        _list.AllowDrop = true;
        _list.DragEnter += OnDragEnter;
        _list.DragDrop += OnDragDrop;

        // A-10：列表为空时在同一区域显示新手引导卡（盖在列表上，不改变停靠顺序）
        BuildEmptyGuide();
        _listHost.Dock = DockStyle.Fill;
        _listHost.BackColor = Theme.Surface;
        _listHost.Padding = Padding.Empty;
        _listHost.Controls.Add(_emptyGuide);
        _listHost.Controls.Add(_list);
        SizeColumns();
    }

    /// <summary>A-10：空列表引导卡——第一次用的人不点菜单也知道文件藏哪了、怎么取回；筛选无结果时给出清空入口。</summary>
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
            Padding = new Padding(UiScale.Px(32), UiScale.Px(26), UiScale.Px(32), UiScale.Px(22))
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 5; i++) card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.CardBorder);
            var bounds = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
            using var path = Theme.RoundRect(bounds, UiScale.Px(12));
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.DrawPath(pen, path);
        };

        var emblemHost = new Panel
        {
            Size = new Size(UiScale.Px(60), UiScale.Px(60)),
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.None,
            Margin = new Padding(0, 0, 0, UiScale.Px(12))
        };
        emblemHost.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, emblemHost.Width - 1, emblemHost.Height - 1);
            using var path = Theme.RoundRect(r, UiScale.Px(16));
            using var fill = new SolidBrush(Theme.AccentSoft);
            using var pen = new Pen(Theme.AccentBorder);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
        };
        var emblem = new UiIcon
        {
            Kind = UiIconKind.Vault,
            IconColor = Theme.Accent,
            BackColor = Color.Transparent,
            Size = new Size(UiScale.Px(28), UiScale.Px(28))
        };
        emblemHost.Controls.Add(emblem);
        void CenterEmblem() => emblem.Location = new Point(
            Math.Max(0, (emblemHost.Width - emblem.Width) / 2),
            Math.Max(0, (emblemHost.Height - emblem.Height) / 2));
        emblemHost.Resize += (_, _) => CenterEmblem();
        CenterEmblem();

        _emptyTitle.AutoSize = true;
        _emptyTitle.Font = Theme.Ui(14F, FontStyle.Bold);
        _emptyTitle.ForeColor = Theme.Text;
        _emptyTitle.Text = EmptyTitle;
        _emptyTitle.Margin = new Padding(0, 0, 0, 10);

        _emptyBody.AutoSize = true;
        _emptyBody.MaximumSize = new Size(UiScale.Px(640), 0);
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
        guideButton.Margin = new Padding(0, 2, 10, 2);
        _emptyResetButton = ActionButton("查看全部项目", ResetEmptyFilter, UiButtonKind.Secondary);
        _emptyResetButton.Margin = new Padding(0, 2, 0, 2);
        _emptyResetButton.Visible = false;
        actions.Controls.Add(_emptyAddButton);
        actions.Controls.Add(guideButton);
        actions.Controls.Add(_emptyResetButton);

        var foot = Theme.Label(AppPaths.VaultLocationHint() + "，请不要手动删除或改名。",
            Theme.Caption, Theme.TextMuted);
        foot.MaximumSize = new Size(UiScale.Px(640), 0);

        card.Controls.Add(emblemHost, 0, 0);
        card.Controls.Add(_emptyTitle, 0, 1);
        card.Controls.Add(_emptyBody, 0, 2);
        card.Controls.Add(actions, 0, 3);
        card.Controls.Add(foot, 0, 4);
        outer.Controls.Add(card, 0, 0);
        _emptyGuide.Controls.Add(outer);
    }

    /// <summary>空态里的主按钮：清空搜索 / 清空搜索与筛选 / 查看全部项目（按当前状态自适应）。</summary>
    private void ResetEmptyFilter()
    {
        _searchTimer.Stop();
        if (_search.TextLength > 0) _search.Text = "";
        _kindFilter = MainRowFilter.All;
        RefreshList(false);
    }

    /// <summary>按可用宽度分配 7 列列宽，避免高 DPI 或窄窗口下表头/徽标被截断。</summary>
    private void SizeColumns()
    {
        if (_list.Columns.Count < 7) return;
        int width = _list.Visible ? _list.ClientSize.Width : Math.Max(0, _listHost.ClientSize.Width - 2);
        if (width <= 20) return;

        // 行数多到会出现竖向滚动条时，先把它的宽度让出来，否则最后一列会被挤出横向滚动条
        if (CurrentRowCount > 0)
        {
            int rowH = UiScale.Px(MainRowHeightDesign);
            int bodyHeight = Math.Max(0, _list.ClientSize.Height - UiScale.Px(30));
            if (CurrentRowCount * rowH + UiScale.Px(30) > bodyHeight)
                width -= SystemInformation.VerticalScrollBarWidth;
        }

        int M(string s) => TextRenderer.MeasureText(s, _list.Font).Width;
        int kindW = Math.Max(104, M("防误删锁定") + 56);
        int typeW = Math.Max(M("类型"), M("文件夹")) + 26;
        int sizeW = Math.Max(M("大小"), M("999.9 MB")) + 24;
        int timeW = Math.Max(M("时间"), M("2026-12-23 23:59")) + 24;
        int noteW = Math.Max(M("备注") + 56, 98);
        int nameMin = Math.Max(UiScale.Px(170), M("名称") + UiScale.Px(100));
        int locMin = Math.Max(UiScale.Px(150), M("原位置 / 路径") + UiScale.Px(54));

        int fixedW = kindW + typeW + sizeW + timeW + noteW;
        int remaining = Math.Max(nameMin + locMin, width - fixedW);
        int nameW = Math.Clamp(remaining * 37 / 100, nameMin, Math.Max(nameMin, remaining - locMin));
        int locW = Math.Max(locMin, remaining - nameW);

        int overflow = nameW + fixedW + locW - width;
        if (overflow > 0) locW = Math.Max(90, locW - overflow);
        overflow = nameW + fixedW + locW - width;
        if (overflow > 0) nameW = Math.Max(110, nameW - overflow);

        _list.Columns[0].Width = nameW;
        _list.Columns[1].Width = kindW;
        _list.Columns[2].Width = typeW;
        _list.Columns[3].Width = sizeW;
        _list.Columns[4].Width = locW;
        _list.Columns[5].Width = timeW;
        _list.Columns[6].Width = noteW;
    }

    /// <summary>Q-17：点列标题排序，同一列再点切换升降序。</summary>
    private void OnColumnClick(object? sender, ColumnClickEventArgs e)
    {
        string key = e.Column switch
        {
            0 => "name",
            1 => "kind",
            2 => "type",
            3 => "size",
            4 => "original",
            6 => "note",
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
        _toolbar.Dock = DockStyle.Bottom;
        _toolbar.Height = UiScale.Px(60);
        _toolbar.BackColor = Theme.SurfaceAlt;
        _toolbar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.RowLine);
            e.Graphics.DrawLine(pen, 0, 0, _toolbar.Width, 0);
        };

        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(UiScale.Px(14), UiScale.Px(12), UiScale.Px(14), UiScale.Px(12)),
            Margin = Padding.Empty,
            BackColor = Theme.SurfaceAlt
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var normal = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Theme.SurfaceAlt
        };
        // A-10：核心功能必须在主界面有入口，而且第一步就是"选文件"，不是先选操作
        var addBtn = ToolbarButton("＋ 选择文件 / 文件夹…", () => ShowAddDialog(), UiButtonKind.Primary);
        addBtn.Margin = new Padding(0, 1, UiScale.Px(12), 1);
        normal.Controls.Add(addBtn);
        normal.Controls.Add(VerticalSeparator());

        ConfigureToolbarButton(_openButton, "打开", OpenSelected);
        ConfigureToolbarButton(_releaseButton, "解除保护", () => ReleaseSelectedAsync());
        ConfigureToolbarButton(_refreshButton, "刷新", () => _ = RefreshFromDiskAsync(true));
        normal.Controls.Add(_openButton);
        normal.Controls.Add(_releaseButton);
        normal.Controls.Add(_refreshButton);

        // 危险操作单独放在右侧，避免和日常操作误点
        var danger = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            BackColor = Theme.SurfaceAlt
        };
        ConfigureToolbarButton(_purgeButton, "移除失效记录", () => PurgeMissingRecord());
        ConfigureToolbarButton(_deleteButton, "彻底删除", () => DeleteSelected(), UiButtonKind.Danger);
        _deleteButton.Margin = new Padding(0, 1, 0, 1);
        _purgeButton.Visible = false;
        danger.Controls.Add(_purgeButton);
        danger.Controls.Add(_deleteButton);

        bar.Controls.Add(normal, 0, 0);
        bar.Controls.Add(danger, 1, 0);
        _toolbar.Controls.Add(bar);
    }

    private static UiButton ActionButton(string text, Action handler, UiButtonKind kind = UiButtonKind.Secondary)
    {
        var b = Theme.Button(text, kind);
        b.MinimumSize = new Size(88, 34);
        b.Margin = new Padding(0, 2, 8, 2);
        b.Click += (_, _) => handler();
        return b;
    }

    private static UiButton ToolbarButton(string text, Action handler, UiButtonKind kind = UiButtonKind.Secondary)
    {
        var b = Theme.Button(text, kind);
        b.AutoSize = true;
        b.MinimumSize = new Size(76, 34);
        b.Margin = new Padding(0, 1, 8, 1);
        b.Click += (_, _) => handler();
        return b;
    }

    private static void ConfigureToolbarButton(UiButton b, string text, Action handler, UiButtonKind kind = UiButtonKind.Secondary)
    {
        b.Text = text;
        b.Kind = kind;
        b.AutoSize = true;
        b.MinimumSize = new Size(76, 34);
        b.Margin = new Padding(0, 1, 8, 1);
        b.Click += (_, _) => handler();
    }

    /// <summary>工具栏里的分组竖线：把主操作、日常操作、危险操作在视觉上分开。</summary>
    private static Panel VerticalSeparator() => new()
    {
        Width = 1,
        Height = 20,
        BackColor = Theme.Border,
        Margin = new Padding(2, 8, 12, 8)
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

    private async Task RunAddFlow(AddMode mode, List<string> targets,
        bool askConfirm = true, string? relockOnFailure = null, bool unlockLockedWithoutPrompt = false)
    {
        if (targets.Count == 0) return;

        string modeName = ModeName(mode);
        string list = string.Join("\n",
            targets.Take(8).Select(p => "  · " + LeafNameOf(p)));
        if (targets.Count > 8) list += "\n  …共 " + targets.Count + " 项";

        // 先确认“要处理哪些项目”，再去解除防误删锁定。
        // 顺序反过来时，用户在这里点「取消」，上一步已经解除的锁定却不会恢复——保护被悄悄拿掉。
        if (askConfirm && MessageBox.Show(
                $"即将{modeName}以下 {targets.Count} 项：\n\n{list}\n\n{ModeExplain(mode)}\n\n继续吗？",
                "添加到保险箱", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1) != DialogResult.OK)
            return;

        // 逻辑联动：已处于防误删锁定的项目，隐藏 / 原地加密前必须先解除（与资源管理器右键菜单的限制一致）。
        // P-C：路径字典匹配与磁盘/锁状态查询放到后台，批量项目时不再在 UI 线程逐项探测与线性查找。
        var lockedTargets = new List<(string Path, LockEntry? Entry)>();
        var unlockedTargets = new List<string>();
        if (mode != AddMode.LockOnly && targets.Count > 0)
        {
            var lockSnapshot = _svc.LockedPaths.ToList();
            await RunBusyAsync("正在核对防误删锁定状态…", () =>
            {
                var byPath = new Dictionary<string, LockEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in lockSnapshot)
                {
                    if (string.IsNullOrEmpty(e.Path)) continue;
                    byPath[e.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)] = e;
                }
                foreach (var p in targets)
                {
                    bool exists;
                    try { exists = File.Exists(p) || Directory.Exists(p); } catch (Exception) { exists = false; }
                    if (!exists) continue;
                    string key = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    byPath.TryGetValue(key, out LockEntry? entry);
                    if (entry != null || FileLock.IsLocked(p)) lockedTargets.Add((p, entry));
                }
            });
        }

        if (lockedTargets.Count > 0)
        {
            if (!unlockLockedWithoutPrompt)
            {
                string names = string.Join("\n", lockedTargets.Take(8).Select(x => "  · " + LeafNameOf(x.Path)));
                if (lockedTargets.Count > 8) names += "\n  …共 " + lockedTargets.Count + " 项";
                if (MessageBox.Show(
                        $"以下 {lockedTargets.Count} 项当前处于防误删锁定，必须先解除锁定才能{(mode == AddMode.Hide ? "隐藏" : "加密")}：\n\n{names}\n\n是否现在解除锁定并继续？",
                        "先解除防误删锁定", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                        MessageBoxDefaultButton.Button1) != DialogResult.Yes)
                    return;
            }

            // P-C + Q08：逐项解除放到后台并显示进度/响应取消；只有文件状态与台账状态都确认一致才允许进入转换。
            var svcForUnlock = _svc;
            // U2：按项记录解除结果（文件锁是否真的解除、台账是否同步），取消后逐项补偿并核对，不再笼统提示“已全部恢复”
            var unlockAttempts = new List<UnlockAttempt>();
            bool unlockCompleted = await RunBusyCancellableAsync("正在解除防误删锁定…", (ct, progress) =>
            {
                int done = 0;
                foreach (var (path, entry) in lockedTargets)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report($"正在解除防误删锁定 {++done}/{lockedTargets.Count}：{LeafNameOf(path)}");
                    string label = LeafNameOf(path);
                    bool fileUnlocked;
                    bool ledgerSynced;
                    string why = "";
                    try
                    {
                        if (entry != null)
                        {
                            if (svcForUnlock is VaultService vs)
                            {
                                var outcome = vs.UnlockEntryDetailed(entry);
                                fileUnlocked = outcome.Success;
                                ledgerSynced = outcome.Success && outcome.LedgerSynced;
                                why = outcome.Message;
                            }
                            else
                            {
                                fileUnlocked = svcForUnlock.UnlockEntry(entry);
                                ledgerSynced = fileUnlocked;
                                if (!fileUnlocked) why = (svcForUnlock as VaultService)?.LastLockOperationMessage ?? "解除未完成";
                            }
                        }
                        else
                        {
                            FileLockResult ur = FileLock.Unlock(path);
                            fileUnlocked = ur.Ok;
                            ledgerSynced = ur.Ok;
                            if (!fileUnlocked) why = ur.Message.Length > 0 ? ur.Message : "该锁定不是由本程序添加，无法自动解除。";
                        }
                    }
                    catch (Exception ex)
                    {
                        fileUnlocked = false;
                        ledgerSynced = false;
                        why = ex.Message;
                    }
                    lock (unlockAttempts)
                    {
                        unlockAttempts.Add(new UnlockAttempt
                        {
                            Path = path, FileUnlocked = fileUnlocked, LedgerSynced = ledgerSynced, Note = why
                        });
                    }
                }
            });
            var unlockedNow = unlockAttempts.Where(x => x.FileUnlocked)
                .Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            unlockedTargets.AddRange(unlockedNow); // 供转换结束后的统一补偿恢复使用（跨外层作用域）
            var origAttr = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, entry) in lockedTargets)
                origAttr[path] = entry?.OriginalAttributes ?? 0;

            if (!unlockCompleted)
            {
                // 用户在解除锁定阶段取消：未开始的项不再处理；已解除（或已动文件）的项逐项恢复原锁定并核对
                int attempted = unlockAttempts.Count;
                int changed = unlockedNow.Count;
                List<string> cancelWarnings = new();
                RelockOutcome comp = new();
                if (changed > 0)
                    comp = await RelockWithRetryAsync(unlockedNow, origAttr, cancelWarnings);
                unlockedTargets.Clear(); // 已在取消分支内完成补偿/报告，不再进入后续转换的补偿
                RefreshAfterDataChange();
                var summary = new List<string>
                {
                    "已取消：本次没有开始转换。",
                    "解除阶段共处理 " + attempted + "/" + lockedTargets.Count + " 项，其中 " + changed + " 项的文件锁被解除。"
                };
                foreach (var a in unlockAttempts.Where(x => x.FileUnlocked && !x.LedgerSynced))
                    summary.Add("· 「" + LeafNameOf(a.Path) + "」文件锁已解除但台账当时未同步" +
                                (a.Note.Length > 0 ? "：" + a.Note : "") + "；补偿时已按原状态重新登记核对。");
                if (changed == 0)
                {
                    _statusLabel.Text = "已取消：未开始转换，未改动任何防误删锁定。";
                    summary.Add("没有防误删锁定被解除，无需恢复。");
                }
                else if (comp.Failed.Count == 0)
                {
                    _statusLabel.Text = "已取消：未开始转换，" + comp.Relocked.Count + " 项防误删锁定已逐项恢复并核对。";
                    summary.Add("已逐项恢复并核对：" + comp.Relocked.Count + " 项防误删锁定（文件锁与台账均已确认）。");
                    if (cancelWarnings.Count > 0) summary.Add("注意：\n" + string.Join("\n", cancelWarnings.Distinct().Take(5)));
                }
                else
                {
                    _statusLabel.Text = "已取消：有 " + comp.Failed.Count + " 项防误删锁定未能恢复，请查看清单。";
                    summary.Add("以下 " + comp.Failed.Count + " 项未能恢复原来的防误删锁定（文件锁或台账登记未确认）：");
                    summary.Add(string.Join("\n", comp.Failed.Take(12).Select(x => "  · " + x)));
                    summary.Add("请点击「重试恢复」；若仍失败，请在「工具 → 防误删锁管理」中对这些项目重新加锁。");
                    if (cancelWarnings.Count > 0) summary.Add("注意：\n" + string.Join("\n", cancelWarnings.Distinct().Take(5)));
                }
                var icon = comp.Failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information;
                MessageBox.Show(string.Join("\n", summary), "已取消", MessageBoxButtons.OK, icon);
                return;
            }

            // 逐项解除阶段结束：未完全解除（文件锁或台账任一未确认）的项列出并排除出后续转换
            var unlockProblems = unlockAttempts
                .Where(x => !x.FileUnlocked || !x.LedgerSynced)
                .Select(x => LeafNameOf(x.Path) + " —— " +
                             (x.Note.Length > 0 ? x.Note : (!x.FileUnlocked ? "解除未完成" : "台账未同步")))
                .ToList();
            var unlockedPaths = unlockedNow.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (unlockProblems.Count > 0)
            {
                MessageBox.Show(
                    $"以下 {unlockProblems.Count} 项未能完成解除防误删锁定（文件锁或台账未确认），本次不会处理：\n\n" +
                    string.Join("\n", unlockProblems.Distinct().Take(6)) +
                    "\n\n可稍后重试，或在「工具 → 防误删锁管理」中查看。",
                    "先解除防误删锁定", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                var lockedByPath = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var (path, _) in lockedTargets)
                    lockedByPath[path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)] =
                        unlockedPaths.Contains(path);
                targets = targets.Where(p =>
                {
                    string key = p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    return !lockedByPath.TryGetValue(key, out bool ok) || ok;
                }).ToList();
                RefreshAfterDataChange();
                if (targets.Count == 0)
                {
                    if (unlockedNow.Count > 0)
                    {
                        var leftover = await RelockWithRetryAsync(unlockedNow, origAttr, null);
                        unlockedTargets.Clear();
                        if (leftover.Failed.Count > 0)
                            MessageBox.Show("另有 " + leftover.Failed.Count + " 项已解除的防误删锁定未能恢复：\n" +
                                            string.Join("\n", leftover.Failed.Take(8).Select(x => "  · " + x)) +
                                            "\n\n请在「工具 → 防误删锁管理」中重新加锁。",
                                "防误删锁定恢复未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                    return;
                }
            }
        }

        var ok = new List<string>();
        var fail = new List<string>();
        var warnings = new List<string>();

        bool completed = await RunBusyCancellableAsync($"正在{modeName}…", (ct, progress) =>
            RunAdd(mode, targets, ok, fail, warnings, ct, progress));

        RefreshAfterDataChange();

        // 为转换而解锁的项目里，凡是最后仍留在原处的（取消、失败、没轮到）都要把原来的防误删锁定恢复，
        // 不能让一次取消/失败就把保护永久拿掉。
        if (unlockedTargets.Count > 0)
        {
            // U2：补偿恢复同样逐项核对结果；失败项保留在 warnings 并提示可重试/到锁管理页处理，不静默吞掉
            var relockResult = await RelockWithRetryAsync(unlockedTargets, null, warnings);
            if (relockResult.Relocked.Count > 0)
            {
                if (relockOnFailure != null && relockResult.Relocked.Any(p => SamePath(p, relockOnFailure)))
                    warnings.Add("转入保险箱未完成，已恢复该项目原来的防误删锁定。");
                else
                    warnings.Add("未完成转换的项目已恢复原来的防误删锁定：" +
                                 string.Join("、", relockResult.Relocked.Take(5).Select(LeafNameOf)));
                RefreshAfterDataChange();
            }
            if (relockResult.Failed.Count > 0)
                warnings.Add("有 " + relockResult.Failed.Count + " 项未能恢复原来的防误删锁定，请在「工具 → 防误删锁管理」中重试加锁：" +
                             string.Join("；", relockResult.Failed.Take(5)));
        }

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
                AddMode.ProtectInPlace => "原位置现在是「名字.fvlock」。想还原：双击查看，或在这里选中后点「取消加密」。",
                _ => "锁定只防误删，文件仍在原处；它会出现在主界面的「防误删锁定」里，选中后可一键解除，或在资源管理器右键「解除防误删锁定」。"
            });
        }
        if (fail.Count > 0) lines.Add($"失败 {fail.Count} 项：\n" + string.Join("\n", fail.Take(10)));
        if (warnings.Count > 0) lines.Add("注意：\n" + string.Join("\n", warnings.Distinct().Take(5)));
        if (lines.Count == 0) lines.Add("没有处理任何项目。");

        MessageBox.Show(string.Join("\n\n", lines), "添加到保险箱",
            MessageBoxButtons.OK, fail.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>P-C：把补偿性重新锁定放到后台执行，返回实际恢复锁定的路径，警告合并回调用方列表。</summary>
    private sealed class UnlockAttempt
    {
        public string Path = "";
        public bool FileUnlocked;
        public bool LedgerSynced;
        public string Note = "";
    }

    /// <summary>U2：补偿性重新锁定的逐项结果（恢复成功、仍未恢复、需要重试的项）。</summary>
    private sealed class RelockOutcome
    {
        public List<string> Relocked { get; } = new();
        public List<string> Failed { get; } = new();
        public List<string> FailedPaths { get; } = new();
    }

    /// <summary>P-C：把补偿性重新锁定放到后台执行，返回逐项结果，警告合并回调用方列表。</summary>
    private async Task<RelockOutcome> RelockTargetsInBackgroundAsync(IEnumerable<string> unlockedPaths, List<string>? warnings,
        Dictionary<string, int>? originalAttributes = null)
    {
        var paths = unlockedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        RelockOutcome result = new();
        await RunBusyAsync("正在恢复未完成项目的防误删锁定…", () =>
        {
            result = RelockUnfinishedTargets(paths, null, originalAttributes);
        });
        if (warnings != null)
            warnings.AddRange(result.Failed);
        return result;
    }

    /// <summary>
    /// U2：补偿性恢复并逐项核对；失败项询问用户是否重试（最多 3 轮），最终仍未恢复的项进入返回的 Failed 清单，
    /// 绝不把“结果未知/部分失败”报告成“已全部恢复”。
    /// </summary>
    private async Task<RelockOutcome> RelockWithRetryAsync(IEnumerable<string> unlockedPaths,
        Dictionary<string, int>? originalAttributes, List<string>? warnings)
    {
        var remaining = unlockedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var total = new RelockOutcome();
        var last = new RelockOutcome();
        for (int attempt = 1; attempt <= 3 && remaining.Count > 0; attempt++)
        {
            last = await RelockTargetsInBackgroundAsync(remaining, null, originalAttributes);
            total.Relocked.AddRange(last.Relocked);
            foreach (var f in last.Failed) total.Failed.Add(f);
            if (last.Failed.Count == 0) break;
            remaining = last.FailedPaths.ToList();
            if (attempt >= 3) break;

            var detail = string.Join("\n", last.Failed.Take(8).Select(x => "  · " + x));
            if (last.Failed.Count > 8) detail += "\n  …共 " + last.Failed.Count + " 项";
            var answer = MessageBox.Show(this,
                "以下 " + last.Failed.Count + " 项未能恢复原来的防误删锁定（文件锁或台账登记未确认）：\n\n" + detail +
                "\n\n是否立即重试？\n选择「否」后，可在「工具 → 防误删锁管理」中手动重新加锁。",
                "防误删锁定未完全恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1);
            if (answer != DialogResult.Yes) break;
        }
        if (last.Failed.Count > 0)
        {
            total.Failed.Clear();
            total.Failed.AddRange(last.Failed);
        }
        if (warnings != null && last.Failed.Count > 0)
            warnings.Add("有 " + last.Failed.Count + " 项防误删锁定未能恢复：" + string.Join("；", last.Failed.Take(5)));
        return total;
    }

    /// <summary>
    /// 转换流程中为解除防误删锁定而临时解锁的项目：转换结束后如果仍留在原处，就恢复原来的锁定并重新登记台账。
    /// 返回逐项结果（已恢复 / 失败原因）；失败项绝不静默吞掉。只在后台任务中调用，不访问界面控件。
    /// </summary>
    private RelockOutcome RelockUnfinishedTargets(IEnumerable<string> unlockedPaths, List<string>? warnings,
        Dictionary<string, int>? originalAttributes = null)
    {
        var result = new RelockOutcome();
        foreach (string path in unlockedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string leaf = LeafNameOf(path);
            try
            {
                bool stillThere = File.Exists(path) || Directory.Exists(path);
                if (!stillThere) continue; // 已成功转入保险箱/已加密，不再恢复锁定

                if (FileLock.IsLocked(path))
                {
                    // 已处于锁定状态：可能是上一轮补偿已恢复文件锁但台账登记失败，或别处已加锁。
                    // 核对台账：缺少登记时只补登记（可重试），已有登记才算真正恢复完成。
                    if (_svc.LockedPaths.Any(e => SamePath(e.Path, path)))
                    {
                        result.Relocked.Add(path);
                        continue;
                    }
                    try
                    {
                        int attr = originalAttributes != null && originalAttributes.TryGetValue(path, out var oa) ? oa : 0;
                        _svc.RegisterLock(path, Directory.Exists(path), attr);
                    }
                    catch (Exception ex)
                    {
                        result.Failed.Add("「" + leaf + "」文件锁已在位，但台账登记仍失败：" + ex.Message);
                        result.FailedPaths.Add(path);
                        continue;
                    }
                    result.Relocked.Add(path);
                    continue;
                }

                FileLockResult lr = FileLock.Lock(path);
                if (!lr.Ok)
                {
                    result.Failed.Add(leaf + " —— " + lr.Message);
                    result.FailedPaths.Add(path);
                    continue;
                }
                if (!lr.InheritedOnly)
                {
                    try { _svc.RegisterLock(path, Directory.Exists(path), lr.OriginalAttributes); }
                    catch (Exception ex)
                    {
                        // 文件锁已恢复但台账登记失败：列入失败清单，重试时只需补登记（见下方已锁定分支）
                        result.Failed.Add("「" + leaf + "」文件锁已恢复，但没能记入台账（可在锁管理页解除/重新加锁）：" + ex.Message);
                        result.FailedPaths.Add(path);
                        continue;
                    }
                }
                result.Relocked.Add(path);
            }
            catch (Exception ex)
            {
                result.Failed.Add(leaf + " —— " + ex.Message);
                result.FailedPaths.Add(path);
            }
        }
        if (warnings != null) warnings.AddRange(result.Failed);
        return result;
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
                // 已在台账中的项目保持原记录，不再重置锁定时间；结果仍算成功
                if (_svc.LockedPaths.Any(e => SamePath(e.Path, p)))
                {
                    ok.Add(name);
                    continue;
                }
                var lr = FileLock.Lock(p);
                if (lr.Ok)
                {
                    ok.Add(name);
                    // 由上级文件夹继承来的锁定没有写进这个项目自己的 ACL：不登记台账，否则会变成永远解除不掉的幽灵记录
                    if (!lr.InheritedOnly)
                    {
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
            AutoSize = false,
            Height = UiScale.Px(28),
            BackColor = Theme.Canvas,
            ForeColor = Theme.TextSecondary,
            Padding = new Padding(UiScale.Px(12), 0, UiScale.Px(12), UiScale.Px(2))
        };
        strip.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.RowLine);
            e.Graphics.DrawLine(pen, 0, 0, strip.Width, 0);
        };
        _statusLabel.Text = "";
        _statusLabel.ForeColor = Theme.TextSecondary;
        _statusLabel.Font = Theme.Caption;

        _selLabel.ForeColor = Theme.Accent;
        _selLabel.Font = Theme.Ui(8.5F, FontStyle.Bold);
        _selLabel.Margin = new Padding(8, 3, 0, 2);
        _selLabel.Visible = false;

        _qaLink.Text = "未设置密保问题，点击设置";
        _qaLink.ToolTipText = "打开「设置密保问题」窗口";
        _qaLink.IsLink = true;
        _qaLink.Font = Theme.Caption;
        _qaLink.LinkColor = Theme.Warning;
        _qaLink.ActiveLinkColor = Theme.Danger;
        _qaLink.VisitedLinkColor = Theme.Warning;
        _qaLink.Visible = false;
        _qaLink.Click += (_, _) => ConfigureSecurityQuestions();

        // A-10：常驻找回入口，新手不用翻菜单也知道文件藏哪了
        _howLink.Text = "怎么找回？";
        _howLink.ToolTipText = "查看：隐藏的文件在哪、怎么恢复原位（含图文步骤）";
        _howLink.IsLink = true;
        _howLink.Font = Theme.Caption;
        _howLink.LinkColor = Theme.Accent;
        _howLink.ActiveLinkColor = Theme.AccentPressed;
        _howLink.VisitedLinkColor = Theme.Accent;
        _howLink.Click += (_, _) => GuideForm.Show(this, () => ShowAddDialog());

        // A-03：忘记主密码时最可靠的后路，值得在状态栏常驻提醒
        _rkLink.Text = "未设置恢复密钥，点击设置";
        _rkLink.ToolTipText = "生成一张 12 位恢复密钥，忘记主密码时用它重置";
        _rkLink.IsLink = true;
        _rkLink.Font = Theme.Caption;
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

    private MenuStrip BuildMenu()
    {
        var menu = new MenuStrip
        {
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.Ui(9.5F),
            GripStyle = ToolStripGripStyle.Hidden,
            Padding = new Padding(UiScale.Px(2), UiScale.Px(3), UiScale.Px(2), UiScale.Px(3)),
            AutoSize = true
        };

        var file = TopMenu("文件(&F)");
        AddDropItem(file.DropDownItems, "添加文件/文件夹(&A)…", () => ShowAddDialog());
        AddDropSeparator(file.DropDownItems);
        AddDropItem(file.DropDownItems, "刷新(&R)", () => _ = RefreshFromDiskAsync(true));
        AddDropItem(file.DropDownItems, "立即锁定(&L)", LockNow);
        AddDropItem(file.DropDownItems, "打开数据目录(&D)", OpenDataFolder);
        AddDropSeparator(file.DropDownItems);
        AddDropItem(file.DropDownItems, "退出(&X)", Close);

        var act = TopMenu("操作(&A)");
        AddDropItem(act.DropDownItems, "打开(&O)", OpenSelected);
        AddDropItem(act.DropDownItems, "解除所选保护(&R)…", () => ReleaseSelectedAsync());
        AddDropItem(act.DropDownItems, "彻底删除(&D)", () => DeleteSelected());
        AddDropItem(act.DropDownItems, "移除失效记录(&M)", () => PurgeMissingRecord());
        AddDropSeparator(act.DropDownItems);
        AddDropItem(act.DropDownItems, "编辑备注(&N)…", () => EditNote());
        AddDropItem(act.DropDownItems, "复制路径(&C)", () => CopyPath());
        AddDropItem(act.DropDownItems, "在资源管理器中显示(&S)", RevealSelectedInExplorer);

        var tools = TopMenu("工具(&T)");
        AddDropItem(tools.DropDownItems, "注册右键菜单(&G)", RegisterMenu);
        AddDropItem(tools.DropDownItems, "注销右键菜单(&U)", UnregisterMenu);
        AddDropSeparator(tools.DropDownItems);
        AddDropItem(tools.DropDownItems, "修改主密码(&P)", ChangePassword);
        AddDropItem(tools.DropDownItems, "设置/更新密保问题(&S)", ConfigureSecurityQuestions);
        AddDropItem(tools.DropDownItems, "设置恢复密钥(&Y)…", ConfigureRecoveryKey);
        AddDropItem(tools.DropDownItems, "从容器重建索引(&B)", () => _ = RebuildIndex());
        AddDropItem(tools.DropDownItems, "更改保险箱数据位置(&R)…", ShowMoveVaultRoot);
        AddDropSeparator(tools.DropDownItems);
        AddDropItem(tools.DropDownItems, "扫描并登记 .fvlock(&L)…", ScanProtected);
        AddDropItem(tools.DropDownItems, "清理离线磁盘/失效登记(&V)…", DiscardUnavailable);
        AddDropItem(tools.DropDownItems, "撤销上次清理(&U)…", UndoLastDiscard);
        AddDropItem(tools.DropDownItems, "导出诊断信息(&D)…", ExportDiagnostics);
        AddDropItem(tools.DropDownItems, "入口与集成(&I)…", ShowIntegration);
        AddDropItem(tools.DropDownItems, "处理恢复日志冲突(&C)…", QuarantineJournals);
        AddDropItem(tools.DropDownItems, "防误删锁管理(&K)…", ShowLockManager);
        AddDropItem(tools.DropDownItems, "健康检查(&H)…", () =>
            {
                if (HealthForm.Show(this, _svc))
                    OnHealthRepairApplied();
            });
        AddDropItem(tools.DropDownItems, "环境体检(&N)…", () => EnvironmentForm.ShowFor(this));
        AddDropSeparator(tools.DropDownItems);
        AddDropItem(tools.DropDownItems, "导出配置恢复副本(&E)…", ExportConfigBackup);
        AddDropItem(tools.DropDownItems, "从恢复副本导入(&M)…", ImportConfigBackup);
        AddDropItem(tools.DropDownItems, "打开恢复日志目录(&J)", OpenJournalFolder);

        var help = TopMenu("帮助(&H)");
        AddDropItem(help.DropDownItems, "隐藏的文件在哪 / 怎么找回(&W)…",
            () => GuideForm.Show(this, () => ShowAddDialog()));
        AddDropSeparator(help.DropDownItems);
        AddDropItem(help.DropDownItems, "检查更新(&C)…", CheckForUpdate);
        AddDropSeparator(help.DropDownItems);
        AddDropItem(help.DropDownItems, "使用说明(&H)", ShowHelp);
        AddDropItem(help.DropDownItems, "卸载与清理向导(&U)…", ShowUninstall);
        AddDropItem(help.DropDownItems, "关于(&A)", ShowAbout);

        menu.Items.AddRange(new ToolStripItem[] { file, act, tools, help });
        Theme.StyleDropDowns(menu);
        MainMenuStrip = menu;
        return menu;
    }

    private static ToolStripMenuItem TopMenu(string text) => new(text)
    {
        Padding = new Padding(UiScale.Px(9), UiScale.Px(5), UiScale.Px(9), UiScale.Px(5))
    };

    private static ToolStripMenuItem AddDropItem(ToolStripItemCollection items, string text, Action handler)
    {
        var mi = new ToolStripMenuItem(text)
        {
            Padding = new Padding(UiScale.Px(4), UiScale.Px(5), UiScale.Px(4), UiScale.Px(5))
        };
        mi.Click += (_, _) => handler();
        items.Add(mi);
        return mi;
    }

    private static void AddDropSeparator(ToolStripItemCollection items) => items.Add(new ToolStripSeparator());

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
            try { _cleanupCts?.Cancel(); } catch { }
            _cleanupCts?.Dispose();
            // 右键菜单是独立创建的（不在窗体组件容器里），不会随 Control.Dispose 自动释放
            _list.ContextMenuStrip = null;
            _rowMenu.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>退出前让用户决定是否保留仍打开的临时明文副本，避免吞掉未保存的编辑。</summary>
    private static void ShowTempWorkspaceFailure(string headline, List<string> failed, List<string> pending, string advice)
    {
        var lines = new List<string>();
        lines.AddRange(failed.Take(5));
        lines.AddRange(pending.Take(Math.Max(0, 5 - lines.Count)));
        if (failed.Count + pending.Count > lines.Count) lines.Add("…");
        MessageBox.Show(headline + "\n\n" + string.Join("\n", lines) + "\n\n" + advice +
                        "\n\n已取消退出，不会清理任何未确认的副本。",
            "FolderVault · 临时副本", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// <summary>退出前让用户决定是否保留仍打开的临时明文副本，避免吞掉未保存的编辑。</summary>
    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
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
                // Q18：逐目录核对保留结果；有任何一个未能确认持久保留就中止退出，让用户先另存/重试
                var kept = VaultService.KeepOpenDirsDetailed(open);
                if (!kept.AllKept)
                {
                    e.Cancel = true;
                    ShowTempWorkspaceFailure("未能确认保留以下临时副本（保留标记可能不可写）：", kept.KeepFailed,
                        kept.Pending, "这些副本仍保留在原处。请先把需要的内容另存到其它位置，或修复目录权限后重试退出。");
                    return;
                }
                return;
            }
            // 用户明确选择“删除副本并退出”：只删这批 open 目录，与自动清扫的保守保留语义分开
            var deleted = VaultService.DeleteOpenDirsExplicitlyDetailed(open);
            if (!deleted.AllDeleted)
            {
                e.Cancel = true;
                ShowTempWorkspaceFailure("有临时副本未能删除（可能正被其它程序占用）：", deleted.DeleteFailed,
                    deleted.Pending, "已保留未删除的副本，未修改任何编辑器里的内容。请关闭占用程序后重试，或选择“保留”退出。");
                return;
            }
        }

        // 确认真的要退出后才停探测：上面选了「取消」时后台状态探测必须继续可用
        try { _presenceCts?.Cancel(); } catch { }
        // F4：退出回调里不再启动“发后不管”的后台清扫——进程退出后线程池不会继续运行，结果不可知。
        // 未完成（含被保留/占用）的临时副本登记仍在 pending.json 中（清理本身可重入且幂等），
        // 下次启动的后台清理会按最新登记重新核对并继续；需要立即删除的路径已在上面同步等待结果。
    }

    /// <summary>P-E：启动清理在后台运行，状态栏实时显示进度；失败时保留现场并提示。</summary>
    private async Task RunStartupCleanupAsync()
    {
        try
        {
            try { _cleanupCts?.Cancel(); } catch { }
            _cleanupCts?.Dispose();
            _cleanupCts = new CancellationTokenSource();
            var token = _cleanupCts.Token;
            var progress = new Progress<string>(msg =>
            {
                if (!IsDisposed && !Disposing && !_lockedOut) _statusLabel.Text = msg;
            });
            int failed = await Task.Run(() => VaultService.CleanupLeftovers(progress, token), token);
            if (IsDisposed || Disposing || token.IsCancellationRequested) return;
            if (failed > 0)
            {
                _statusLabel.Text = "临时副本清理完成：有 " + failed + " 项保守保留待处理";
                if (Visible) Error("有 " + failed + " 个临时明文目录未能自动清理（可能被占用，或打开后被编辑过）。\n\n" +
                                   "已保留现场并写入审计日志。确认不再需要后可手动删除 " +
                                   Path.Combine(Path.GetTempPath(), "FolderVault") + " 下对应目录。");
            }
        }
        catch (Exception ex)
        {
            Audit.Log("cleanup", "startup-bg-fail|" + ex.GetType().Name);
        }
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
        if (_busy || _noteSaving)
        {
            // 备注还在后台写盘：此时清零密钥/重读索引会把保存打断或写到旧会话上，等写完再锁
            _idle.Start();
            if (_noteSaving) _statusLabel.Text = "正在保存备注，请稍候再锁定…";
            return;
        }
        _lockedOut = true;

        Audit.Log("lock", "idle");
        try { _presenceCts?.Cancel(); } catch { }
        _itemsRevision++; // 让在途后台刷新/搜索回调失效，不重新点亮已锁定界面
        _renderedRevision = -1;
        _rowsCacheRevision = -1;
        _rowsCache = new List<MainRow>();
        _containerPresence.Clear();
        _lockedSizes.Clear();
        _lockedPresence.Clear();
        ClearListRows();
        UpdateOverview(new List<MainRow>());
        UpdateSelectionStatus();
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
                    _lockedOut = false;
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
                _lockedOut = false;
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

    /// <summary>本地操作已更新服务 Items / 锁台账后的界面同步：只做内存渲染 + 后台容器/锁定项目在盘探测。</summary>
    private void RefreshAfterDataChange()
    {
        if (_lockedOut) return; // 锁屏期间不得把清空后的列表重新点亮
        _itemsRevision++;
        _rowsCacheRevision = -1;
        RefreshList(false);
        ScheduleContainerPresenceProbe();
    }

    /// <summary>把内存里的保险箱索引与防误删锁台账拼成统一行（纯内存，不读盘）。</summary>
    private List<MainRow> GetOrBuildRows()
    {
        if (_rowsCacheRevision == _itemsRevision) return _rowsCache;

        var vaultPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = _svc.Items;
        var rows = new List<MainRow>(items.Count + _svc.LockedPaths.Count);
        foreach (var it in items)
        {
            rows.Add(MainRow.FromItem(it));
            vaultPaths.Add(it.OriginalPath);
            vaultPaths.Add(it.ContainerPath);
        }
        foreach (var entry in _svc.LockedPaths)
        {
            // 已经在保险箱里的项目（含 .fvlock 容器）不再重复显示成锁定项
            if (vaultPaths.Contains(entry.Path)) continue;
            long size = _lockedSizes.TryGetValue(entry.Path, out long s) ? s : 0;
            rows.Add(MainRow.FromLock(entry, size));
        }

        _rowsCache = rows;
        _rowsCacheRevision = _itemsRevision;
        return rows;
    }

    /// <summary>
    /// 纯内存搜索/排序渲染。reloadFromDisk=false 时零磁盘文件探测、零配置读取；
    /// 连续重复同一筛选/排序且数据未变时直接返回，不重复 Clear/重建行对象。
    /// </summary>
    private void RefreshList(bool reloadFromDisk)
    {
        long startMs = _searchClock.ElapsedMilliseconds;
        string? lockRefreshNotice = null;
        if (reloadFromDisk)
        {
            bool indexLoaded = false;
            try
            {
                _svc.RefreshFromDisk();
                indexLoaded = true;
                _hasRecoveryKey = VaultService.TryGetRecoveryKeyConfigured();
                _itemsRevision++;
                _rowsCacheRevision = -1;
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "刷新未完成：" + ex.Message;
                if (Visible) Error("刷新未完成，已保留当前列表：" + ex.Message);
            }
            if (indexLoaded)
            {
                // Q09：索引刷新与锁台账刷新分别核对；锁台账失败保留上次成功结果，并明确显示“锁登记未刷新”
                try { _svc.RefreshLockLedger(); }
                catch (Exception ex)
                {
                    lockRefreshNotice = "锁登记未刷新（显示上次成功结果）：" + ex.Message;
                    Audit.Log("lock", "refresh-failed");
                }
            }
        }

        string search = _search.Text;
        if (_renderedRevision == _itemsRevision && _renderedPresenceRevision == _presenceRevision &&
            _renderedKindFilter == _kindFilter &&
            string.Equals(_renderedSearch, search, StringComparison.Ordinal) &&
            string.Equals(_renderedSortKey, _sortKey, StringComparison.Ordinal) &&
            _renderedSortAsc == _sortAsc)
        {
            LastSearchSyncMsForTest = (_searchClock.ElapsedMilliseconds - startMs).ToString("F1", CultureInfo.InvariantCulture);
            return;
        }

        var allRows = GetOrBuildRows();

        // U02：以稳定 Key 记锚点（保险箱记录用 Id，锁定项目用规范化路径），而不是只看旧行号
        // P-B：直接按行模型收集选中项，避免为统计而构造/渲染每个虚拟 ListViewItem（旧路径 1000 选会分配大量 UI 行）。
        var selectedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in SelectedMainRows())
        {
            string key = row.Key;
            if (key.Length > 0) selectedKeys.Add(key);
        }
        string? focusedKey = _list.FocusedItem != null ? NullIfEmpty(KeyOf(_list.FocusedItem)) : null;
        string? topAnchorKey = null;
        int oldTopIndex = 0;
        try
        {
            if (_list.TopItem != null)
            {
                topAnchorKey = NullIfEmpty(KeyOf(_list.TopItem));
                oldTopIndex = _list.TopItem.Index;
            }
        }
        catch (Exception) { }

        var visible = MainRowQuery.Apply(allRows, search, _kindFilter, _sortKey, _sortAsc);
        _list.BeginUpdate();
        _suppressSelectionEvents = true;
        try
        {
            // 大数据集的子筛选（含 0 命中）保持 VirtualMode，避免在筛选过程中来回切换句柄模式
            bool wantVirtual = _list.VirtualMode
                ? allRows.Count > VirtualRowThreshold
                : visible.Count > VirtualRowThreshold;
            if (_list.VirtualMode != wantVirtual)
            {
                // Q12：WinForms 禁止在 "VirtualMode=false 且原生 Items 非空" 时直接切到 VirtualMode，
                // 反向切换前也要先清虚拟大小。必须先清原生项/虚拟大小，再切换模式。
                if (wantVirtual)
                {
                    _list.VirtualListSize = 0;
                    _list.Items.Clear();       // 普通模式先清空原生项
                    _list.VirtualMode = true;  // 再启用虚拟模式
                }
                else
                {
                    _list.VirtualListSize = 0; // 先清虚拟大小
                    _list.VirtualMode = false; // 再关闭虚拟模式
                    _list.Items.Clear();
                }
            }

            var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < visible.Count; i++) indexByKey[visible[i].Key] = i;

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
                _virtualItems = new List<MainRow>();
                _virtualRowCache = Array.Empty<ListViewItem?>();
                _list.Items.Clear();
                foreach (var r in visible) _list.Items.Add(BuildRow(r));
            }

            // 恢复选中集合（批量关闭事件：只在 finally 后统一刷新一次工具栏与状态栏）
            var restoredSelectedIndices = new List<int>();
            if (selectedKeys.Count > 0)
            {
                for (int i = 0; i < visible.Count; i++)
                    if (selectedKeys.Contains(visible[i].Key))
                    {
                        _list.Items[i].Selected = true;
                        restoredSelectedIndices.Add(i);
                    }
            }

            int focusIndex = focusedKey != null && indexByKey.TryGetValue(focusedKey, out int fi)
                ? fi
                : restoredSelectedIndices.Count > 0 ? restoredSelectedIndices[0] : -1;
            if (focusIndex >= 0) _list.Items[focusIndex].Focused = true;

            int topIndexToRestore = topAnchorKey != null && indexByKey.TryGetValue(topAnchorKey, out int ti)
                ? ti
                : visible.Count > 0 ? Math.Clamp(oldTopIndex, 0, visible.Count - 1) : -1;
            if (topIndexToRestore >= 0) _list.TopItem = _list.Items[topIndexToRestore];

            _renderedRevision = _itemsRevision;
            _renderedPresenceRevision = _presenceRevision;
            _renderedKindFilter = _kindFilter;
            _renderedSearch = search;
            _renderedSortKey = _sortKey;
            _renderedSortAsc = _sortAsc;
        }
        finally
        {
            _suppressSelectionEvents = false;
            _list.EndUpdate();
        }

        UpdateOverview(allRows);
        UpdateListHeadSummary(allRows);
        string filter = visible.Count == allRows.Count ? "" : $"（已筛选，共 {allRows.Count} 项）";
        _statusLabel.Text = $"显示 {visible.Count} 项{filter} · 已解锁" +
                            (lockRefreshNotice != null ? " · 锁登记未刷新（显示上次结果）" : "");
        if (lockRefreshNotice != null && Visible) Error(lockRefreshNotice);

        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
        _rkLink.Visible = !_hasRecoveryKey; // 用缓存标志，不在搜索时读 config.json

        UpdateEmptyState(allRows, visible.Count, search);
        UpdateSelectionStatus();
        LastSearchSyncMsForTest = (_searchClock.ElapsedMilliseconds - startMs).ToString("F1", CultureInfo.InvariantCulture);
    }

    /// <summary>刷新总览四张卡片的数量和选中态。</summary>
    private void UpdateOverview(List<MainRow> allRows)
    {
        int hidden = 0, protectedCount = 0, locked = 0;
        foreach (var r in allRows)
        {
            if (r.Kind == MainRowKind.Hidden) hidden++;
            else if (r.Kind == MainRowKind.Protected) protectedCount++;
            else locked++;
        }

        _cardAll.Count = hidden + protectedCount + locked;
        _cardHidden.Count = hidden;
        _cardProtected.Count = protectedCount;
        _cardLocked.Count = locked;
        _cardAll.Active = _kindFilter == MainRowFilter.All;
        _cardHidden.Active = _kindFilter == MainRowFilter.Hidden;
        _cardProtected.Active = _kindFilter == MainRowFilter.Protected;
        _cardLocked.Active = _kindFilter == MainRowFilter.Locked;

        _cardAll.AccessibleName = $"全部受保护项目，共 {hidden + protectedCount + locked} 项";
        _cardHidden.AccessibleName = $"隐藏项目，共 {hidden} 项";
        _cardProtected.AccessibleName = $"密码保护项目，共 {protectedCount} 项";
        _cardLocked.AccessibleName = $"防误删锁定项目，共 {locked} 项";
    }

    private void UpdateListHeadSummary(List<MainRow> allRows)
    {
        int hidden = 0, protectedCount = 0, locked = 0;
        foreach (var r in allRows)
        {
            if (r.Kind == MainRowKind.Hidden) hidden++;
            else if (r.Kind == MainRowKind.Protected) protectedCount++;
            else locked++;
        }
        int total = hidden + protectedCount + locked;
        if (_kindFilter == MainRowFilter.All)
        {
            _listSummary.Text = total == 0
                ? "还没有受保护的项目"
                : $"共 {total} 项 · 隐藏 {hidden} · 密码保护 {protectedCount} · 防误删锁定 {locked}";
            return;
        }
        int current = _kindFilter switch
        {
            MainRowFilter.Hidden => hidden,
            MainRowFilter.Protected => protectedCount,
            _ => locked
        };
        _listSummary.Text = $"当前只看「{FilterName(_kindFilter)}」· {current} 项（全部 {total} 项）";
    }

    private static string FilterName(MainRowFilter filter) => filter switch
    {
        MainRowFilter.Hidden => "隐藏",
        MainRowFilter.Protected => "密码保护",
        MainRowFilter.Locked => "防误删锁定",
        _ => "全部"
    };

    private void UpdateEmptyState(List<MainRow> allRows, int visibleCount, string search)
    {
        bool showEmpty = visibleCount == 0;
        _emptyGuideShown = showEmpty;
        _list.Visible = !showEmpty;
        _emptyGuide.Visible = showEmpty;
        if (!showEmpty) return;

        bool searching = !string.IsNullOrWhiteSpace(search);
        int total = allRows.Count;
        if (searching)
        {
            string q = search.Trim();
            if (q.Length > 18) q = q[..18] + "…";
            string scope = _kindFilter == MainRowFilter.All ? "" : $"（当前只看「{FilterName(_kindFilter)}」）";
            _emptyTitle.Text = EmptyFilteredTitle;
            _emptyBody.Text = $"没有找到匹配「{q}」的记录{scope}。\n\n可以换个更短的关键词，或点下方按钮显示全部项目。已保存的文件不会因为搜索而消失。";
            _emptyAddButton.Visible = false;
            _emptyResetButton.Text = _kindFilter == MainRowFilter.All ? "清空搜索" : "清空搜索与筛选";
            _emptyResetButton.Visible = true;
            return;
        }

        if (total == 0)
        {
            _emptyTitle.Text = EmptyTitle;
            _emptyBody.Text = EmptyBody;
            _emptyAddButton.Visible = true;
            _emptyResetButton.Visible = false;
            return;
        }

        // 整体有数据、但当前筛选的保护方式还没有项目：说明这类怎么加、去哪儿操作
        _emptyTitle.Text = _kindFilter switch
        {
            MainRowFilter.Hidden => "还没有隐藏到保险箱的项目",
            MainRowFilter.Protected => "还没有设置密码保护的项目",
            MainRowFilter.Locked => "还没有锁定防误删的项目",
            _ => EmptyFilteredTitle
        };
        _emptyBody.Text = _kindFilter switch
        {
            MainRowFilter.Hidden =>
                "被隐藏到保险箱的文件和文件夹会出现在这里，原位置不再保留它。\n\n" +
                "点下方「＋ 选择文件 / 文件夹…」，选好后选「隐藏到保险箱」即可；取回时选中它点「恢复原位」。",
            MainRowFilter.Protected =>
                "在原地加密成 .fvlock 的文件会出现在这里：文件还在原目录，但必须输入主密码才能查看。\n\n" +
                "点下方「＋ 选择文件 / 文件夹…」，选好后选「原地加密」即可；还原时选中它点「取消加密」。",
            MainRowFilter.Locked =>
                "被锁定防误删的项目会留在这里方便查看和解锁：文件仍在原处，只是不能误删或误改。\n\n" +
                "在资源管理器里右键文件或文件夹 →「锁定防误删」，或点下方「＋ 选择文件 / 文件夹…」后选「仅锁定防误删」。",
            _ => EmptyFilteredBody
        };
        _emptyAddButton.Visible = true;
        _emptyResetButton.Text = "查看全部项目";
        _emptyResetButton.Visible = true;
    }

    private void ApplyLockRefreshNotice(string detail, bool notifyOnError)
{
        _statusLabel.Text = _statusLabel.Text + " · 锁登记未刷新（显示上次结果）";
        if (notifyOnError && Visible) Error("刷新部分未完成：锁登记未刷新，已保留上次成功的锁清单。\n" + detail);
    }

    /// <summary>
    /// Q11：后台只读捕获完整快照（配置代际/根/索引/锁清单），不修改任何共享状态；
    /// UI 线程核对会话代际、刷新请求序号与本地更新序号后一次应用。读失败保留当前列表与本地变更。
    /// </summary>
    private async Task RefreshFromDiskAsync(bool notifyOnError)
    {
        if (_manualRefreshRunning) return;
        _manualRefreshRunning = true;
        var svc = _svc;
        int requestId = ++_refreshRequestSeq;
        int localVersionAtStart = _itemsRevision;
        if (notifyOnError) _statusLabel.Text = "正在后台从磁盘刷新…";
        try
        {
            // S1：后台读盘前先把命令行（--lock/--unlock）登记的待处理锁并入台账，再取同一时点快照，
            // 这样刷新既能看到命令行新登记，也不会用缺少 pending 的旧台账覆盖它们。
            string drainError = "";
            var snapshot = await Task.Run(() =>
            {
                try { svc.DrainPendingLocks(); }
                catch (Exception ex) { drainError = ex.Message; }
                return svc.CaptureRefreshSnapshot();
            });
            bool hasRk = await Task.Run(VaultService.TryGetRecoveryKeyConfigured);
            if (IsDisposed || Disposing || !ReferenceEquals(_svc, svc) || requestId != _refreshRequestSeq) return;

            if (!snapshot.Ok)
            {
                // 读失败：不前移根、不清本地变更，保留当前列表；若是旧请求已被本地更新覆盖则静默
                if (_itemsRevision != localVersionAtStart) RefreshAfterDataChange();
                _statusLabel.Text = "刷新未完成：" + snapshot.Error;
                if (notifyOnError && Visible) Error("刷新未完成（已保留当前列表）：" + snapshot.Error);
                return;
            }

            if (_itemsRevision != localVersionAtStart)
            {
                // 等待期间本地发生了变更：丢弃过期快照避免覆盖，界面走本地变更刷新
                RefreshAfterDataChange();
                if (snapshot.LockFailed) ApplyLockRefreshNotice(snapshot.LockError, notifyOnError);
                return;
            }

            if (!svc.ApplyRefreshSnapshot(snapshot))
            {
                // S3：服务层拒绝说明快照已过期（捕获后已有本地写入开始/已有更新代际/磁盘已被改写）。
                // 旧请求被拒绝属于正常并发，不弹过期错误；只有配置代际真的变了才提示重新解锁。
                if (!ReferenceEquals(_svc, svc)) return;
                if (!string.Equals(snapshot.ConfigId, svc.ConfigId, StringComparison.OrdinalIgnoreCase))
                {
                    const string msg = "解锁会话已过期（配置代际已变化），请重新启动并解锁。已保留当前列表。";
                    _statusLabel.Text = "刷新未完成：" + msg;
                    if (notifyOnError && Visible) Error("刷新未完成：" + msg);
                }
                else
                {
                    // 过期快照被丢弃：保留当前（更新的）列表，按本地状态重新渲染；磁盘上的更新会在下一次刷新时读到
                    RefreshAfterDataChange();
                    _statusLabel.Text = "刷新未完成：刷新期间数据已更新，已保留最新列表，请稍后重试。";
                }
                return;
            }
            _hasRecoveryKey = hasRk;
            _itemsRevision++;
            _rowsCacheRevision = -1;
            _renderedRevision = -1;
            RefreshList(false);
            if (!string.IsNullOrEmpty(drainError)) ApplyLockRefreshNotice(drainError, notifyOnError);
            else if (snapshot.LockFailed) ApplyLockRefreshNotice(snapshot.LockError, notifyOnError);
            ScheduleContainerPresenceProbe();
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && requestId == _refreshRequestSeq && _itemsRevision == localVersionAtStart)
            {
                _statusLabel.Text = "刷新未完成：" + ex.Message;
                if (notifyOnError && Visible) Error("刷新未完成（已保留当前列表）：" + ex.Message);
            }
        }
        finally { _manualRefreshRunning = false; }
    }

    /// <summary>F04：容器 File.Exists 与锁定项目在盘状态/大小移到后台探测；搜索时只查字典。</summary>
    private void ScheduleContainerPresenceProbe()
    {
        try { _presenceCts?.Cancel(); } catch { }
        _presenceCts?.Dispose();
        _presenceCts = new CancellationTokenSource();
        var token = _presenceCts.Token;
        var snapshot = _svc.Items.Select(i => (i.Id, i.ContainerPath)).ToList();
        var lockSnapshot = _svc.LockedPaths.Select(e => (e.Path, e.IsDirectory)).ToList();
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

            var lockResults = new List<(string Path, LockPresence Presence, long Size)>(lockSnapshot.Count);
            foreach (var (path, isDir) in lockSnapshot)
            {
                if (token.IsCancellationRequested) return;
                bool exists = false;
                long size = 0;
                try
                {
                    if (isDir)
                    {
                        exists = Directory.Exists(path);
                    }
                    else if (File.Exists(path))
                    {
                        exists = true;
                        try { size = new FileInfo(path).Length; } catch (Exception) { size = 0; }
                    }
                }
                catch (Exception) { exists = false; }

                LockPresence presence;
                if (exists) presence = LockPresence.Present;
                else
                {
                    bool offline;
                    try { offline = VaultService.IsLockTargetOffline(path); } catch (Exception) { offline = false; }
                    presence = offline ? LockPresence.Offline : LockPresence.Missing;
                }
                lockResults.Add((path, presence, size));
            }

            if (token.IsCancellationRequested || IsDisposed || Disposing) return;
            try
            {
                if (IsHandleCreated) BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || token.IsCancellationRequested) return;

                    // 若路径列表在探测期间变了，仅更新仍然匹配的项目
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

                    bool lockMetaChanged = false;
                    var currentLocks = new HashSet<string>(_svc.LockedPaths.Select(e => e.Path), StringComparer.OrdinalIgnoreCase);
                    foreach (var (path, presence, size) in lockResults)
                    {
                        if (!currentLocks.Contains(path)) continue;
                        if (!_lockedPresence.TryGetValue(path, out LockPresence oldPresence) || oldPresence != presence)
                        {
                            _lockedPresence[path] = presence;
                            lockMetaChanged = true;
                        }
                        if (!_lockedSizes.TryGetValue(path, out long oldSize) || oldSize != size)
                        {
                            _lockedSizes[path] = size;
                            lockMetaChanged = true;
                        }
                    }

                    if (lockMetaChanged)
                    {
                        _rowsCacheRevision = -1;
                        _itemsRevision++;
                        _renderedRevision = -1;
                    }
                    if (changed) _presenceRevision++;
                    if (changed || lockMetaChanged) RefreshList(false);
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
            _virtualItems = new List<MainRow>();
            _virtualRowCache = Array.Empty<ListViewItem?>();
        }
        else _list.Items.Clear();
        _renderedRevision = -1;
    }

    private static string KeyOf(ListViewItem row) => row.Tag switch
    {
        VaultItem it => "v:" + it.Id,
        LockEntry le => "l:" + le.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant(),
        _ => ""
    };

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private UiRowItem BuildRow(MainRow row)
    {
        string status = row.StatusLabel;
        string location;
        string tip;
        Color? locationFore = null;
        UiRowGlyph glyph;
        Color glyphTone, glyphSoft, badgeBack, badgeFore, badgeBorder;

        if (row.Item is { } it)
        {
            bool? present = _containerPresence.TryGetValue(it.ContainerPath, out bool p) ? p : null;
            location = present == false ? it.OriginalPath + "   [容器缺失]" : it.OriginalPath;
            if (present == false) locationFore = Theme.RowMissing;
            tip = it.Protected
                ? it.OriginalPath + "\n密码保护文件：" + it.ContainerPath + "\n右键可打开、在资源管理器中显示或取消加密。"
                : it.OriginalPath + "\n已隐藏到保险箱；右键可打开、恢复原位或彻底删除。";
            (glyph, glyphTone, glyphSoft) = row.Kind == MainRowKind.Protected
                ? (UiRowGlyph.Key, Theme.ProtectedTone, Theme.ProtectedSoft)
                : (UiRowGlyph.Vault, Theme.HiddenTone, Theme.HiddenSoft);
            (badgeBack, badgeFore, badgeBorder) = row.Kind == MainRowKind.Protected
                ? (Theme.ProtectedSoft, Theme.ProtectedTone, Theme.ProtectedBorder)
                : (Theme.HiddenSoft, Theme.HiddenTone, Theme.HiddenBorder);
        }
        else
        {
            var entry = row.Lock!;
            LockPresence presence = _lockedPresence.TryGetValue(entry.Path, out LockPresence pr) ? pr : LockPresence.Present;
            location = entry.Path;
            if (presence == LockPresence.Offline) location += "   [磁盘暂不可用]";
            else if (presence == LockPresence.Missing) location += "   [已不存在]";
            if (presence != LockPresence.Present) locationFore = Theme.RowMissing;
            tip = entry.Path +
                  "\n防误删锁定（未加密，文件仍在原处）。\n右键可打开、在资源管理器中显示或解除锁定；也可转为隐藏 / 原地加密。";
            (glyph, glyphTone, glyphSoft) = (UiRowGlyph.Shield, Theme.LockedTone, Theme.LockedSoft);
            (badgeBack, badgeFore, badgeBorder) = (Theme.LockedSoft, Theme.LockedTone, Theme.LockedBorder);
        }

        string sizeText = row.Kind == MainRowKind.Locked
            ? (row.IsDirectory || row.Size <= 0 ? "—" : FormatSize(row.Size))
            : row.IsDirectory ? FormatSize(row.Size) + "*" : FormatSize(row.Size);
        string[] cells =
        {
            row.Name,
            status,
            row.TypeLabel,
            sizeText,
            location,
            row.Time == default ? "—" : row.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            row.Note
        };

        var item = new UiRowItem(cells)
        {
            Tag = row.Item != null ? (object)row.Item : row.Lock!,
            ToolTipText = tip,
            Glyph = glyph,
            GlyphTone = glyphTone,
            GlyphSoft = glyphSoft,
            BadgeText = status,
            BadgeBack = badgeBack,
            BadgeFore = badgeFore,
            BadgeBorder = badgeBorder
        };
        if (locationFore.HasValue) item.SubItems[4].ForeColor = locationFore.Value;
        return item;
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

    private void OnListSelectionChanged()
    {
        SelectionChangedEventsForTest++;
        if (_suppressSelectionEvents) return;
        Touch();
        UpdateSelectionStatus();
    }

    /// <summary>状态栏显示多选数量（单选或未选时不占地方），并同步工具栏按钮的可用状态与文案。</summary>
    private void UpdateSelectionStatus()
    {
        SelectionStatusUpdatesForTest++;
        var rows = SelectedRows();
        int count = rows.Count;
        _selLabel.Text = count > 1 ? $"已选 {count} 项" : "";
        _selLabel.Visible = count > 1;
        UpdateActionState(rows);
    }

    private void UpdateActionState() => UpdateActionState(SelectedRows());

    /// <summary>选中项决定工具栏：隐藏→恢复原位、密码→取消加密、锁定→解除防误删锁定、混合→解除所选保护。</summary>
    private void UpdateActionState(List<MainRow> rows)
    {
        int n = rows.Count;
        int vault = rows.Count(r => r.Item != null);
        int locked = rows.Count(r => r.Lock != null);

        _openButton.Enabled = n == 1;
        _releaseButton.Enabled = n > 0;
        if (n == 0)
        {
            _releaseButton.Text = "解除保护";
        }
        else if (locked == n)
        {
            _releaseButton.Text = "解除防误删锁定";
        }
        else if (vault == n)
        {
            if (rows.All(r => r.Kind == MainRowKind.Hidden)) _releaseButton.Text = "恢复原位";
            else if (rows.All(r => r.Kind == MainRowKind.Protected)) _releaseButton.Text = "取消加密";
            else _releaseButton.Text = "恢复 / 取消加密";
        }
        else
        {
            _releaseButton.Text = "解除所选保护…";
        }

        _deleteButton.Enabled = vault > 0;
        _purgeButton.Visible = n == 1 && rows[0].Item is { } one &&
                               _containerPresence.TryGetValue(one.ContainerPath, out bool present) && !present;
    }

    /// <summary>Q10：健康页成功修复后失效行缓存、重查路径状态并刷新统计，无需用户 F5。</summary>
    private void OnHealthRepairApplied()
    {
        _itemsRevision++;
        _rowsCacheRevision = -1;
        _renderedRevision = -1;
        _containerPresence.Clear();
        _lockedPresence.Clear();
        _lockedSizes.Clear();
        RefreshList(true); // 重读索引/台账并探测容器与锁定路径状态
        ScheduleContainerPresenceProbe(); // 清空字典后必须重新后台探测，否则缺失/修正状态不会刷新
    }

    internal void RefreshAfterHealthRepairForTest() => OnHealthRepairApplied();

    private MainRow? SelectedRow()
    {
        var rows = SelectedMainRows();
        return rows.Count == 0 ? null : rows[0];
    }

    private VaultItem? Selected() => SelectedRow()?.Item;

    /// <summary>P-B：虚拟模式下直接按 SelectedIndices 取 _virtualItems，不触发 RetrieveVirtualItem / 界面行构造。</summary>
    private List<MainRow> SelectedMainRows()
    {
        var rows = new List<MainRow>();
        if (_list.VirtualMode)
        {
            int n = _virtualItems.Count;
            foreach (int idx in _list.SelectedIndices)
                if (idx >= 0 && idx < n) rows.Add(_virtualItems[idx]);
        }
        else
        {
            foreach (ListViewItem item in _list.SelectedItems)
            {
                var row = MainRow.FromTag(item.Tag);
                if (row != null) rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>当前选中的全部统一行（含隐藏 / 密码保护 / 防误删锁定），按列表顺序。</summary>
    private List<MainRow> SelectedRows() => SelectedMainRows();

    /// <summary>Q-07：当前选中的保险箱条目（按列表顺序，忽略防误删锁定行）。</summary>
    private List<VaultItem> SelectedItems()
    {
        var rows = SelectedMainRows();
        var items = new List<VaultItem>(rows.Count);
        foreach (var r in rows)
            if (r.Item is { } item) items.Add(item);
        return items;
    }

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

    /// <summary>右键点在未选中行上时先只选中它；点在空白处清空选择，再弹出对应菜单（和资源管理器一致）。</summary>
    private void OnListMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        ListViewHitTestInfo hit;
        try { hit = _list.HitTest(e.Location); } catch (Exception) { return; }
        if (hit.Item == null)
        {
            ClearListSelection();
            return;
        }
        if (!hit.Item.Selected) SelectSingleRow(hit.Item);
    }

    private void ClearListSelection()
    {
        if (_list.VirtualMode)
        {
            var indices = new List<int>();
            foreach (int idx in _list.SelectedIndices) indices.Add(idx);
            foreach (int idx in indices)
                if (idx >= 0 && idx < _list.VirtualListSize) _list.Items[idx].Selected = false;
        }
        else
        {
            _list.SelectedItems.Clear();
        }
    }

    private void SelectSingleRow(ListViewItem item)
    {
        ClearListSelection();
        item.Selected = true;
        item.Focused = true;
        _list.Focus();
    }

    /// <summary>右键菜单：按选中行的保护方式动态生成，动作与工具栏、资源管理器右键菜单保持同一套语义。</summary>
    private void PopulateRowMenu()
    {
        _rowMenu.Items.Clear();
        var rows = SelectedRows();

        if (rows.Count == 0)
        {
            AddRowMenu("添加文件 / 文件夹…", () => ShowAddDialog());
            AddRowMenu("刷新", () => _ = RefreshFromDiskAsync(true));
            AddRowMenu("显示全部项目", ResetEmptyFilter);
            return;
        }

        if (rows.Count == 1)
        {
            var row = rows[0];
            if (row.Item is { } item)
            {
                if (item.Protected)
                {
                    AddRowMenu("打开 / 查看", OpenSelected, "Enter", bold: true);
                    AddRowMenu("在资源管理器中显示 .fvlock", RevealSelectedInExplorer);
                    AddRowMenu("取消加密（恢复原文件）", () => ReleaseSelectedAsync());
                    _rowMenu.Items.Add(new ToolStripSeparator());
                    AddRowMenu("编辑备注…", () => EditNote());
                    AddRowMenu("复制原路径", CopyPath);
                    _rowMenu.Items.Add(new ToolStripSeparator());
                    AddRowMenu("彻底删除…", () => DeleteSelected(), "Del", danger: true);
                }
                else
                {
                    AddRowMenu("打开", OpenSelected, "Enter", bold: true);
                    AddRowMenu("恢复原位（取消隐藏）", () => ReleaseSelectedAsync());
                    _rowMenu.Items.Add(new ToolStripSeparator());
                    AddRowMenu("编辑备注…", () => EditNote());
                    AddRowMenu("复制原路径", CopyPath);
                    _rowMenu.Items.Add(new ToolStripSeparator());
                    AddRowMenu("彻底删除…", () => DeleteSelected(), "Del", danger: true);
                }
                return;
            }

            // 防误删锁定：未加密，文件仍在原处
            AddRowMenu("打开", OpenSelected, "Enter", bold: true);
            AddRowMenu("在资源管理器中显示", RevealSelectedInExplorer);
            AddRowMenu("解除防误删锁定", () => ReleaseSelectedAsync());
            _rowMenu.Items.Add(new ToolStripSeparator());
            AddRowMenu("转为隐藏到保险箱…（先解除锁定）", () => _ = ConvertSelectedLockedTo(AddMode.Hide));
            AddRowMenu("转为原地加密…（先解除锁定，需要主密码）", () => _ = ConvertSelectedLockedTo(AddMode.ProtectInPlace));
            _rowMenu.Items.Add(new ToolStripSeparator());
            AddRowMenu("复制路径", CopyPath);
            return;
        }

        // 多选：按选中内容组合出可用动作，不同保护方式分别处理、在一张确认里说清楚
        int vaultCount = rows.Count(r => r.Item != null);
        int lockedCount = rows.Count(r => r.Lock != null);
        if (vaultCount > 0)
        {
            AddRowMenu(lockedCount > 0
                    ? $"解除所选保护（保险箱 {vaultCount} 项 + 锁定 {lockedCount} 项）…"
                    : "恢复原位 / 取消所选加密…",
                () => ReleaseSelectedAsync());
        }
        if (lockedCount > 0)
        {
            var entries = rows.Where(r => r.Lock != null).Select(r => r.Lock!).ToList();
            AddRowMenu($"解除所选防误删锁定（{lockedCount} 项）", () => _ = UnlockEntries(entries, askConfirm: true));
        }
        AddRowMenu($"复制所选路径（{rows.Count} 项）", CopyPath);
        if (vaultCount > 0)
        {
            _rowMenu.Items.Add(new ToolStripSeparator());
            AddRowMenu(vaultCount == rows.Count
                    ? $"彻底删除所选（{vaultCount} 项）…"
                    : $"彻底删除所选保险箱项目（{vaultCount} 项）…",
                () => DeleteSelected(), "Del", danger: true);
        }
    }

    private void AddRowMenu(string text, Action handler, string? shortcut = null, bool danger = false, bool bold = false)
    {
        var mi = new ToolStripMenuItem(text)
        {
            Padding = new Padding(UiScale.Px(6), UiScale.Px(5), UiScale.Px(6), UiScale.Px(5)),
            ForeColor = danger ? Theme.Danger : Theme.Text
        };
        if (bold) mi.Font = Theme.Ui(9.5F, FontStyle.Bold);
        if (shortcut != null) mi.ShortcutKeyDisplayString = shortcut;
        mi.Click += (_, _) => handler();
        _rowMenu.Items.Add(mi);
    }

    private static string LeafNameOf(string path)
    {
        string trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string leaf = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(leaf) ? path : leaf;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private async void OpenSelected()
    {
        var row = SelectedRow();
        if (row == null) { Info("请先选中一项。"); return; }

        if (row.Lock is { } entry)
        {
            OpenLockedEntry(entry);
            return;
        }

        var item = row.Item!;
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

    /// <summary>防误删锁定项目未加密：直接交给系统默认程序打开，文件夹则在资源管理器中打开。</summary>
    private void OpenLockedEntry(LockEntry entry)
    {
        LockPresence presence = _lockedPresence.TryGetValue(entry.Path, out LockPresence p) ? p : LockPresence.Present;
        bool exists = false;
        try { exists = entry.IsDirectory ? Directory.Exists(entry.Path) : File.Exists(entry.Path); } catch (Exception) { }
        if (!exists)
        {
            Info((presence == LockPresence.Offline ? "所在磁盘当前不可用，暂时无法打开：" : "原位置找不到这个项目（可能已被移动或删除）：") +
                 "\n\n" + entry.Path +
                 "\n\n如果文件确实已不在，可以选中它后点「解除防误删锁定」移除这条记录。");
            return;
        }

        try
        {
            VaultService.Launch(entry.Path, entry.IsDirectory);
            _statusLabel.Text = "已打开：" + LeafNameOf(entry.Path) + "（防误删锁定项目，未加密）";
        }
        catch (Exception ex)
        {
            Error(ex, "打开");
        }
    }

    /// <summary>工具栏「解除保护」按钮 / 操作菜单 / 右键菜单共用：按选中项的保护方式分派。</summary>
    private async void ReleaseSelectedAsync()
    {
        var rows = SelectedRows();
        if (rows.Count == 0) { Info("请先选中一项。"); return; }

        var vault = rows.Where(r => r.Item != null).Select(r => r.Item!).ToList();
        var locks = rows.Where(r => r.Lock != null).Select(r => r.Lock!).ToList();

        if (vault.Count == 0) { await UnlockEntries(locks, askConfirm: true); return; }
        if (locks.Count == 0) { await RestoreItems(vault, askConfirm: true); return; }

        if (MessageBox.Show(
                $"将解除选中的 {rows.Count} 项保护：\n\n" +
                $"· {vault.Count} 项保险箱项目：恢复原位 / 取消加密\n" +
                $"· {locks.Count} 项防误删锁定：解除只读锁（文件留在原处）\n\n" +
                "逐项处理，已完成的不会回滚。继续吗？",
                "解除所选保护", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        await RestoreItems(vault, askConfirm: false);
        await UnlockEntries(locks, askConfirm: false);
    }

    /// <summary>恢复 / 取消加密统一入口：单项走进度框，多选走批量结果页。</summary>
    private async Task RestoreItems(List<VaultItem> picked, bool askConfirm)
    {
        if (picked.Count == 0) return;
        if (picked.Count > 1) { await BatchRestore(picked, askConfirm); return; }

        var item = picked[0];
        if (!await EnsureIndexReady()) return;
        if (!await EnsureContainerPresent(item, "恢复")) return;

        if (askConfirm && MessageBox.Show(item.Protected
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

    /// <summary>P-C：解除一项或多项防误删锁定放到后台可取消任务，逐项返回文件/台账状态。</summary>
    private async Task UnlockEntries(List<LockEntry> entries, bool askConfirm)
    {
        entries = entries.Where(e => e != null).Distinct().ToList();
        if (entries.Count == 0) return;

        if (askConfirm)
        {
            string text = entries.Count == 1
                ? $"解除「{LeafNameOf(entries[0].Path)}」的防误删锁定？\n\n解除后这个项目可以正常修改、重命名或删除；文件仍留在原位置。\n\n{entries[0].Path}"
                : $"解除选中的 {entries.Count} 个防误删锁？\n\n解除后这些项目可以正常修改或删除；文件仍留在原位置。";
            if (MessageBox.Show(text, "解除防误删锁定", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;
        }

        var svc = _svc;
        int ok = 0;
        var problems = new List<string>();
        bool completed = await RunBusyCancellableAsync(entries.Count == 1 ? "正在解除防误删锁定…" : $"正在解除 {entries.Count} 个防误删锁定…",
            (ct, progress) =>
            {
                int done = 0;
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report($"正在解除防误删锁定 {++done}/{entries.Count}：{LeafNameOf(entry.Path)}");
                    string label = LeafNameOf(entry.Path);
                    try
                    {
                        if (svc is VaultService vs)
                        {
                            var outcome = vs.UnlockEntryDetailed(entry);
                            if (outcome.Success && outcome.LedgerSynced) ok++;
                            else problems.Add(label + " —— " + (outcome.Message.Length > 0 ? outcome.Message : "解除未完成"));
                        }
                        else if (svc.UnlockEntry(entry))
                        {
                            ok++;
                        }
                        else
                        {
                            string msg = (svc as VaultService)?.LastLockOperationMessage ?? "";
                            problems.Add(label + " —— " + (msg.Length > 0 ? msg : "解除未完成"));
                        }
                    }
                    catch (Exception ex)
                    {
                        problems.Add(label + " —— " + ex.Message);
                    }
                }
            });

        RefreshAfterDataChange();
        _statusLabel.Text = !completed
            ? $"已取消：防误删锁定已解除 {ok} 项，其余未处理"
            : problems.Count == 0
                ? $"防误删锁定：已解除 {ok} 项"
                : $"防误删锁定：已解除 {ok} 项，未完成 {problems.Count} 项";

        var lines = new List<string>();
        if (!completed) lines.Add($"操作已取消：已解除 {ok} 项，其余 {Math.Max(0, entries.Count - ok)} 项未处理，仍保持原锁定。");
        if (ok > 0) lines.Add($"已解除 {ok} 项防误删锁定，文件仍在原位置，现在可以正常修改或删除。");
        if (problems.Count > 0)
        {
            lines.Add($"有 {problems.Count} 项未能解除：\n" + string.Join("\n", problems.Distinct().Take(6)));
            lines.Add("未完成的项目仍保留在列表里；磁盘接回或权限问题解决后可以再试一次。");
        }
        if (lines.Count > 0)
            MessageBox.Show(string.Join("\n\n", lines), "解除防误删锁定", MessageBoxButtons.OK,
                !completed || problems.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>把防误删锁定项目转为隐藏 / 原地加密：先解除锁定，失败时自动恢复原来的锁定。</summary>
    private async Task ConvertSelectedLockedTo(AddMode mode)
    {
        var rows = SelectedRows();
        if (rows.Count != 1 || rows[0].Lock is not { } entry)
        {
            Info("请先选中一个防误删锁定项目。");
            return;
        }

        string name = LeafNameOf(entry.Path);
        string verb = mode == AddMode.Hide ? "隐藏到保险箱" : "原地加密";
        if (MessageBox.Show(
                $"把「{name}」转为{verb}？\n\n{ModeExplain(mode)}\n\n" +
                "需要先解除防误删锁定再继续；如果没能完成，会自动恢复原来的防误删锁定。\n\n继续吗？",
                "转为" + verb, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        if (mode != AddMode.LockOnly && !await EnsureIndexReady()) return;
        await RunAddFlow(mode, new List<string> { entry.Path }, askConfirm: false,
            relockOnFailure: entry.Path, unlockLockedWithoutPrompt: true);
    }

    private async void DeleteSelected()
    {
        var rows = SelectedRows();
        if (rows.Count == 0) { Info("请先选中一项。"); return; }

        var picked = rows.Where(r => r.Item != null).Select(r => r.Item!).ToList();
        int lockedSkipped = rows.Count - picked.Count;
        if (picked.Count == 0)
        {
            Info("选中的是防误删锁定项目：文件还在原位置，没有加密或隐藏，不能在保险箱里彻底删除。\n\n" +
                 "如需删除文件本身，请在资源管理器中操作；或先「解除防误删锁定」，再选择删除。");
            return;
        }
        if (picked.Count > 1) { await BatchDelete(picked, lockedSkipped); return; }

        var item = picked[0];
        if (!await EnsureIndexReady()) return;
        if (!await EnsureContainerPresent(item, "删除")) return;

        string extra = lockedSkipped > 0
            ? $"\n\n（另有 {lockedSkipped} 项防误删锁定不在保险箱里，不会被删除，仍留在原位置。）"
            : "";
        if (MessageBox.Show(item.Protected
                    ? $"确定彻底删除「{item.Name}」的密码保护文件？\n\n.fvlock 将进入回收站，数据不会恢复到原位置。{extra}\n\n{RecycleBinRecoveryGuidance(true)}"
                    : $"确定彻底删除「{item.Name}」？\n\n它将进入回收站，不会回到原位置。{extra}\n\n{RecycleBinRecoveryGuidance(false)}",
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
    private async Task BatchRestore(List<VaultItem> targets, bool askConfirm)
    {
        if (!await EnsureIndexReady()) return;
        int protectedCount = targets.Count(i => i.Protected);
        if (askConfirm && MessageBox.Show(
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
    private async Task BatchDelete(List<VaultItem> targets, int lockedSkipped)
    {
        if (!await EnsureIndexReady()) return;
        string skippedNote = lockedSkipped > 0
            ? $"\n另有 {lockedSkipped} 项防误删锁定不在保险箱里，不会被删除，仍留在原位置。\n"
            : "";
        if (MessageBox.Show(
                $"确定彻底删除选中的 {targets.Count} 项？\n\n" +
                "容器（.fv / .fvlock）会进入回收站，数据不会回到原位置。" + skippedNote + "\n" +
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
        var row = SelectedRow();
        if (row == null) { Info("请先选中一项。"); return; }
        if (row.Item is not { } item)
        {
            Info("防误删锁定项目没有「失效记录」：如要清理，请选中它后点「解除防误删锁定」。");
            return;
        }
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
        var rows = SelectedRows();
        if (rows.Count == 0) { Info("请先选中一项。"); return; }
        var paths = rows
            .Select(r => r.Item?.OriginalPath ?? r.Lock?.Path ?? "")
            .Where(p => p.Length > 0)
            .ToList();
        if (paths.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, paths));
            _statusLabel.Text = paths.Count == 1
                ? (rows[0].Lock != null ? "已复制路径。" : "已复制原路径。")
                : $"已复制 {paths.Count} 个路径。";
        }
        catch (Exception) { }
    }

    /// <summary>在资源管理器中定位：密码保护定位 .fvlock，防误删锁定定位原文件；隐藏项目由保险箱托管、不定位容器。</summary>
    private void RevealSelectedInExplorer()
    {
        var row = SelectedRow();
        if (row == null) { Info("请先选中一项。"); return; }

        string? path = row.Lock?.Path ?? (row.Item is { Protected: true } p ? p.ContainerPath : null);
        if (path == null)
        {
            Info("隐藏到保险箱的文件已经离开原位置，容器由程序托管。\n\n要看内容请点「打开」；要取回请点「恢复原位」。");
            return;
        }

        bool exists;
        try { exists = File.Exists(path) || Directory.Exists(path); } catch (Exception) { exists = false; }
        if (!exists)
        {
            Info("找不到这个项目（可能已被移动、删除，或所在磁盘暂不可用）：\n\n" + path);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + path + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error(ex, "在资源管理器中显示");
        }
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

            // U1：与健康修复共用同一状态枚举/格式化（预览/冲突/写入失败/部分完成/确已提交）
            Info(VaultService.FormatRebuildResult(result!));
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
        var row = SelectedRow();
        if (row == null) { Info("请先选中一项。"); return; }
        if (row.Item is not { } item)
        {
            Info("防误删锁定项目没有备注：备注只用于保险箱里的隐藏 / 密码保护项目。");
            return;
        }

        string? note = PromptForm.Show(this, "编辑备注",
            "给「" + item.Name + "」写个备注，方便以后认出来。备注只存在本机索引里，不要写密码或敏感内容。",
            item.Note ?? "", 200);
        if (note == null) return;
        var svcForNote = _svc;

        _noteSaving = true;
        try
        {
            // F05：备注写入放后台（SetNote 内部只改最新磁盘记录的 Note 字段），窗口不弹模态锁可正常重绘/关闭
            _statusLabel.Text = "正在保存备注…";
            await Task.Run(() => svcForNote.SetNote(item, note));
            if (IsDisposed || Disposing) return;
            if (!ReferenceEquals(_svc, svcForNote) || _lockedOut) return; // 保存期间会话已重新解锁/锁定，界面属于新会话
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

    private void ShowLockManager()
    {
        LockManagerForm.Show(this, _svc);
        // 锁管理页里可能解除了一批锁：服务内存里的台账已经更新，关闭后主列表与总览必须跟着刷新，
        // 否则刚解除的锁还会显示在“防误删锁定”里。
        RefreshAfterDataChange();
    }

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
                // Q18：卸载流程中“未确认持久保留”的副本绝不能算作受保护，失败即中止退出与删数据计划
                var kept = VaultService.KeepOpenDirsDetailed(open);
                if (!kept.AllKept)
                {
                    _statusLabel.Text = "已取消卸载：部分临时副本未能确认保留，数据未删除。";
                    ShowTempWorkspaceFailure("未能确认保留以下临时副本（保留标记可能不可写）：", kept.KeepFailed,
                        kept.Pending, "已取消卸载与删除数据。请先另存需要的内容或修复目录权限后重试。");
                    return;
                }
                protectedDirs.AddRange(open);
            }
            else
            {
                var deleted = VaultService.DeleteOpenDirsExplicitlyDetailed(open);
                if (!deleted.AllDeleted)
                {
                    _statusLabel.Text = "已取消卸载：部分临时副本未能删除，数据未删除。";
                    ShowTempWorkspaceFailure("有临时副本未能删除（可能正被其它程序占用）：", deleted.DeleteFailed,
                        deleted.Pending, "已取消卸载与删除数据。请关闭占用程序后重试，或选择保留副本。");
                    return;
                }
                approved.AddRange(open);
            }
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
