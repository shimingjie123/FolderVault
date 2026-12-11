using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-25：环境体检页。一屏列出"这台机器适不适合放保险箱"，
/// 每条都能看到原因和下一步；不做任何自动修改。
/// </summary>
internal sealed class EnvironmentForm : Form
{
    private readonly ListView _list = new();
    private readonly TextBox _detail = new();
    private readonly Label _summary = new();
    private readonly Button _copy = new();
    private EnvironmentReport? _report;

    internal EnvironmentForm()
    {
        Text = "环境体检";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(820, 540);
        MinimumSize = new Size(680, 460);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        _summary.Left = 14;
        _summary.Top = 12;
        _summary.Width = 790;
        _summary.Height = 40;
        _summary.ForeColor = Color.FromArgb(70, 70, 70);
        _summary.Text = "正在检查…";
        _summary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_summary);

        _list.Left = 14;
        _list.Top = 56;
        _list.Width = 790;
        _list.Height = 270;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        _list.Columns.Add("状态", 70);
        _list.Columns.Add("检查项", 300);
        _list.Columns.Add("下一步", 410);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _list.SelectedIndexChanged += (_, _) => ShowSelected();
        Controls.Add(_list);

        _detail.Left = 14;
        _detail.Top = 336;
        _detail.Width = 790;
        _detail.Height = 140;
        _detail.Multiline = true;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.BackColor = Color.FromArgb(248, 249, 250);
        _detail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_detail);

        var run = new Button
        {
            Text = "重新检查",
            Width = 108,
            Height = 32,
            Left = 470,
            Top = 492,
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom
        };
        run.Click += (_, _) => RunCheck();
        Controls.Add(run);

        _copy.Text = "复制报告";
        _copy.Width = 100;
        _copy.Height = 32;
        _copy.Left = 588;
        _copy.Top = 492;
        _copy.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        _copy.Enabled = false;
        _copy.Click += (_, _) =>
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
        Controls.Add(_copy);

        var close = new Button
        {
            Text = "关闭",
            Width = 88,
            Height = 32,
            Left = 696,
            Top = 492,
            DialogResult = DialogResult.Cancel,
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom
        };
        Controls.Add(close);
        CancelButton = close;

        Shown += (_, _) => RunCheck();
        UiScale.Apply(this);
    }

    private void RunCheck()
    {
        _report = EnvironmentCheck.Scan();
        Fill(_report);
    }

    private void Fill(EnvironmentReport report)
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var f in report.Findings
                     .OrderByDescending(x => x.Level)
                     .ThenBy(x => x.Title, StringComparer.CurrentCulture))
        {
            var row = new ListViewItem(f.LevelText) { Tag = f };
            row.SubItems.Add(f.Title);
            row.SubItems.Add(f.NextStep.Replace("\n", " ／ ", StringComparison.Ordinal));
            row.ForeColor = f.Level switch
            {
                EnvLevel.Ok => Color.FromArgb(30, 120, 60),
                EnvLevel.Advice => Color.FromArgb(70, 70, 70),
                EnvLevel.Warning => Color.FromArgb(170, 110, 0),
                _ => Color.Firebrick
            };
            _list.Items.Add(row);
        }
        _list.EndUpdate();

        _summary.Text = report.Summary;
        _copy.Enabled = true;
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
        ShowSelected();
    }

    private void ShowSelected()
    {
        if (_list.SelectedItems.Count == 0 || _list.SelectedItems[0].Tag is not EnvFinding f)
        {
            _detail.Text = "";
            return;
        }

        string text = "【" + f.LevelText + "】" + f.Title;
        if (f.Detail.Length > 0) text += "\r\n\r\n" + f.Detail;
        if (f.NextStep.Length > 0) text += "\r\n\r\n下一步：" + f.NextStep;
        _detail.Text = text;
    }

    public static void ShowFor(IWin32Window? owner)
    {
        using var f = new EnvironmentForm();
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}
