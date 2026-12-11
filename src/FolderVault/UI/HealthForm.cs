using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-16：健康检查页——一眼看清七项状态，并就地修复。</summary>
internal sealed class HealthForm : Form
{
    private readonly IVaultService _svc;
    private readonly ListView _list = new();
    private readonly TextBox _detail = new();
    private readonly Label _summary = new();
    private readonly CheckBox _full = new();
    private readonly Button _fix = new();
    private readonly Button _run = new();
    private HealthReport? _report;

    private HealthForm(IVaultService svc)
    {
        _svc = svc;
        Text = "健康检查";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(860, 600);
        MinimumSize = new Size(720, 520);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        _summary.Left = 14;
        _summary.Top = 12;
        _summary.Width = 830;
        _summary.Height = 40;
        _summary.ForeColor = Color.FromArgb(70, 70, 70);
        _summary.Text = "点击「重新检查」开始对账。";
        Controls.Add(_summary);

        _list.Left = 14;
        _list.Top = 56;
        _list.Width = 830;
        _list.Height = 300;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.Columns.Add("状态", 70);
        _list.Columns.Add("检查项", 200);
        _list.Columns.Add("结果", 550);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _list.SelectedIndexChanged += (_, _) => ShowSelectedDetail();
        Controls.Add(_list);

        _detail.Left = 14;
        _detail.Top = 366;
        _detail.Width = 830;
        _detail.Height = 130;
        _detail.Multiline = true;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.BackColor = Color.FromArgb(248, 249, 250);
        _detail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_detail);

        _full.Text = "容器校验用全量（默认抽样 5 个或 10%）";
        _full.Left = 14;
        _full.Top = 508;
        _full.Width = 320;
        _full.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        Controls.Add(_full);

        _run.Text = "重新检查";
        _run.Width = 110;
        _run.Height = 32;
        _run.Left = 428;
        _run.Top = 504;
        _run.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        _run.Click += (_, _) => RunCheck();
        Controls.Add(_run);

        _fix.Text = "修复";
        _fix.Width = 96;
        _fix.Height = 32;
        _fix.Left = 546;
        _fix.Top = 504;
        _fix.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        _fix.Enabled = false;
        _fix.Click += (_, _) => RunFix();
        Controls.Add(_fix);

        var copy = new Button
        {
            Text = "复制报告",
            Width = 100,
            Height = 32,
            Left = 650,
            Top = 504,
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom,
            Enabled = false
        };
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

        var close = new Button
        {
            Text = "关闭",
            Width = 88,
            Height = 32,
            Left = 758,
            Top = 504,
            DialogResult = DialogResult.Cancel,
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom
        };
        Controls.Add(close);
        CancelButton = close;
        _copyButton = copy;

        Shown += (_, _) => RunCheck();
        UiScale.Apply(this);
    }

    private readonly Button _copyButton;

    private HealthItem? Selected =>
        _list.SelectedItems.Count > 0 ? _list.SelectedItems[0].Tag as HealthItem : null;

    private async void RunCheck()
    {
        bool full = _full.Checked;
        HealthReport? report = null;
        try
        {
            _run.Enabled = false;
            _summary.Text = "正在检查…";
            await BusyForm.RunProgressAsync(this, "健康检查", (_, status, _) =>
            {
                report = _svc.RunHealthCheck(full, status);
            });
            _report = report;
            Fill(report);
        }
        catch (Exception ex)
        {
            _summary.Text = "检查失败：" + ex.Message;
        }
        finally
        {
            _run.Enabled = true;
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
                "ok" => Color.FromArgb(30, 120, 60),
                "warn" => Color.FromArgb(170, 110, 0),
                "fail" => Color.Firebrick,
                _ => Color.FromArgb(70, 70, 70)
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

    private void RunFix()
    {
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
        if (item.Fix == null) return;

        string message = "";
        try
        {
            _fix.Enabled = false;
            message = item.Fix();
        }
        catch (Exception ex)
        {
            message = "修复失败：" + ex.Message;
        }
        finally
        {
            _fix.Enabled = true;
        }
        MessageBox.Show(this, message, "修复结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
        RunCheck();
    }

    public static void Show(IWin32Window? owner, IVaultService svc)
    {
        using var f = new HealthForm(svc);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}
