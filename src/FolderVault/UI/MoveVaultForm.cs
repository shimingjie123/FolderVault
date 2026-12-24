using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// A-11：更改保险箱数据位置。
/// 一页讲清三件事：现在放在哪、要搬到哪、搬之前要知道什么；
/// 底部只有「取消」和「开始搬迁」两个出口，搬迁过程带进度条且可取消。
/// <para>不做成多步向导：这里只有一个决策点，向导的多步反而让人以为要一路"下一步"。</para>
/// </summary>
internal sealed class MoveVaultForm : Form
{
    // 测试用：跳过确认弹窗（只在测试工程里赋值）
#pragma warning disable CS0649
    internal static bool SkipConfirm;
    // 测试用：跳过结果弹窗（同上）。没有这个开关，冒烟测试会被模态框挂住
    internal static bool SkipResultDialogs;
#pragma warning restore CS0649

    private readonly IVaultService _svc;
    private readonly Action? _onChanged;

    private readonly Label _current = new();
    private readonly Label _preview = new();
    private readonly Label _status = new();
    private readonly Label _resetHint = new();
    private readonly UiTextBox _path = new();
    private readonly UiButton _browse = new();
    private readonly UiButton _reset = new();
    private readonly UiButton _start = new();
    private readonly UiButton _cancel = new();
    private readonly MoveBar _bar = new();
    private readonly Panel _progressHost = new();
    private readonly System.Windows.Forms.Timer _debounce = new();
    private readonly int _pad;
    private bool _busy;
    private bool _moved;
    /// <summary>用户在搬迁中点了关闭：中止完成后直接关窗，不再弹"已完成/已取消"。</summary>
    private bool _closeAfterCancel;
    private bool _currentIsDefault = true;
    /// <summary>进度区（进度条 + 状态行）已经露过面；用于测试断言与"晚到的进度不许再点亮它"。</summary>
    private bool _progressShown;
    private MovePreview? _plan;
    private string _planInput = "";
    private int _previewVersion;
    private bool _previewLoading;
    private readonly System.Diagnostics.Stopwatch _progressClock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastProgressMs = -1000;
    private CancellationTokenSource? _cts;

    internal string NewRoot => _path.Text.Trim();
    internal string PreviewText => _preview.Text;
    internal string CurrentText => _current.Text;
    internal bool PreviewLoading => _previewLoading;
    internal bool CanStart => !_busy && _plan is { CanProceed: true } plan && !plan.NothingToDo &&
                              string.Equals(_planInput, NewRoot, StringComparison.Ordinal);
    internal MovePreview? Plan => _plan;
    internal bool Moved => _moved;

    // ---- 供 UI 冒烟断言（A-11 收尾：按钮可用性、提示文案、进度可见性、最小窗口布局） ----
    internal bool StartEnabled => _start.Enabled;
    internal bool ResetEnabled => _reset.Enabled;
    // Control.Visible 在窗口尚未显示时恒为 false（取的是"有效可见性"），
    // 所以这里用自己记的状态，断言才和用户在屏幕上看到的一致。
    internal string ResetHint => _currentIsDefault ? _resetHint.Text : "";
    internal bool ProgressVisible => _progressShown;
    internal int BarValue => _bar.Value;
    internal string StatusText => _status.Text;
    internal Button StartButtonControl => _start;
    internal Button CancelButtonControl => _cancel;
    internal int PathBoxWidth => _path.Width;
    internal bool PathBoxEnabled => _path.Enabled;

    /// <summary>与「恢复默认」按钮同一段逻辑；按钮在未显示的窗体上点不动，测试直接走这里。</summary>
    internal void ResetToDefault()
    {
        _path.Text = "";
        RefreshPreview();
    }

    /// <summary>测试用：走一遍和真实回调相同的进度显示逻辑。</summary>
    internal void ApplyProgress(ProgressInfo info) => ShowProgress(info, force: true);

