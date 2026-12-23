using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// 统一列表：Details 视图下接管表头与行的绘制。
/// 仍然是标准 <see cref="ListView"/>（整行选中、多选、列宽拖动、键盘导航、无障碍语义全部保留），
/// 只是把系统那套 3D 表头和深蓝选中块换成扁平表头、品牌色选中行 + 左侧色条与悬停高亮。
/// </summary>
internal sealed class UiListView : ListView
{
    private const int LvmSetExtendedListViewStyle = 0x1000 + 54;
    private const int LvsExDoubleBuffer = 0x00010000;

    private int _hotIndex = -1;

    public UiListView()
    {
        View = View.Details;
        FullRowSelect = true;
        OwnerDraw = true;
        GridLines = false;
        HideSelection = false;
        BorderStyle = BorderStyle.None;
        BackColor = Theme.Surface;
        ForeColor = Theme.Text;
        Font = Theme.Ui(9F);
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    /// <summary>当前排序列（-1 表示未排序）；只在表头画箭头，实际排序由调用方负责。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SortColumn { get; set; } = -1;

    /// <summary>排序方向。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool SortAscending { get; set; } = true;

    /// <summary>测试可强制指定高对比度分支；null 时读系统 SystemInformation.HighContrast。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool? HighContrastOverride { get; set; }

    private bool IsHighContrast => HighContrastOverride ?? SystemInformation.HighContrast;

    internal bool HasKeyboardFocusIndicator(ListViewItem item) =>
        item.Focused && (Focused || ShowFocusCues);

    internal static (Color Back, Color Fore) ResolvePalette(bool selected, bool highContrast, Color normalFore)
    {
        if (!highContrast)
            return (selected ? Theme.Selection : Theme.Surface, selected ? Theme.Text : normalFore);
        return (selected ? SystemColors.Highlight : SystemColors.Window,
            selected ? SystemColors.HighlightText : SystemColors.WindowText);
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // 自绘时原生控件仍会先擦一次底；打开扩展双缓冲可以彻底消掉滚动/悬停时的闪烁。
        try
        {
            SendMessage(Handle, LvmSetExtendedListViewStyle,
                (IntPtr)LvsExDoubleBuffer, (IntPtr)LvsExDoubleBuffer);
        }
        catch (Exception)
        {
            // 双缓冲只是观感优化，失败不影响功能
        }
    }

    // ---------- 表头 ----------

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        Graphics g = e.Graphics;
        Rectangle r = e.Bounds;

        bool hc = IsHighContrast;
        using (var back = new SolidBrush(hc ? SystemColors.Control : Theme.SurfaceAlt))
            g.FillRectangle(back, r);

        using (var pen = new Pen(hc ? SystemColors.ControlDark : Theme.Border))
        {
            g.DrawLine(pen, r.Left, r.Bottom - 1, r.Right, r.Bottom - 1);
            if (e.ColumnIndex < Columns.Count - 1)
                g.DrawLine(pen, r.Right - 1, r.Top + UiScale.Px(8), r.Right - 1, r.Bottom - UiScale.Px(9));
        }

        int inset = UiScale.Px(10);
        bool sorted = e.ColumnIndex == SortColumn;
        var textRect = new Rectangle(r.Left + inset, r.Top, Math.Max(4, r.Width - inset * 2 - (sorted ? UiScale.Px(14) : 0)), r.Height);

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        flags |= (e.Header?.TextAlign ?? HorizontalAlignment.Left) switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left
        };

        TextRenderer.DrawText(g, e.Header?.Text ?? "", Theme.Ui(9F, FontStyle.Bold), textRect,
            hc ? SystemColors.ControlText : sorted ? Theme.Text : Theme.TextSecondary, flags);

