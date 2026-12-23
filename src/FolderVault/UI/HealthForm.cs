using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-16：健康检查页——一眼看清七项状态，并就地修复。</summary>
internal sealed class HealthForm : Form
{
    private readonly IVaultService _svc;
    private readonly UiListView _list = new();
    private readonly UiTextBox _detail = new(true);
    private readonly Label _summary = new();
    private readonly CheckBox _full = new();
    private readonly UiButton _fix = new();
    private readonly UiButton _run = new();
    private HealthReport? _report;

    private HealthForm(IVaultService svc)
    {
        _svc = svc;
        Text = "健康检查";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(860, 600);
        MinimumSize = new Size(720, 520);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        _summary.Left = 16;
        _summary.Top = 14;
        _summary.Width = 828;
        _summary.Height = 36;
        _summary.Font = Theme.Body;
        _summary.ForeColor = Theme.TextSecondary;
        _summary.BackColor = Color.Transparent;
        _summary.Text = "点击「重新检查」开始对账。";
        _summary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_summary);

        _list.Left = 16;
        _list.Top = 58;
        _list.Width = 828;
        _list.Height = 270;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        Theme.StyleList(_list, 28);
        _list.Columns.Add("状态", 70);
        _list.Columns.Add("检查项", 200);
        _list.Columns.Add("结果", 550);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _list.SelectedIndexChanged += (_, _) => ShowSelectedDetail();
        _list.Resize += (_, _) => FitColumns();
        Controls.Add(_list);

