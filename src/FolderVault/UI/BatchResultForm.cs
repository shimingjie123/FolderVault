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
        ClientSize = new Size(720, 468);
        MinimumSize = new Size(620, 400);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        var head = new Label
        {
            Left = 20,
            Top = 16,
            Width = 680,
            Height = 48,
            Text = summary,
            Font = Theme.Body,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };
        Controls.Add(head);

        var list = new UiListView
        {
            Left = 20,
            Top = 76,
            Width = 680,
            Height = 324,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
        };
        Theme.StyleList(list, 28);
        list.Columns.Add("项目", 230);
        list.Columns.Add("结果", 80);
        list.Columns.Add("说明", 500);
        void FitColumns()
        {
            int w = list.ClientSize.Width;
            if (w < 200 || list.Columns.Count < 3) return;
            int c0 = Math.Max(UiScale.Px(160), (int)(w * 0.32));
            int c1 = UiScale.Px(80);
            list.Columns[0].Width = c0;
            list.Columns[1].Width = c1;
            list.Columns[2].Width = Math.Max(UiScale.Px(200), w - c0 - c1 - 4);
        }
        list.Resize += (_, _) => FitColumns();
        foreach (var r in rows)
        {
            var row = new ListViewItem(r.Name);
            row.SubItems.Add(r.Status);
            row.SubItems.Add(r.Detail);
            if (r.Status == "失败") row.ForeColor = Theme.Danger;
            else if (r.Status == "改名") row.ForeColor = Theme.Warning;
            else if (r.Status == "成功") row.ForeColor = Theme.Success;
            list.Items.Add(row);
        }
        Controls.Add(list);

        // 底部留白不足时优先压缩列表，不挤压按钮
        list.Height = Math.Max(80, ClientSize.Height - 76 - 12 - 34 - 16);

        var copy = Theme.Button("复制结果", UiButtonKind.Secondary, autoSize: false);
        copy.Size = new Size(100, 34);
        copy.Left = 20;
        copy.Top = ClientSize.Height - 16 - 34;
        copy.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        copy.Click += (_, _) => Copy();
        Controls.Add(copy);

        var close = Theme.Button("关闭", UiButtonKind.Primary, autoSize: false);
        close.Size = new Size(88, 34);
        close.Left = 720 - 20 - 88;
        close.Top = ClientSize.Height - 16 - 34;
        close.DialogResult = DialogResult.OK;
        close.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;
        UiScale.Apply(this);
        FitColumns();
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