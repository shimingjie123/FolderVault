using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>主界面行首的小图标（按保护方式区分，色调与徽标一致）。</summary>
internal enum UiRowGlyph
{
    None = 0,
    Vault = 1,
    Key = 2,
    Shield = 3
}

/// <summary>
/// 带「行首图标 + 彩色徽标」的列表行。普通 ListView 行继续走纯文字绘制，互不影响。
/// </summary>
internal sealed class UiRowItem : ListViewItem
{
    public UiRowItem(string[] items) : base(items) { }

    public UiRowGlyph Glyph { get; set; }
    public Color GlyphTone { get; set; } = Theme.Accent;
    public Color GlyphSoft { get; set; } = Theme.AccentSoft;

    public string BadgeText { get; set; } = "";
    public Color BadgeBack { get; set; }
    public Color BadgeFore { get; set; }
    public Color BadgeBorder { get; set; }
}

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

    /// <summary>徽标列索引（-1 表示不启用）；该列优先读取 <see cref="UiRowItem.BadgeText"/> 画成圆角胶囊。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int BadgeColumn { get; set; } = -1;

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

        bool hc = IsHighContrast;
        Color fore = hc
            ? e.Item != null && e.Item.Selected ? SystemColors.HighlightText : SystemColors.WindowText
            : e.Item != null && e.Item.Selected ? Theme.Text : sub.ForeColor;

        int inset = UiScale.Px(10);

        if (e.Item is UiRowItem rich)
        {
            // 第 0 列：行首画保护方式小图标，文字顺延；其余列仍按原逻辑绘制
            if (column == 0 && rich.Glyph != UiRowGlyph.None)
            {
                DrawRowGlyph(e.Graphics, cell, rich, hc);
                int tile = Math.Max(16, UiScale.Px(22));
                int gap = UiScale.Px(8);
                var nameRect = new Rectangle(cell.Left + inset + tile + gap, cell.Top,
                    Math.Max(4, cell.Width - inset * 2 - tile - gap), cell.Height);
                TextRenderer.DrawText(e.Graphics, sub.Text, Font, nameRect, fore,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                return;
            }

            // 保护方式列：圆角胶囊徽标（高对比度时退化为纯文字，保证可读）
            if (column == BadgeColumn && !string.IsNullOrEmpty(rich.BadgeText))
            {
                if (hc)
                {
                    var hcRect = new Rectangle(cell.Left + inset, cell.Top, Math.Max(4, cell.Width - inset * 2), cell.Height);
                    TextRenderer.DrawText(e.Graphics, rich.BadgeText, Theme.Ui(8.5F, FontStyle.Bold), hcRect, fore,
                        TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    return;
                }
                DrawBadge(e.Graphics, cell, rich);
                return;
            }
        }

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        flags |= align switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left
        };

        var textRect = new Rectangle(cell.Left + inset, cell.Top, Math.Max(4, cell.Width - inset * 2), cell.Height);
        TextRenderer.DrawText(e.Graphics, sub.Text, Font, textRect, fore, flags);
    }

    private static void DrawRowGlyph(Graphics g, Rectangle cell, UiRowItem row, bool highContrast)
    {
        int tile = Math.Max(16, UiScale.Px(22));
        int x = cell.Left + UiScale.Px(10);
        int y = cell.Top + Math.Max(0, (cell.Height - tile) / 2);
        var tileRect = new Rectangle(x, y, tile, tile);

        if (highContrast)
        {
            UiDraw.Icon(g, row.Glyph switch
            {
                UiRowGlyph.Vault => UiIconKind.Vault,
                UiRowGlyph.Key => UiIconKind.Key,
                _ => UiIconKind.Shield
            }, new RectangleF(x + 2, y + 2, tile - 4, tile - 4), SystemColors.WindowText);
            return;
        }

        var oldMode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.RoundRect(tileRect, Math.Max(3f, tile * 0.28f)))
        {
            using var fill = new SolidBrush(row.GlyphSoft);
            g.FillPath(fill, path);
        }
        g.SmoothingMode = oldMode;

        float pad = tile * 0.23f;
        UiDraw.Icon(g, row.Glyph switch
        {
            UiRowGlyph.Vault => UiIconKind.Vault,
            UiRowGlyph.Key => UiIconKind.Key,
            _ => UiIconKind.Shield
        }, new RectangleF(x + pad, y + pad, tile - pad * 2, tile - pad * 2), row.GlyphTone);
    }

    private static void DrawBadge(Graphics g, Rectangle cell, UiRowItem row)
    {
        var font = Theme.Ui(8.5F, FontStyle.Bold);
        Size textSize = TextRenderer.MeasureText(row.BadgeText, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPrefix);
        int height = Math.Min(Math.Max(UiScale.Px(22), textSize.Height + 2), Math.Max(12, cell.Height - 4));
        int width = Math.Min(cell.Width - UiScale.Px(16), textSize.Width + UiScale.Px(16));
        if (width < 12) return;
        int x = cell.Left + UiScale.Px(10);
        int y = cell.Top + Math.Max(0, (cell.Height - height) / 2);
        var pill = new Rectangle(x, y, width, height);

        var oldMode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = Theme.RoundRect(pill, height / 2f))
        {
            using var fill = new SolidBrush(row.BadgeBack);
            g.FillPath(fill, path);
            if (row.BadgeBorder.A > 0)
            {
                using var pen = new Pen(row.BadgeBorder);
                g.DrawPath(pen, path);
            }
        }
        g.SmoothingMode = oldMode;

        var rect = new Rectangle(pill.Left, pill.Top, pill.Width, pill.Height);
        TextRenderer.DrawText(g, row.BadgeText, font, rect, row.BadgeFore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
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