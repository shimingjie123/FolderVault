using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace FolderVault;

internal sealed class BatchRow
{
    public string Name { get; init; } = "";
    public string Status { get; init; } = "";
    public string Detail { get; init; } = "";
}

/// <summary>Q-07：批量操作的结果页，取代一次性 MessageBox。</summary>
internal sealed class BatchResultForm : Form
{
    private readonly List<BatchRow> _rows;
    private readonly string _summary;

    private BatchResultForm(string title, string summary, List<BatchRow> rows)
    {
        _rows = rows;
        _summary = summary;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 460);
        MinimumSize = new Size(600, 380);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        var head = new Label
        {
            Left = 14,
            Top = 14,
            Width = 690,
            Height = 52,
            Text = summary,
            ForeColor = Color.FromArgb(60, 60, 60)
        };
        Controls.Add(head);

        var list = new ListView
        {
            Left = 14,
            Top = 72,
            Width = 692,
            Height = 320,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
        };
        list.Columns.Add("项目", 230);
        list.Columns.Add("结果", 80);
        list.Columns.Add("说明", 500);
        foreach (var r in rows)
        {
            var row = new ListViewItem(r.Name);
            row.SubItems.Add(r.Status);
            row.SubItems.Add(r.Detail);
            if (r.Status == "失败") row.ForeColor = Color.Firebrick;
            else if (r.Status == "改名") row.ForeColor = Color.FromArgb(170, 110, 0);
            list.Items.Add(row);
        }
        Controls.Add(list);

        var copy = new Button
        {
            Text = "复制结果",
            Width = 100,
            Height = 32,
            Left = 14,
            Top = 406,
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom
        };
        copy.Click += (_, _) => Copy();
        Controls.Add(copy);

        var close = new Button
        {
            Text = "关闭",
            Width = 88,
            Height = 32,
            Left = 618,
            Top = 406,
            DialogResult = DialogResult.OK,
            Anchor = AnchorStyles.Right | AnchorStyles.Bottom
        };
        Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
        UiScale.Apply(this);
    }

    private void Copy()
    {
        var sb = new StringBuilder();
        sb.AppendLine(_summary);
        foreach (var r in _rows)
            sb.AppendLine(r.Name + "\t" + r.Status + "\t" + r.Detail);
        try { Clipboard.SetText(sb.ToString()); }
        catch (Exception) { }
    }

    public static void Show(IWin32Window? owner, string title, string summary, List<BatchRow> rows)
    {
        using var f = new BatchResultForm(title, summary, rows);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}