        _detail.Left = 16;
        _detail.Top = 338;
        _detail.Width = 828;
        _detail.Height = 200;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.Font = Theme.Body;
        _detail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_detail);

        int bottomTop = 600 - 16 - 34;

        _full.Text = "容器校验用全量（默认抽样 5 个或 10%）";
        _full.Left = 16;
        _full.Top = bottomTop + 6;
        _full.Width = 380;
        _full.Height = 24;
        _full.ForeColor = Theme.TextSecondary;
        _full.BackColor = Color.Transparent;
        _full.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        Controls.Add(_full);

        _run.Text = "重新检查";
        _run.Kind = UiButtonKind.Primary;
        _run.Size = new Size(110, 34);
        _run.AutoSize = false;
        _run.Left = 426;
        _run.Top = bottomTop;
        _run.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        _run.Click += (_, _) => RunCheck();
        Controls.Add(_run);

        _fix.Text = "修复";
        _fix.Kind = UiButtonKind.Secondary;
        _fix.Size = new Size(96, 34);
        _fix.AutoSize = false;
        _fix.Left = 544;
        _fix.Top = bottomTop;
        _fix.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        _fix.Enabled = false;
        _fix.Click += (_, _) => RunFix();
        Controls.Add(_fix);

        var copy = Theme.Button("复制报告", UiButtonKind.Secondary, autoSize: false);
        copy.Size = new Size(100, 34);
        copy.Left = 648;
        copy.Top = bottomTop;
        copy.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        copy.Enabled = false;
        copy.Click += (_, _) =>
        {
            if (_report == null) return;
            try
            {
                Clipboard.SetText(_report.ToText());
                _summary.Text = "报告已复制到剪贴板。";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "复制失败：" + ex.Message, "FolderVault",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        Controls.Add(copy);

        var close = Theme.Button("关闭", UiButtonKind.Secondary, autoSize: false);
        close.Size = new Size(88, 34);
        close.Left = 756;
        close.Top = bottomTop;
        close.DialogResult = DialogResult.Cancel;
        close.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(close);
        CancelButton = close;
        _copyButton = copy;

        Shown += (_, _) => RunCheck();
        UiScale.Apply(this);
    }

    private readonly UiButton _copyButton;

    private void FitColumns()
    {
        int w = _list.ClientSize.Width;
        if (w < 300 || _list.Columns.Count < 3) return;
        int c0 = UiScale.Px(70);
        int c1 = UiScale.Px(200);
        _list.Columns[0].Width = c0;
        _list.Columns[1].Width = c1;
        _list.Columns[2].Width = Math.Max(UiScale.Px(240), w - c0 - c1 - 4);
    }

    private HealthItem? Selected =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as HealthItem : null;

    private bool _busyOperation;

    private async void RunCheck()
    {
        if (_busyOperation) return; // 检查与修复互斥，防重复点击
        bool full = _full.Checked;
        HealthReport? report = null;
        _busyOperation = true;
        try
        {
            _run.Enabled = false;
            _fix.Enabled = false;
            _summary.Text = "正在检查…";
            bool completed = await BusyForm.RunProgressAsync(this, "健康检查", (ct, status, _) =>
            {
                report = _svc.RunHealthCheck(full, status, ct); // U03：传入令牌，不再丢弃
            });
            if (!completed)
            {
                _summary.Text = "健康检查已取消，未修改任何数据。";
                return;
            }
            _report = report;
            Fill(report);
        }
        catch (Exception ex)
        {
            _summary.Text = "检查未完成（数据未改动）：" + ex.Message;
        }
        finally
        {
            _busyOperation = false;
            _run.Enabled = true;
            ShowSelectedDetail();
        }
    }

    private void Fill(HealthReport? report)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        if (report == null)
        {
            _list.EndUpdate();
            return;
        }
        foreach (var item in report.Items)
        {
            string mark = item.Status switch
            {
                "ok" => "正常",
                "warn" => "提醒",
                "fail" => "异常",
                _ => "信息"
            };
            var row = new ListViewItem(mark) { Tag = item };
            row.SubItems.Add(item.Title);
            row.SubItems.Add(item.Detail.Replace("\n", " ／ ", StringComparison.Ordinal));
            row.ForeColor = item.Status switch
            {
                "ok" => Theme.Success,
                "warn" => Theme.Warning,
                "fail" => Theme.Danger,
                _ => Theme.TextSecondary
            };
            _list.Items.Add(row);
        }
        _list.EndUpdate();

        _summary.Text = report.Summary + "   （" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "）";
        _copyButton.Enabled = true;
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
        ShowSelectedDetail();
    }

    private void ShowSelectedDetail()
    {
        var item = Selected;
        if (item == null)
        {
            _detail.Text = "";
            _fix.Enabled = false;
            return;
        }
        _detail.Text = item.Title + "\r\n\r\n" + item.Detail;
        _fix.Text = item.FixLabel.Length > 0 ? item.FixLabel : "修复";
        _fix.Enabled = item.FixLabel.Length > 0;
    }

    private async void RunFix()
    {
        if (_busyOperation) return;
        var item = Selected;
        if (item == null || item.FixLabel.Length == 0) return;

        if (item.FixKey == "security")
        {
            MessageBox.Show(this,
                "请使用「工具 → 设置/更新密保问题」重新设置三项密保，完成后回来复查。",
                "重设密保问题", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (item.FixKey == "recovery-key")
        {
            MessageBox.Show(this,
                "请使用「工具 → 设置恢复密钥」重新生成一张恢复密钥，完成后回来复查。",
                "重设恢复密钥", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (item.Fix == null && item.FixWithToken == null) return;

        _busyOperation = true;
        string message = "";
        bool completed = false;
        try
        {
            _run.Enabled = false;
            _fix.Enabled = false;
            completed = await BusyForm.RunCancellableAsync(this, item.FixLabel, (ct, status) =>
            {
                status.Report("正在执行：" + item.FixLabel + "（可在安全点取消）");
                message = item.FixWithToken != null ? item.FixWithToken(ct) : item.Fix!();
            });
            if (!completed)
                message = "修复已取消。数据未按不完整结果提交；请重新检查确认当前状态。";
        }
        catch (Exception ex)
        {
            message = "修复未完成：" + ex.Message + "\n\n数据不会被当作已修复；请根据上方原因处理后重新检查。";
        }
        finally
        {
            _busyOperation = false;
            _run.Enabled = true;
            ShowSelectedDetail();
        }

        MessageBox.Show(this, message, completed ? "修复结果" : "修复未完成/已取消", MessageBoxButtons.OK,
            completed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        if (completed) RunCheck(); // F06：只复查一次
    }

    public static void Show(IWin32Window? owner, IVaultService svc)
    {
        using var f = new HealthForm(svc);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}