    /// <summary>进度条下方那一行的文案：第几个/共几个 · 阶段 · 当前文件名 · 百分比（已传/总量）。</summary>
    internal static string DescribeProgress(ProgressInfo p)
    {
        string stage = string.IsNullOrEmpty(p.Stage) ? "处理中" : p.Stage;
        if (p.BytesTotal <= 0) return stage + "…";

        string text = p.Index > 0 && p.Total > 0 ? "第 " + p.Index + "/" + p.Total + " 个 · " : "";
        text += stage + " · ";
        if (!string.IsNullOrEmpty(p.ItemName)) text += p.ItemName + " · ";
        return text + p.Percent + "%（" + ProgressInfo.FormatBytes(p.BytesDone) + " / " +
               ProgressInfo.FormatBytes(p.BytesTotal) + "）";
    }

    /// <summary>测试用：直接设定目标路径并刷新预览（等价于用户输入后停顿一下）。</summary>
    internal void SetNewRoot(string path)
    {
        _path.Text = path;
        RefreshPreview();
    }

    public static void Show(IWin32Window owner, IVaultService svc, Action? onChanged = null)
    {
        using var form = new MoveVaultForm(svc, onChanged);
        form.ShowDialog(owner);
    }

    public MoveVaultForm(IVaultService svc, Action? onChanged = null)
    {
        _svc = svc;
        _onChanged = onChanged;

        AutoScaleMode = AutoScaleMode.None;
        Text = "更改保险箱数据位置";
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Theme.InstallRenderer();
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Ui(10F);
        Icon = AppIcon.Get();

        _pad = UiScale.Px(24);
        Rectangle work = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(Point.Empty, SystemInformation.PrimaryMonitorSize);
        int w = Math.Min(UiScale.Px(720), (int)(work.Width * 0.85));
        int h = Math.Min(UiScale.Px(560), (int)(work.Height * 0.85));
        ClientSize = new Size(w, h);
        MinimumSize = new Size(UiScale.Px(640), UiScale.Px(520));

        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(_pad) };
        var flow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Margin = new Padding(0)
        };
        content.Controls.Add(flow);

        var title = NewLabel("保险箱里的文件现在放在哪个文件夹，可以自己指定。",
            Theme.Text, Theme.Ui(15F, FontStyle.Bold));
        title.Margin = new Padding(0, 0, 0, UiScale.Px(18));
        flow.Controls.Add(title);

        flow.Controls.Add(NewLabel("一、现在放在哪", Theme.Text, Bold()));
        flow.Controls.Add(_current);
        flow.Controls.Add(NewLabel(
            "默认是每块磁盘根目录下各有一个隐藏文件夹（.fvaulthide-u-…）。改成自定义文件夹后，" +
            "容器只会放在那里，其它磁盘上不再新建。", Theme.TextMuted));

        flow.Controls.Add(NewLabel("二、要搬到哪", Theme.Text, Bold()));
        var row = new TableLayoutPanel
        {
            ColumnCount = 4,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, UiScale.Px(6)),
            Dock = DockStyle.Top
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _path.Dock = DockStyle.Fill;
        _path.Height = UiScale.Px(34);
        _path.Margin = new Padding(0, UiScale.Px(4), UiScale.Px(8), 4);
        _path.Font = Theme.Ui(10F);
        _path.PlaceholderText = "留空 = 使用默认位置（每块磁盘各一个）";
        _path.TextChanged += (_, _) =>
        {
            // U01：文本一改立即作废旧计划、禁用开始；后台新预览完成并核对版本前不可提交
            if (_busy) return;
            _previewVersion++;
            _plan = null;
            _planInput = "";
            _start.Enabled = false;
            _debounce.Stop();
            _debounce.Start();
        };

        _browse.Text = "浏览…";
        _browse.Kind = UiButtonKind.Secondary;
        _browse.AutoSize = true;
        _browse.MinimumSize = new Size(UiScale.Px(92), UiScale.Px(34));
        _browse.Padding = new Padding(UiScale.Px(12), 0, UiScale.Px(12), 0);
        _browse.Margin = new Padding(0, UiScale.Px(4), UiScale.Px(8), 0);
        _browse.Click += (_, _) => Browse();

        _reset.Text = "恢复默认";
        _reset.Kind = UiButtonKind.Secondary;
        _reset.AutoSize = true;
        _reset.MinimumSize = new Size(UiScale.Px(96), UiScale.Px(34));
        _reset.Padding = new Padding(UiScale.Px(12), 0, UiScale.Px(12), 0);
        _reset.Margin = new Padding(0, UiScale.Px(4), 0, 0);
        _reset.Click += (_, _) => ResetToDefault();

        // 已经在默认布局时按钮是禁用的；禁用按钮不弹提示框，所以原因必须写在旁边
        _resetHint.Text = "当前已经是默认位置";
        _resetHint.AutoSize = true;
        _resetHint.ForeColor = Theme.TextMuted;
        _resetHint.Margin = new Padding(UiScale.Px(10), 0, 0, 0);
        _resetHint.Visible = false;

        row.Controls.Add(_path, 0, 0);
        row.Controls.Add(_browse, 1, 0);
        row.Controls.Add(_reset, 2, 0);
        row.Controls.Add(_resetHint, 3, 0);
        flow.Controls.Add(row);
        flow.Controls.Add(NewLabel(
            "只支持本机固定磁盘（NTFS）上的普通文件夹。网络盘、U 盘、系统目录、程序目录都不行；" +
            "也不能是保险箱目录自己或它的子目录。", Theme.TextMuted));

        flow.Controls.Add(NewLabel("三、搬之前看一眼", Theme.Text, Bold()));
        _preview.ForeColor = Theme.TextSecondary;
        flow.Controls.Add(_preview);
        flow.Controls.Add(NewLabel(
            "搬迁顺序：复制/改名 → 逐个校验 → 更新登记 → 删除旧文件。" +
            "中途断电或关掉程序，下次启动会自动收尾：没校验完的副本会被清掉，数据不会只剩一份。" +
            "搬完请打开一两个文件确认能正常解密，并顺手跑一次「工具 → 健康检查」。",
            Theme.TextMuted));

        // 进度区贴在按钮条上方、不随正文滚动：正文一长，进度条就会被推到折叠线以下，
        // 用户点了「开始搬迁」却看不到任何动静——这正是要修的那一类"没反应"。
        _bar.Height = UiScale.Px(12);
        _bar.Width = UiScale.Px(400); // 具体宽度由 UpdateWrapWidth 跟着窗口走
        _bar.Maximum = 1000;
        _bar.Margin = new Padding(0, 0, 0, UiScale.Px(6));

        _status.ForeColor = Theme.TextSecondary;
        _status.AutoSize = true;
        _status.Margin = new Padding(0);

        var progressFlow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Margin = new Padding(0)
        };
        progressFlow.Controls.Add(_bar);
        progressFlow.Controls.Add(_status);

        _progressHost.Dock = DockStyle.Bottom;
        _progressHost.AutoSize = true;
        _progressHost.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        _progressHost.Padding = new Padding(_pad, UiScale.Px(8), _pad, UiScale.Px(10));
        _progressHost.BackColor = Theme.Surface;
        _progressHost.Visible = false;
        _progressHost.Controls.Add(progressFlow);
        // 一条浅分隔线：正文被这块区域截断时，看起来是"内容到这里为止"，而不是半行字被切掉
        _progressHost.Paint += (_, e) =>
        {
            using var sep = new Pen(Theme.Border);
            e.Graphics.DrawLine(sep, 0, 0, _progressHost.Width, 0);
        };

        // 这两段是内容型文本，必须自动高度并按宽度换行；
        // 否则 Label 默认 AutoSize=false、尺寸为 0，界面上等于什么也没显示。
        foreach (var lbl in new[] { _current, _preview })
        {
            lbl.AutoSize = true;
            lbl.Margin = new Padding(0, UiScale.Px(4), 0, UiScale.Px(10));
        }

        // 底部按钮条
        var bar = new Panel { Dock = DockStyle.Bottom, Height = UiScale.Px(64), Padding = new Padding(_pad, 0, _pad, 0), BackColor = Theme.Surface };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0);
        };
        _start.Kind = UiButtonKind.Primary;
        _cancel.Kind = UiButtonKind.Secondary;
        foreach (var b in new[] { _start, _cancel })
        {
            b.AutoSize = true;
            b.MinimumSize = new Size(UiScale.Px(120), UiScale.Px(36));
            b.Padding = new Padding(UiScale.Px(14), 0, UiScale.Px(14), 0);
        }
        _start.Text = "开始搬迁";
        _start.Enabled = false;
        _start.Click += (_, _) => _ = StartAsync();
        _cancel.Text = "取消";
        // U05：只绑定一个 Click 路由，忙时仅请求取消、空闲时才关窗
        _cancel.Click += OnCancelButtonClick;

        bar.Controls.Add(_start);
        bar.Controls.Add(_cancel);
        bar.Resize += (_, _) =>
        {
            int top = Math.Max(2, (bar.ClientSize.Height - _start.Height) / 2);
            int right = bar.ClientSize.Width - _pad;
            int gap = UiScale.Px(12);
            // 窄窗口下也不能让两个按钮叠在一起：先保证左边至少留出「取消」的位置
            int startLeft = Math.Max(_pad + _cancel.Width + gap, right - _start.Width);
            _start.Location = new Point(Math.Max(_pad, startLeft), top);
            _cancel.Location = new Point(Math.Max(_pad, _start.Left - gap - _cancel.Width), top);
        };

        Controls.Add(content);
        Controls.Add(_progressHost);
        Controls.Add(bar);

        content.Resize += (_, _) => UpdateWrapWidth(flow);
        _debounce.Interval = 350;
        _debounce.Tick += async (_, _) => { _debounce.Stop(); await RefreshPreviewAsync(); };

        UpdateWrapWidth(flow);
        _currentIsDefault = AppPaths.CustomRoot.Length == 0;
        _current.Text = "正在读取当前位置…";
        SyncRootButtons();
        _previewLoading = true;
        _preview.Text = "正在清点当前数据位置与可迁移容器…";
        _ = LoadCurrentAndInitialPreviewAsync();
    }

    private static Font Bold() => Theme.Ui(11F, FontStyle.Bold);

    private static Label NewLabel(string text, Color color, Font? font = null)
    {
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = color,
            Margin = new Padding(0, UiScale.Px(4), 0, UiScale.Px(8))
        };
        if (font != null) lbl.Font = font;
        return lbl;
    }

    private void UpdateWrapWidth(Control flow)
    {
        int width = Math.Max(UiScale.Px(300), ClientSize.Width - _pad * 2 - UiScale.Px(28));
        foreach (Control c in flow.Controls)
        {
            if (c is Label lbl) lbl.MaximumSize = new Size(width, 0);
        }
        _bar.Width = width;
        _status.MaximumSize = new Size(width, 0);
    }

    private async Task LoadCurrentAndInitialPreviewAsync()
    {
        int version = ++_previewVersion;
        string input = NewRoot;
        VaultRootStatus? status = null;
        MovePreview? plan = null;
        string? statusError = null, planError = null;
        try { status = await Task.Run(() => _svc.CurrentRootStatus()); } catch (Exception ex) { statusError = ex.Message; }
        try { plan = await Task.Run(() => _svc.PreviewMove(input)); } catch (Exception ex) { planError = ex.Message; }

        RunOnUi(() =>
        {
            if (statusError != null)
            {
                _current.Text = "读取当前位置失败：" + statusError;
                _currentIsDefault = AppPaths.CustomRoot.Length == 0;
                SyncRootButtons();
            }
            else if (status != null) ApplyRootStatus(status);

            _previewLoading = false;
            if (planError != null)
            {
                if (version == _previewVersion)
                {
                    _plan = null;
                    _start.Enabled = false;
                    _preview.Text = "无法预览：" + planError;
                    _preview.ForeColor = Theme.Danger;
                }
                return;
            }
            if (plan != null) ApplyPreviewIfCurrent(plan, input, version);
        });
    }

    private void RunOnUi(Action action)
    {
        try
        {
            if (IsDisposed || Disposing) return;
            if (IsHandleCreated && InvokeRequired) { BeginInvoke(action); return; }
            action();
        }
        catch (Exception) { }
    }

    /// <summary>测试用：泵消息直到首屏异步预览完成（不在产品逻辑中阻塞）。</summary>
    internal void PumpUntilPreviewIdle(int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while ((_previewLoading || _debounce.Enabled) && sw.ElapsedMilliseconds < timeoutMs)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        if (_previewLoading || _debounce.Enabled)
        {
            // 防抖仍在排队的，直接同步刷新一次，保证测试确定性
            RefreshPreview();
        }
    }

    private void ApplyRootStatus(VaultRootStatus status)
    {
        _currentIsDefault = status.IsDefault;
        var lines = new List<string> { "位置：" + status.Describe() };
        if (status.Directories.Count > 0)
            lines.Add("实际目录：" + string.Join("、", status.Directories));
        if (AppPaths.RootHistory.Count > 0)
            lines.Add("历史位置（仍会被扫描）：" + string.Join("、", AppPaths.RootHistory));
        _current.Text = string.Join("\n", lines);
        _current.ForeColor = Theme.TextSecondary;
        SyncRootButtons();
    }

    private void LoadCurrent()
    {
        VaultRootStatus status;
        try { status = _svc.CurrentRootStatus(); }
        catch (Exception ex)
        {
            _current.Text = "读取当前位置失败：" + ex.Message;
            _currentIsDefault = AppPaths.CustomRoot.Length == 0;
            SyncRootButtons();
            return;
        }

        _currentIsDefault = status.IsDefault;
        var lines = new List<string> { "位置：" + status.Describe() };
        if (status.Directories.Count > 0)
            lines.Add("实际目录：" + string.Join("、", status.Directories));
        if (AppPaths.RootHistory.Count > 0)
            lines.Add("历史位置（仍会被扫描）：" + string.Join("、", AppPaths.RootHistory));
        _current.Text = string.Join("\n", lines);
        _current.ForeColor = Theme.TextSecondary;
        SyncRootButtons();
    }

    /// <summary>「恢复默认」只在确实不在默认布局时可点；否则禁用并就地说明。</summary>
    private void SyncRootButtons()
    {
        _reset.Enabled = !_busy && !_currentIsDefault;
        _resetHint.Visible = _currentIsDefault;
    }

    /// <summary>同步刷新预览（供测试与显式立即刷新调用）；与用户异步输入路径共享 ApplyPreviewIfCurrent。</summary>
    internal void RefreshPreview()
    {
        _debounce.Stop();
        string input = NewRoot;
        int version = ++_previewVersion;
        _previewLoading = true;
        try
        {
            var plan = _svc.PreviewMove(input);
            ApplyPreviewIfCurrent(plan, input, version);
        }
        catch (Exception ex)
        {
            _plan = null;
            _planInput = "";
            _preview.Text = "无法预览：" + ex.Message;
            _preview.ForeColor = Theme.Danger;
            _start.Enabled = false;
        }
        finally { _previewLoading = false; }
    }

    private async Task RefreshPreviewAsync()
    {
        if (_busy || IsDisposed) return;
        _debounce.Stop();
        string input = NewRoot;
        int version = ++_previewVersion;
        _previewLoading = true;
        _plan = null;
        _planInput = "";
        _start.Enabled = false;
        _preview.Text = input.Length == 0 ? "正在预览默认位置…" : "正在预览新目标位置…";

        MovePreview? plan = null;
        string? error = null;
        try { plan = await Task.Run(() => _svc.PreviewMove(input)); }
        catch (Exception ex) { error = ex.Message; }

        RunOnUi(() =>
        {
            if (IsDisposed) return;
            if (version != _previewVersion || !string.Equals(input, NewRoot, StringComparison.Ordinal))
                return; // 输入已变化：旧预览晚到直接丢弃
            _previewLoading = false;
            if (error != null)
            {
                _plan = null;
                _preview.Text = "无法预览：" + error;
                _preview.ForeColor = Theme.Danger;
                _start.Enabled = false;
                return;
            }
            if (plan != null) ApplyPreviewIfCurrent(plan, input, version);
        });
    }

    private void ApplyPreviewIfCurrent(MovePreview plan, string input, int version)
    {
        if (version != _previewVersion || !string.Equals(input, NewRoot, StringComparison.Ordinal)) return;
        _plan = plan;
        _planInput = input;

        var lines = new List<string> { plan.Describe() };
        foreach (var b in plan.Blockers) lines.Add("· " + b);
        if (!plan.ToDefault && NewRoot.Length == 0 && !plan.Ok)
            lines.Add("提示：留空表示回到默认位置（每块磁盘各一个）。");
        if (plan.Containers == 0 && plan.Orphans == 0)
            lines.Add(plan.NothingToDo
                ? "按「开始搬迁」不会有任何变化，所以按钮保持禁用；想换地方就选一个新的文件夹。"
                : "当前没有要搬的容器：现在只会更新位置设置，之后新加的文件就按新位置存放。");

        _preview.Text = string.Join("\n", lines);
        _preview.ForeColor = plan.CanProceed || (plan.Containers + plan.Orphans == 0 && plan.Ok)
            ? Theme.TextSecondary
            : Theme.Danger;
        _start.Enabled = CanStart;
    }

    private void Browse()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择用来存放保险箱数据的文件夹（本机固定磁盘）",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (NewRoot.Length > 0) dlg.SelectedPath = NewRoot;
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _path.Text = dlg.SelectedPath;
            RefreshPreview();
        }
    }

    private async Task StartAsync()
    {
        if (_busy) return;
        // U01：提交前再次核对输入与预览计划完全一致；不一致则重新预览而不是执行旧目标
        if (_plan == null || !string.Equals(_planInput, NewRoot, StringComparison.Ordinal))
        {
            _start.Enabled = false;
            await RefreshPreviewAsync();
            return;
        }

        var plan = _plan;
        if (plan.Blockers.Count > 0 || plan.NothingToDo) return;

        if (!SkipConfirm)
        {
            // M2：确认框与预览区共用 MovePreview.Describe() 的同一套口径（总量 / 跨盘复制量 / 分卷余量 / 空箱）
            string body = "即将更改保险箱数据位置：\n\n" + plan.Describe() +
                          "\n\n搬完旧位置会清空，主界面列表里的记录会自动指向新位置。";
            if (MessageBox.Show(this, body + "\n\n现在开始吗？", "更改保险箱数据位置",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
        }

        _busy = true;
        _cts = new CancellationTokenSource();
        _path.Enabled = false;
        _browse.Enabled = false;
        _reset.Enabled = false;
        _start.Enabled = false;
        _cancel.Text = "中止";
        _cancel.Enabled = true;
        _lastProgressMs = -1000;

        _bar.Maximum = 1000;
        _bar.Value = 0;
        _status.ForeColor = Theme.TextSecondary;
        _status.Text = "准备中…";
        _progressShown = true;
        _progressHost.Visible = true;

        // 进度通道：状态行显示「第 i/N 个 · 阶段 · 当前文件名 · 百分比（已传 / 总量）」，
        // 进度条同一份数据。大文件夹跨盘复制时，光有进度条看不出在搬哪个文件。
        var progress = new Progress<ProgressInfo>(p => ShowProgress(p));

        MoveResult result;
        try
        {
            result = await Task.Run(() => _svc.MoveVaultRoot(plan.NewRoot, progress, _cts.Token));
        }
        catch (Exception ex)
        {
            result = new MoveResult { Ok = false, Message = ex.Message };
        }
        finally
        {
            EndBusy();
        }

        // U3：先按服务的真实结果（提交 / 回退完成 / 冲突保留）通知主界面并更新自身记录，再决定是否关窗。
        // 只要已经提交就必须通知 _onChanged，哪怕用户此前点了关闭；冲突时绝不静默关窗。
        bool committed = result.Ok || result.Committed;
        bool closeAfter = _closeAfterCancel;
        _closeAfterCancel = false;
        if (committed || result.Conflict)
        {
            if (committed) _moved = true;
            _onChanged?.Invoke();
        }

        if (result.Ok)
        {
            _moved = true;
            _status.ForeColor = result.Warnings.Count > 0 ? Theme.Warning : Theme.Success;
            _status.Text = result.Message;
            if (result.Warnings.Count > 0)
                _status.Text += "\n" + string.Join("\n", result.Warnings.Select(w => "· " + w));
            // F3：成功路径直接用结果通知主窗，关闭前不再同步重复清点/预览（避免在消息线程二次扫盘）
            if (closeAfter || SkipResultDialogs)
            {
                // 用户已明确关闭：提交结果已通知主界面并刷新，可直接关窗
                DialogResult = DialogResult.OK;
                Close();
                return;
            }

            Alert(result.Message + "\n\n" +
                  "建议现在做两件事：\n" +
                  "1. 随便打开一两个文件，确认能正常解密；\n" +
                  "2. 跑一次「工具 → 健康检查」，看「保险箱数据位置」这一项是否正常。\n\n" +
                  (result.Warnings.Count > 0 ? "另外还有需要留意的：\n· " + string.Join("\n· ", result.Warnings) : ""),
                result.Warnings.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        // 未完全成功：冲突/现场保留必须留在窗口里展示具体警告与下一步；仅“回退完成且用户只是关闭”才静默关窗
        bool cleanRollback = result.SafeToRetry && !result.Conflict && !committed;
        ShowMoveFailure(result); // F3：失败先展示结果，再走已有异步、可作废的预览流程，不在消息线程同步扫盘
        if (!closeAfter || !cleanRollback) RefreshPreview();
        if (closeAfter && cleanRollback)
            Close();
    }

    /// <summary>
    /// 把一次失败/中止的结论留在界面上。必须先点亮进度区——<see cref="EndBusy"/> 刚把它收起来了，
    /// 否则用户关掉弹窗后看不到任何"发生了什么"，只剩一个位置没变的空界面。
    /// 进度条停在被打断的那一格，比清零更诚实：走到几成就是几成。
    /// </summary>
    private void ShowMoveFailure(MoveResult result)
    {
        // U3：按真实的提交 / 回退 / 冲突状态给出结论、全部警告与下一步，不再一律说“可以重试”
        bool committed = result.Committed;
        bool conflict = result.Conflict;
        string next;
        if (committed)
            next = "位置已提交到新路径（取消或异常发生在提交之后），主界面已按新位置刷新。" +
                   "若旧副本清理或目标核验尚未完成，会在下次启动或目标恢复访问后自动续跑；请先跑一次「工具 → 健康检查」确认。";
        else if (conflict)
            next = "现场已保留：请不要手工删除或移动新旧目录中的容器，也不要立刻重试搬迁。\n" +
                   "请先打开「工具 → 健康检查」查看冲突明细，按提示处理（例如接回目标盘）并确认状态后再重新搬迁。";
        else if (result.SafeToRetry)
            next = "位置没有变化：所有源容器均已核对在原位置，本次产生的副本/改名已回退，可以重新选择文件夹后再开始。";
        else
            next = "完成状态尚未完全确认：请勿手工改动新旧目录，先打开「工具 → 健康检查」核对实际状态后再决定是否重试。";

        var sb = new System.Text.StringBuilder();
        sb.Append(result.Message);
        if (result.Warnings.Count > 0)
            sb.Append("\n\n需要留意：\n· ").Append(string.Join("\n· ", result.Warnings));
        sb.Append("\n\n下一步：").Append(next);

        _status.ForeColor = conflict ? Theme.Danger : Theme.Warning;
        _status.Text = sb.ToString();
        _progressShown = true;
        _progressHost.Visible = true;
        Alert(sb.ToString(), MessageBoxIcon.Warning);
    }

    private void Alert(string text, MessageBoxIcon icon)
    {
        if (SkipResultDialogs) return;
        MessageBox.Show(this, text, "更改保险箱数据位置", MessageBoxButtons.OK, icon);
    }

    /// <summary>
    /// 进度显示：进度条与状态行同源，任何一次上报都能看出"正在搬哪个文件、到第几个"。
    /// <para>Progress&lt;T&gt; 的回调是排队回到 UI 线程的，搬迁结束后可能还有一两条晚到；
    /// 不挡掉的话，会把「已取消」的结论重新盖成 42%，看起来像又自己跑起来了。</para>
    /// </summary>
    private void ShowProgress(ProgressInfo p, bool force = false)
    {
        if (!_busy && !force) return;
        // F08：UI 侧再做一次轻量合并，非强制进度在 100ms 内或同一百分比/阶段内不重复刷新控件
        if (!force && p.Stage != "校验")
        {
            double now = _progressClock.Elapsed.TotalMilliseconds;
            if (now - _lastProgressMs < 100 && p.Stage == _lastStage) return;
            _lastProgressMs = now;
            _lastStage = p.Stage;
        }
        _progressShown = true;
        if (!_progressHost.Visible) _progressHost.Visible = true;
        if (p.BytesTotal > 0)
            _bar.Value = (int)Math.Clamp(p.BytesDone * (long)_bar.Maximum / p.BytesTotal, 0, _bar.Maximum);
        _status.Text = DescribeProgress(p);
        if (_busy && p.Stage == "清理旧文件")
        {
            // 已提交后的清理阶段不再接受中止，给出明确不可点状态与原因
            _cancel.Enabled = false;
            _cancel.Text = "收尾中";
        }
    }

    private string _lastStage = "";

    /// <summary>
    /// 一次搬迁结束后把界面恢复成可操作状态。抽出来是因为"中止"和"正常结束"走的是同一条恢复路径：
    /// 漏恢复任何一项，用户就会看到按钮点不动、输入框灰着，只能关窗重开。
    /// </summary>
    private void EndBusy()
    {
        _busy = false;
        try { _cts?.Dispose(); } catch (Exception) { }
        _cts = null;
        _cancel.Text = "取消";
        _cancel.Enabled = true;
        _path.Enabled = true;
        _browse.Enabled = true;
        SyncRootButtons();
        _start.Enabled = CanStart;
        _progressShown = false;
        _progressHost.Visible = false;
    }

    private void OnCancelButtonClick(object? sender, EventArgs e)
    {
        // U05：忙时只请求取消（绝不触发 Close / closeAfterCancel）；空闲时关闭窗口
        if (_busy) RequestCancel();
        else Close();
    }

    private void RequestCancel()
    {
        if (_cts == null || _cts.IsCancellationRequested) return;
        _cancel.Enabled = false;
        _status.ForeColor = Theme.TextSecondary;
        _status.Text = "正在中止，等当前文件处理完…";
        _cts.Cancel();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy)
        {
            // 只有标题栏/系统菜单关闭（非按钮路由）才走“收尾后自动关窗”意图
            if (e.CloseReason is CloseReason.UserClosing or CloseReason.MdiFormClosing)
            {
                e.Cancel = true;
                _closeAfterCancel = true;
                RequestCancel();
                return;
            }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _debounce.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// 自绘进度条（A-11 收尾）。原生 <see cref="ProgressBar"/> 在本机 200% 缩放 + 可视样式下
/// 只画底槽、不画填充：搬 500 MB 的文件时用户看到的是一条永远空着的灰条，和"卡住了"没区别。
/// 这里自己画：圆角底槽 + 蓝色填充，任何一帧都能看出走到了几成。
/// </summary>
internal sealed class MoveBar : Control
{
    private int _maximum = 1000;
    private int _value;

    public MoveBar()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        TabStop = false;
        // 自绘控件对读屏软件是"空白"，补上角色与名字
        AccessibleRole = AccessibleRole.ProgressBar;
        AccessibleName = "搬迁进度";
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Maximum
    {
        get => _maximum;
        set
        {
            _maximum = Math.Max(1, value);
            _value = Math.Clamp(_value, 0, _maximum);
            Invalidate();
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => _value;
        set
        {
            int v = Math.Clamp(value, 0, _maximum);
            if (v == _value) return;
            _value = v;
            Invalidate();
        }
    }

    public double Fraction => (double)_value / _maximum;

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var background = new SolidBrush(BackColor)) g.FillRectangle(background, ClientRectangle);

        var box = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        int radius = Math.Max(2, box.Height / 2);

        using (var track = Rounded(box, radius))
        {
            using (var back = new SolidBrush(Theme.Border))
            {
                g.FillPath(back, track);
            }

            int filled = (int)Math.Round(box.Width * Fraction);
            if (filled <= 0) return;
            // 圆角半径下最短也要画出两个半圆，否则刚开头那几像素看起来像没动
            var part = new Rectangle(box.X, box.Y, Math.Min(box.Width, Math.Max(radius * 2, filled)), box.Height);
            using var fillPath = Rounded(part, radius);
            using var fill = new SolidBrush(Theme.Accent);
            g.FillPath(fill, fillPath);
        }
    }

    private static System.Drawing.Drawing2D.GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = Math.Max(1, radius * 2);
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        if (r.Width <= d || r.Height <= d)
        {
            path.AddRectangle(r);
            return path;
        }

        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}


