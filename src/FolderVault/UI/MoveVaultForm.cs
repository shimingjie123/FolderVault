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
#pragma warning restore CS0649

    private readonly IVaultService _svc;
    private readonly Action? _onChanged;

    private readonly Label _current = new();
    private readonly Label _preview = new();
    private readonly Label _status = new();
    private readonly TextBox _path = new();
    private readonly Button _browse = new();
    private readonly Button _reset = new();
    private readonly Button _start = new();
    private readonly Button _cancel = new();
    private readonly ProgressBar _bar = new();
    private readonly System.Windows.Forms.Timer _debounce = new();
    private readonly int _pad;
    private bool _busy;
    private bool _moved;
    private MovePreview? _plan;
    private CancellationTokenSource? _cts;

    internal string NewRoot => _path.Text.Trim();
    internal string PreviewText => _preview.Text;
    internal string CurrentText => _current.Text;
    internal bool CanStart => !_busy && _plan is { CanProceed: true };
    internal MovePreview? Plan => _plan;
    internal bool Moved => _moved;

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
        Font = new Font("Microsoft YaHei UI", 10F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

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
            Color.FromArgb(30, 30, 30), new Font("Microsoft YaHei UI", 15F, FontStyle.Bold));
        title.Margin = new Padding(0, 0, 0, UiScale.Px(16));
        flow.Controls.Add(title);

        flow.Controls.Add(NewLabel("一、现在放在哪", Color.FromArgb(30, 30, 30), Bold()));
        flow.Controls.Add(_current);
        flow.Controls.Add(NewLabel(
            "默认是每块磁盘根目录下各有一个隐藏文件夹（.fvaulthide-u-…）。改成自定义文件夹后，" +
            "容器只会放在那里，其它磁盘上不再新建。", Color.FromArgb(100, 100, 100)));

        flow.Controls.Add(NewLabel("二、要搬到哪", Color.FromArgb(30, 30, 30), Bold()));
        var row = new TableLayoutPanel
        {
            ColumnCount = 3,
            RowCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0, 0, 0, UiScale.Px(6)),
            Dock = DockStyle.Top
        };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _path.Dock = DockStyle.Fill;
        _path.Margin = new Padding(0, UiScale.Px(4), UiScale.Px(8), 0);
        _path.Font = new Font("Microsoft YaHei UI", 10F);
        _path.PlaceholderText = "留空 = 使用默认位置（每块磁盘各一个）";
        _path.TextChanged += (_, _) =>
        {
            _debounce.Stop();
            _debounce.Start();
        };

        _browse.Text = "浏览…";
        _browse.AutoSize = true;
        _browse.MinimumSize = new Size(UiScale.Px(92), UiScale.Px(32));
        _browse.Margin = new Padding(0, 0, UiScale.Px(8), 0);
        _browse.Click += (_, _) => Browse();

        _reset.Text = "恢复默认";
        _reset.AutoSize = true;
        _reset.MinimumSize = new Size(UiScale.Px(96), UiScale.Px(32));
        _reset.Margin = new Padding(0);
        _reset.Click += (_, _) => { _path.Text = ""; RefreshPreview(); };

        row.Controls.Add(_path, 0, 0);
        row.Controls.Add(_browse, 1, 0);
        row.Controls.Add(_reset, 2, 0);
        flow.Controls.Add(row);
        flow.Controls.Add(NewLabel(
            "只支持本机固定磁盘（NTFS）上的普通文件夹。网络盘、U 盘、系统目录、程序目录都不行；" +
            "也不能是保险箱目录自己或它的子目录。", Color.FromArgb(100, 100, 100)));

        flow.Controls.Add(NewLabel("三、搬之前看一眼", Color.FromArgb(30, 30, 30), Bold()));
        _preview.ForeColor = Color.FromArgb(60, 60, 60);
        flow.Controls.Add(_preview);
        flow.Controls.Add(NewLabel(
            "搬迁顺序：复制/改名 → 逐个校验 → 更新登记 → 删除旧文件。" +
            "中途断电或关掉程序，下次启动会自动收尾：没校验完的副本会被清掉，数据不会只剩一份。" +
            "搬完请打开一两个文件确认能正常解密，并顺手跑一次「工具 → 健康检查」。",
            Color.FromArgb(100, 100, 100)));

        _bar.Dock = DockStyle.Top;
        _bar.Height = UiScale.Px(10);
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Visible = false;
        flow.Controls.Add(_bar);

        _status.ForeColor = Color.FromArgb(60, 60, 60);
        _status.Visible = false;
        flow.Controls.Add(_status);

        // 这三段是内容型文本，必须自动高度并按宽度换行；
        // 否则 Label 默认 AutoSize=false、尺寸为 0，界面上等于什么也没显示。
        foreach (var lbl in new[] { _current, _preview, _status })
        {
            lbl.AutoSize = true;
            lbl.Margin = new Padding(0, UiScale.Px(4), 0, UiScale.Px(10));
        }

        // 底部按钮条
        var bar = new Panel { Dock = DockStyle.Bottom, Height = UiScale.Px(60), Padding = new Padding(_pad, 0, _pad, 0) };
        foreach (var b in new[] { _start, _cancel })
        {
            b.AutoSize = true;
            b.MinimumSize = new Size(UiScale.Px(120), UiScale.Px(34));
            b.Padding = new Padding(UiScale.Px(10), 0, UiScale.Px(10), 0);
        }
        _start.Text = "开始搬迁";
        _start.Enabled = false;
        _start.Click += (_, _) => _ = StartAsync();
        _cancel.Text = "取消";
        _cancel.Click += (_, _) => Close();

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
        Controls.Add(bar);

        content.Resize += (_, _) => UpdateWrapWidth(flow);
        _debounce.Interval = 350;
        _debounce.Tick += (_, _) => { _debounce.Stop(); RefreshPreview(); };

        UpdateWrapWidth(flow);
        LoadCurrent();
        RefreshPreview();
    }

    private static Font Bold() => new("Microsoft YaHei UI", 11F, FontStyle.Bold);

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
    }

    private void LoadCurrent()
    {
        VaultRootStatus status;
        try { status = _svc.CurrentRootStatus(); }
        catch (Exception ex)
        {
            _current.Text = "读取当前位置失败：" + ex.Message;
            return;
        }

        var lines = new List<string> { "位置：" + status.Describe() };
        if (status.Directories.Count > 0)
            lines.Add("实际目录：" + string.Join("、", status.Directories));
        if (AppPaths.RootHistory.Count > 0)
            lines.Add("历史位置（仍会被扫描）：" + string.Join("、", AppPaths.RootHistory));
        _current.Text = string.Join("\n", lines);
        _current.ForeColor = Color.FromArgb(60, 60, 60);
    }

    internal void RefreshPreview()
    {
        _debounce.Stop();
        try
        {
            _plan = _svc.PreviewMove(NewRoot);
        }
        catch (Exception ex)
        {
            _plan = null;
            _preview.Text = "无法预览：" + ex.Message;
            _preview.ForeColor = Color.FromArgb(176, 0, 32);
            _start.Enabled = false;
            return;
        }

        var lines = new List<string> { _plan.Describe() };
        foreach (var b in _plan.Blockers) lines.Add("· " + b);
        if (!_plan.ToDefault && NewRoot.Length == 0 && !_plan.Ok)
            lines.Add("提示：留空表示回到默认位置（每块磁盘各一个）。");
        if (_plan.Containers == 0 && _plan.Orphans == 0)
            lines.Add("当前没有要搬的容器：现在只会更新位置设置，之后新加的文件就按新位置存放。");

        _preview.Text = string.Join("\n", lines);
        _preview.ForeColor = _plan.CanProceed || _plan.Containers + _plan.Orphans == 0 && _plan.Ok
            ? Color.FromArgb(60, 60, 60)
            : Color.FromArgb(176, 0, 32);
        _start.Enabled = !_busy && _plan.Ok && _plan.Blockers.Count == 0;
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
        if (_busy || _plan == null) return;

        var plan = _plan;
        if (plan.Blockers.Count > 0) return;

        if (!SkipConfirm)
        {
            string where = plan.ToDefault ? "默认位置（每块磁盘各一个）" : plan.NewRoot;
            string body = "把 " + plan.Containers + " 个容器（约 " + ProgressInfo.FormatBytes(plan.Bytes) + "）搬到：\n" +
                          where + "\n\n" +
                          (plan.SameVolume
                              ? "同一块磁盘，改名即可，通常几秒完成。"
                              : "跨磁盘搬运，需要按数据量复制一遍。搬迁过程中请不要关闭程序。") +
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
        _cancel.Click += CancelMove;

        _bar.Visible = true;
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Minimum = 0;
        _bar.Maximum = 1000;
        _bar.Value = 0;
        _status.Visible = true;
        _status.ForeColor = Color.FromArgb(60, 60, 60);
        _status.Text = "准备中…";

        var progress = new Progress<ProgressInfo>(p =>
        {
            if (p.BytesTotal > 0)
                _bar.Value = (int)Math.Clamp(p.BytesDone * 1000 / p.BytesTotal, 0, 1000);
            _status.Text = p.Stage + " " + p.ItemName + "（" + ProgressInfo.FormatBytes(p.BytesDone) +
                           " / " + ProgressInfo.FormatBytes(p.BytesTotal) + "）";
        });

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
            _busy = false;
            _cts?.Dispose();
            _cts = null;
            _cancel.Click -= CancelMove;
            _cancel.Text = "取消";
            _cancel.Enabled = true;
            _path.Enabled = true;
            _browse.Enabled = true;
            _reset.Enabled = true;
        }

        _bar.Visible = false;

        if (result.Ok)
        {
            _moved = true;
            _status.ForeColor = Color.FromArgb(0, 110, 60);
            _status.Text = result.Message;
            if (result.Warnings.Count > 0)
                _status.Text += "\n" + string.Join("\n", result.Warnings.Select(w => "· " + w));
            _onChanged?.Invoke();
            LoadCurrent();
            RefreshPreview();

            MessageBox.Show(this,
                result.Message + "\n\n" +
                "建议现在做两件事：\n" +
                "1. 随便打开一两个文件，确认能正常解密；\n" +
                "2. 跑一次「工具 → 健康检查」，看「保险箱数据位置」这一项是否正常。\n\n" +
                (result.Warnings.Count > 0 ? "另外还有需要留意的：\n· " + string.Join("\n· ", result.Warnings) : ""),
                "更改保险箱数据位置", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        _status.ForeColor = Color.FromArgb(176, 0, 32);
        _status.Text = result.Message;
        MessageBox.Show(this, result.Message, "更改保险箱数据位置", MessageBoxButtons.OK,
            result.Cancelled ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        RefreshPreview();
    }

    private void CancelMove(object? sender, EventArgs e)
    {
        if (_cts == null) return;
        _cancel.Enabled = false;
        _status.Text = "正在中止，等当前文件处理完…";
        _cts.Cancel();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
            return;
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