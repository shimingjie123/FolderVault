using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-25：环境体检页。一屏列出"这台机器适不适合放保险箱"，
/// 每条都能看到原因和下一步；不做任何自动修改。
/// </summary>
internal sealed class EnvironmentForm : Form
{
    private readonly UiListView _list = new();
    private readonly UiTextBox _detail = new(true);
    private readonly Label _summary = new();
    private readonly UiButton _copy = new();
    private EnvironmentReport? _report;

    internal EnvironmentForm()
    {
        Text = "环境体检";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(820, 540);
        MinimumSize = new Size(680, 460);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        _summary.Left = 16;
        _summary.Top = 14;
        _summary.Width = 788;
        _summary.Height = 36;
        _summary.Font = Theme.Body;
        _summary.ForeColor = Theme.TextSecondary;
        _summary.BackColor = Color.Transparent;
        _summary.Text = "正在检查…";
        _summary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_summary);

        _list.Left = 16;
        _list.Top = 58;
        _list.Width = 788;
        _list.Height = 258;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.HideSelection = false;
        Theme.StyleList(_list, 28);
        _list.Columns.Add("状态", 70);
        _list.Columns.Add("检查项", 300);
        _list.Columns.Add("下一步", 410);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _list.SelectedIndexChanged += (_, _) => ShowSelected();
        _list.Resize += (_, _) => FitColumns();
        Controls.Add(_list);

        _detail.Left = 16;
        _detail.Top = 326;
        _detail.Width = 788;
        _detail.Height = 152;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.Font = Theme.Body;
        _detail.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(_detail);

        int bottomTop = 540 - 16 - 34;

        var run = Theme.Button("重新检查", UiButtonKind.Primary, autoSize: false);
        run.Size = new Size(108, 34);
        run.Left = 492;
        run.Top = bottomTop;
        run.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        run.Click += (_, _) => RunCheck();
        Controls.Add(run);

        _copy.Text = "复制报告";
        _copy.Kind = UiButtonKind.Secondary;
        _copy.Size = new Size(100, 34);
        _copy.AutoSize = false;
        _copy.Left = 608;
        _copy.Top = bottomTop;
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

        var close = Theme.Button("关闭", UiButtonKind.Secondary, autoSize: false);
        close.Size = new Size(88, 34);
        close.Left = 716;
        close.Top = bottomTop;
        close.DialogResult = DialogResult.Cancel;
        close.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(close);
        CancelButton = close;

        Shown += (_, _) => RunCheck();
        UiScale.Apply(this);
    }

    private void FitColumns()
    {
        int w = _list.ClientSize.Width;
        if (w < 300 || _list.Columns.Count < 3) return;
        int c0 = UiScale.Px(70);
        int c1 = UiScale.Px(300);
        _list.Columns[0].Width = c0;
        _list.Columns[1].Width = c1;
        _list.Columns[2].Width = Math.Max(UiScale.Px(240), w - c0 - c1 - 4);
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
                EnvLevel.Ok => Theme.Success,
                EnvLevel.Advice => Theme.TextSecondary,
                EnvLevel.Warning => Theme.Warning,
                _ => Theme.Danger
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