        if (sorted) DrawSortArrow(g, r);
    }

    private void DrawSortArrow(Graphics g, Rectangle header)
    {
        int size = Math.Max(6, UiScale.Px(8));
        int cx = header.Right - UiScale.Px(12) - size / 2;
        int cy = header.Top + header.Height / 2;
        int half = size / 2;

        Point[] pts = SortAscending
            ? new[] { new Point(cx - half, cy + half / 2), new Point(cx + half, cy + half / 2), new Point(cx, cy - half / 2) }
            : new[] { new Point(cx - half, cy - half / 2), new Point(cx + half, cy - half / 2), new Point(cx, cy + half / 2) };

        g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(IsHighContrast ? SystemColors.ControlText : Theme.TextSecondary);
            g.FillPolygon(brush, pts);
    }

    // ---------- 行 ----------

    protected override void OnDrawItem(DrawListViewItemEventArgs e)
    {
        Graphics g = e.Graphics;
        Rectangle item = e.Item.Bounds;
        var row = new Rectangle(0, item.Top, Math.Max(ClientSize.Width, item.Right), item.Height);

        bool hc = IsHighContrast;
        Color back = hc
            ? e.Item.Selected ? SystemColors.Highlight : e.ItemIndex == _hotIndex ? SystemColors.ControlLight : SystemColors.Window
            : e.Item.Selected ? Theme.Selection
                : e.ItemIndex == _hotIndex ? Theme.SurfaceHover
                : (e.ItemIndex % 2 == 1) ? Theme.RowAlt
                : Theme.Surface;

        using (var brush = new SolidBrush(back))
            g.FillRectangle(brush, row);

        if (e.Item.Selected)
        {
            using var accent = new SolidBrush(hc ? SystemColors.HighlightText : Theme.Accent);
            g.FillRectangle(accent, new Rectangle(0, item.Top, Math.Max(2, UiScale.Px(3)), item.Height));
        }

        using (var pen = new Pen(hc ? SystemColors.ControlDark : Theme.RowLine))
            g.DrawLine(pen, 0, item.Bottom - 1, row.Width, item.Bottom - 1);

        // U04：键盘焦点行画独立虚线焦点框（多选时也能分辨当前键盘所在行；高对比度用系统 WindowText）
        if (e.Item.Focused && (Focused || ShowFocusCues || HighContrastOverride.HasValue))
        {
            var focusRect = new Rectangle(1, item.Top + 1, Math.Max(4, row.Width - 3), Math.Max(2, item.Height - 3));
            using var focusPen = new Pen(hc ? SystemColors.WindowText : Theme.Text, 1)
            {
                DashStyle = System.Drawing.Drawing2D.DashStyle.Dot
            };
            g.DrawRectangle(focusPen, focusRect);
        }
    }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        if (e.SubItem == null) return;
        Rectangle cell = e.SubItem.Bounds;
        if (cell.Width < 8) return;
        var sub = e.SubItem;

        int column = e.ColumnIndex;
        HorizontalAlignment align = column >= 0 && column < Columns.Count
            ? Columns[column].TextAlign
            : HorizontalAlignment.Left;

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        flags |= align switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left
        };

        int inset = UiScale.Px(10);
        var textRect = new Rectangle(cell.Left + inset, cell.Top, Math.Max(4, cell.Width - inset * 2), cell.Height);

        bool hc = IsHighContrast;
        Color fore = hc
            ? e.Item != null && e.Item.Selected ? SystemColors.HighlightText : SystemColors.WindowText
            : e.Item != null && e.Item.Selected ? Theme.Text : sub.ForeColor;
        TextRenderer.DrawText(e.Graphics, sub.Text, Font, textRect, fore, flags);
    }

    // ---------- 悬停 ----------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int index = -1;
        try
        {
            var hit = HitTest(e.Location);
            if (hit.Item != null) index = hit.Item.Index;
        }
        catch (Exception)
        {
            index = -1;
        }
        if (index == _hotIndex) return;
        _hotIndex = index;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hotIndex < 0) return;
        _hotIndex = -1;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        _hotIndex = -1;
        Invalidate();
    }
}