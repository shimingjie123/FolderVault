using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>按钮语义类型。</summary>
internal enum UiButtonKind
{
    /// <summary>主操作：品牌色实心。</summary>
    Primary,
    /// <summary>次级操作：白底描边。</summary>
    Secondary,
    /// <summary>危险操作：白底红色描边，悬停淡红。</summary>
    Danger,
    /// <summary>弱操作：无底无框，悬停浅灰底。</summary>
    Subtle
}

/// <summary>
/// 统一按钮：自绘圆角与状态（默认 / 悬停 / 按下 / 禁用 / 键盘焦点）。
/// 仍是标准 <see cref="Button"/>，保留 DialogResult、AcceptButton、键盘 Enter/Space 触发与无障碍语义。
/// </summary>
internal sealed class UiButton : Button
{
    private UiButtonKind _kind = UiButtonKind.Secondary;
    private bool _hover;
    private bool _pressed;

    public UiButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Color.Transparent;
        FlatAppearance.MouseDownBackColor = Color.Transparent;
        UseVisualStyleBackColor = false;
        BackColor = Color.Transparent;
        ForeColor = Theme.Text;
        Font = Theme.Ui(9F);
        Cursor = Cursors.Hand;
        MinimumSize = new Size(84, 34);
        Padding = new Padding(14, 0, 14, 0);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        TabStop = true;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public UiButtonKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // 默认按钮背景直接铺父容器底色，圆角外不会出现白块
        pevent.Graphics.Clear(Theme.ResolveBackColor(Parent));
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public override Size GetPreferredSize(Size proposedSize)
    {
        string probe = string.IsNullOrEmpty(Text) ? " " : Text;
        Size measured = TextRenderer.MeasureText(probe, Font, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int w = measured.Width + Padding.Horizontal + 4;
        int h = Math.Max(measured.Height + 14, 34);
        if (MinimumSize.Width > 0) w = Math.Max(w, MinimumSize.Width);
        if (MinimumSize.Height > 0) h = Math.Max(h, MinimumSize.Height);
        return new Size(w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Color fill, border, fore;
        ResolveColors(out fill, out border, out fore);

        var bounds = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        float radius = Math.Min(UiScale.Px(Theme.RadiusMd), Math.Max(3f, Height * 0.24f));

        using (var path = Theme.RoundRect(bounds, radius))
        using (var brush = new SolidBrush(fill))
        {
            g.FillPath(brush, path);
            if (border != fill && border.A > 0)
            {
                using var pen = new Pen(border, 1f);
                g.DrawPath(pen, path);
            }
            if (Focused && ShowFocusCues)
            {
                var ring = Rectangle.Inflate(bounds, -2, -2);
                if (ring.Width > 3 && ring.Height > 3)
                {
                    using var focusPath = Theme.RoundRect(ring, Math.Max(2f, radius - 2f));
                    using var focusPen = new Pen(_kind == UiButtonKind.Primary ? Color.White : Theme.FocusRing, 2f);
                    g.DrawPath(focusPen, focusPath);
                }
            }
        }

        var textRect = new Rectangle(Padding.Left, 0, Math.Max(1, Width - Padding.Horizontal), Height);
        TextRenderer.DrawText(g, Text, Font, textRect, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    private void ResolveColors(out Color fill, out Color border, out Color fore)
    {
        if (!Enabled)
        {
            fill = _kind switch
            {
                UiButtonKind.Primary => Color.FromArgb(228, 232, 238),
                UiButtonKind.Subtle => Color.Transparent,
                _ => Theme.SurfaceAlt
            };
            border = _kind is UiButtonKind.Primary or UiButtonKind.Subtle ? fill : Theme.Border;
            fore = Theme.TextDisabled;
            return;
        }

        switch (_kind)
        {
            case UiButtonKind.Primary:
                fill = _pressed ? Theme.AccentPressed : _hover ? Theme.AccentHover : Theme.Accent;
                border = fill;
                fore = Color.White;
                break;
            case UiButtonKind.Danger:
                fill = _pressed ? Color.FromArgb(247, 220, 220) : _hover ? Theme.DangerSoft : Theme.Surface;
                border = _pressed || _hover ? Theme.DangerBorder : Color.FromArgb(232, 213, 213);
                fore = _pressed ? Theme.DangerPressed : _hover ? Theme.DangerHover : Theme.Danger;
                break;
            case UiButtonKind.Subtle:
                fill = _pressed ? Theme.SurfacePressed : _hover ? Theme.SurfaceHover : Color.Transparent;
                border = Color.Transparent;
                fore = _hover ? Theme.Text : Theme.TextSecondary;
                break;
            default:
                fill = _pressed ? Theme.SurfacePressed : _hover ? Theme.SurfaceHover : Theme.Surface;
                border = _hover || _pressed ? Theme.BorderStrong : Theme.Border;
                fore = Theme.Text;
                break;
        }
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left) { _pressed = true; Invalidate(); }
        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        if (_pressed) { _pressed = false; Invalidate(); }
        base.OnMouseUp(mevent);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        _hover = false;
        _pressed = false;
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnLostFocus(e);
    }
}

/// <summary>
/// 统一输入框：外层负责圆角边框与焦点高亮，内部仍是标准 <see cref="TextBox"/>。
/// 转发常用的文本属性与事件，调用方可以像 TextBox 一样使用。
/// 单行默认高 32（设计像素），多行用于只读详情区。
/// </summary>
internal sealed class UiTextBox : UserControl
{
    private readonly TextBox _inner = new();
    private bool _focused;
    private bool _hover;
    private int _insetLeft = 10;
    private int _insetRight = 10;

    public UiTextBox() : this(false) { }

    public UiTextBox(bool multiline)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        Padding = new Padding(1);
        Margin = new Padding(0);
        Font = Theme.Ui(9F);
        Height = multiline ? 120 : 32;

        _inner.BorderStyle = BorderStyle.None;
        _inner.Font = Font;
        _inner.TabStop = true;
        _inner.Multiline = multiline;
        if (multiline) _inner.ScrollBars = ScrollBars.Vertical;
        _inner.TextChanged += (_, _) => OnTextChanged(EventArgs.Empty);
        _inner.GotFocus += (_, _) =>
        {
            _focused = true;
            Invalidate();
            OnEnter(EventArgs.Empty);
        };
        _inner.LostFocus += (_, _) =>
        {
            _focused = false;
            Invalidate();
            OnLeave(EventArgs.Empty);
        };
        _inner.KeyDown += (_, e) => OnKeyDown(e);
        _inner.KeyUp += (_, e) => OnKeyUp(e);
        _inner.KeyPress += (_, e) => OnKeyPress(e);
        _inner.DoubleClick += (_, _) => OnDoubleClick(EventArgs.Empty);
        _inner.MouseEnter += (_, _) => { _hover = true; Invalidate(); };
        _inner.MouseLeave += (_, _) => { _hover = false; Invalidate(); };
        Controls.Add(_inner);
        Click += (_, _) => _inner.Focus();
        UpdateInnerColors();
    }

    /// <summary>内部原生输入框（仅确有特殊需求时使用）。</summary>
    public TextBox Inner => _inner;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [AllowNull]
    public override string Text
    {
        get => _inner.Text;
        set => _inner.Text = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string PlaceholderText
    {
        get => _inner.PlaceholderText;
        set => _inner.PlaceholderText = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int MaxLength
    {
        get => _inner.MaxLength;
        set => _inner.MaxLength = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseSystemPasswordChar
    {
        get => _inner.UseSystemPasswordChar;
        set => _inner.UseSystemPasswordChar = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ReadOnly
    {
        get => _inner.ReadOnly;
        set
        {
            _inner.ReadOnly = value;
            UpdateInnerColors();
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Multiline
    {
        get => _inner.Multiline;
        set
        {
            _inner.Multiline = value;
            LayoutInner();
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ScrollBars ScrollBars
    {
        get => _inner.ScrollBars;
        set => _inner.ScrollBars = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HorizontalAlignment TextAlign
    {
        get => _inner.TextAlign;
        set => _inner.TextAlign = value;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public new ImeMode ImeMode
    {
        get => _inner.ImeMode;
        set => _inner.ImeMode = value;
    }

    public int TextLength => _inner.TextLength;

    /// <summary>文字左侧留白（设计像素）。用于在框内放放大镜、前缀图标等装饰。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int InsetLeft
    {
        get => _insetLeft;
        set { _insetLeft = Math.Max(0, value); LayoutInner(); Invalidate(); }
    }

    /// <summary>文字右侧留白（设计像素）。用于在框内放清除按钮等。</summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int InsetRight
    {
        get => _insetRight;
        set { _insetRight = Math.Max(0, value); LayoutInner(); Invalidate(); }
    }

    public void SelectAll() => _inner.SelectAll();

    public new bool Focus() => _inner.Focus();

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    [AllowNull]
    public override Font Font
    {
        get => base.Font;
        set
        {
            base.Font = value;
            _inner.Font = value;
            LayoutInner();
        }
    }

    private void LayoutInner()
    {
        if (_inner == null) return;
        int padL = UiScale.Px(_insetLeft);
        int padR = UiScale.Px(_insetRight);
        if (_inner.Multiline)
        {
            int pad = UiScale.Px(8);
            _inner.Location = new Point(pad, pad - 1);
            _inner.Size = new Size(Math.Max(10, Width - pad * 2), Math.Max(10, Height - pad * 2 + 1));
        }
        else
        {
            int h = _inner.PreferredHeight;
            int y = Math.Max(1, (Height - h) / 2);
            _inner.SetBounds(padL, y, Math.Max(10, Width - padL - padR), h);
        }
    }

    private void UpdateInnerColors()
    {
        bool muted = ReadOnly || !Enabled;
        _inner.BackColor = muted ? Theme.SurfaceAlt : Theme.Surface;
        _inner.ForeColor = !Enabled ? Theme.TextDisabled : ReadOnly ? Theme.TextSecondary : Theme.Text;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        LayoutInner();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutInner();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        UpdateInnerColors();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.ResolveBackColor(Parent));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float radius = UiScale.Px(Theme.RadiusMd);
        var bounds = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        Color fill = ReadOnly || !Enabled ? Theme.SurfaceAlt : Theme.Surface;
        Color border = !Enabled ? Theme.Border
            : _focused ? Theme.Accent
            : _hover ? Theme.BorderStrong
            : Theme.Border;

        using var path = Theme.RoundRect(bounds, radius);
        using (var brush = new SolidBrush(fill))
            g.FillPath(brush, path);

        if (_focused)
        {
            var innerRect = Rectangle.Inflate(bounds, -1, -1);
            using var focusPath = Theme.RoundRect(innerRect, Math.Max(2f, radius - 1f));
            using var pen = new Pen(border, 2f);
            g.DrawPath(pen, focusPath);
        }
        else
        {
            using var pen = new Pen(border, 1f);
            g.DrawPath(pen, path);
        }
    }
}

/// <summary>线框图标类型。</summary>
internal enum UiIconKind
{
    /// <summary>搜索（放大镜）。</summary>
    Search,
    /// <summary>保险箱（圆角箱体 + 转盘）。</summary>
    Vault,
    /// <summary>关闭 / 清空（叉）。</summary>
    Close,
    /// <summary>钥匙（原地密码保护）。</summary>
    Key,
    /// <summary>盾牌 + 勾（防误删锁定）。</summary>
    Shield,
    /// <summary>叠层（全部项目）。</summary>
    Layers
}

/// <summary>自绘图形工具箱：图标 / 胶囊徽标，供 UiIcon、列表行、总览卡片共用。</summary>
internal static class UiDraw
{
    public static void Icon(Graphics g, UiIconKind kind, RectangleF rect, Color color, float? strokeOverride = null)
    {
        float s = Math.Min(rect.Width, rect.Height);
        if (s < 4) return;
        float ox = rect.X + (rect.Width - s) / 2f;
        float oy = rect.Y + (rect.Height - s) / 2f;
        float inset = Math.Max(1f, s * 0.06f);
        float stroke = strokeOverride ?? Math.Max(1.2f, s * 0.095f);

        var oldMode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var state = g.Save();
        g.TranslateTransform(ox, oy);
        try
        {
            using var pen = new Pen(color, stroke)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            switch (kind)
            {
                case UiIconKind.Search:
                {
                    float r = s * 0.30f;
                    float cx = inset + r, cy = inset + r;
                    g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                    float dx = (float)(r * 0.72);
                    g.DrawLine(pen, cx + dx, cy + dx, s - inset, s - inset);
                    break;
                }
                case UiIconKind.Vault:
                {
                    var body = new RectangleF(inset, inset + s * 0.08f, s - inset * 2, s - inset * 2 - s * 0.16f);
                    using (var path = Theme.RoundRect(Rectangle.Round(body), Math.Max(2f, s * 0.14f)))
                        g.DrawPath(pen, path);
                    float r = s * 0.17f;
                    float cx = body.Left + body.Width / 2f, cy = body.Top + body.Height / 2f;
                    g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                    g.DrawLine(pen, cx + r, cy, cx + r * 2.1f, cy);
                    break;
                }
                case UiIconKind.Key:
                {
                    float r = s * 0.19f;
                    float cx = s * 0.34f, cy = s * 0.34f;
                    g.DrawEllipse(pen, cx - r, cy - r, r * 2, r * 2);
                    g.DrawLine(pen, s * 0.48f, s * 0.48f, s * 0.86f, s * 0.86f);
                    g.DrawLine(pen, s * 0.74f, s * 0.74f, s * 0.63f, s * 0.85f);
                    g.DrawLine(pen, s * 0.82f, s * 0.60f, s * 0.71f, s * 0.71f);
                    break;
                }
                case UiIconKind.Shield:
                {
                    using var path = new GraphicsPath();
                    path.AddLine(s * 0.50f, s * 0.10f, s * 0.84f, s * 0.23f);
                    path.AddLine(s * 0.84f, s * 0.23f, s * 0.84f, s * 0.50f);
                    path.AddBezier(s * 0.84f, s * 0.50f, s * 0.84f, s * 0.72f, s * 0.68f, s * 0.86f, s * 0.50f, s * 0.92f);
                    path.AddBezier(s * 0.50f, s * 0.92f, s * 0.32f, s * 0.86f, s * 0.16f, s * 0.72f, s * 0.16f, s * 0.50f);
                    path.AddLine(s * 0.16f, s * 0.50f, s * 0.16f, s * 0.23f);
                    path.CloseFigure();
                    g.DrawPath(pen, path);
                    g.DrawLines(pen, new[]
                    {
                        new PointF(s * 0.35f, s * 0.50f),
                        new PointF(s * 0.46f, s * 0.61f),
                        new PointF(s * 0.66f, s * 0.38f)
                    });
                    break;
                }
                case UiIconKind.Layers:
                {
                    var diamond = new[]
                    {
                        new PointF(s * 0.50f, s * 0.12f), new PointF(s * 0.88f, s * 0.32f),
                        new PointF(s * 0.50f, s * 0.52f), new PointF(s * 0.12f, s * 0.32f)
                    };
                    g.DrawPolygon(pen, diamond);
                    g.DrawLines(pen, new[]
                    {
                        new PointF(s * 0.12f, s * 0.50f), new PointF(s * 0.50f, s * 0.70f), new PointF(s * 0.88f, s * 0.50f)
                    });
                    g.DrawLines(pen, new[]
                    {
                        new PointF(s * 0.12f, s * 0.68f), new PointF(s * 0.50f, s * 0.88f), new PointF(s * 0.88f, s * 0.68f)
                    });
                    break;
                }
                default:
                {
                    float a = inset + s * 0.18f, b = s - inset - s * 0.18f;
                    g.DrawLine(pen, a, a, b, b);
                    g.DrawLine(pen, a, b, b, a);
                    break;
                }
            }
        }
        finally
        {
            g.Restore(state);
            g.SmoothingMode = oldMode;
        }
    }
}

/// <summary>
/// 极简线框图标：不引入图标字体或图片资源，按控件尺寸用 GDI+ 描线，
/// 高 DPI 下依然清晰，颜色跟随主题。
/// </summary>
internal sealed class UiIcon : Control
{
    private UiIconKind _kind = UiIconKind.Search;
    private Color _iconColor = Theme.TextMuted;

    public UiIcon()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        Size = new Size(16, 16);
        AccessibleRole = AccessibleRole.Graphic;
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public UiIconKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color IconColor
    {
        get => _iconColor;
        set { _iconColor = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.ResolveBackColor(Parent));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        UiDraw.Icon(e.Graphics, _kind, new RectangleF(0, 0, Width, Height), _iconColor);
    }
}

/// <summary>
/// 主界面顶部「保护方式总览」卡片：图标 + 数量 + 名称 + 一句说明，可点击筛选列表。
/// </summary>
internal sealed class UiStatCard : Control
{
    private string _title = "";
    private string _caption = "";
    private int _count;
    private UiIconKind _iconKind = UiIconKind.Vault;
    private Color _tone = Theme.Accent;
    private Color _toneSoft = Theme.AccentSoft;
    private Color _toneBorder = Theme.AccentBorder;
    private bool _active;
    private bool _hover;

    public UiStatCard()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;
        TabStop = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.PushButton;
        Size = new Size(220, 80);
    }

    public event EventHandler? Activated;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Title { get => _title; set { _title = value ?? ""; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Caption { get => _caption; set { _caption = value ?? ""; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Count
    {
        get => _count;
        set { if (_count == value) return; _count = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public UiIconKind IconKind { get => _iconKind; set { _iconKind = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color Tone { get => _tone; set { _tone = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ToneSoft { get => _toneSoft; set { _toneSoft = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ToneBorder { get => _toneBorder; set { _toneBorder = value; Invalidate(); } }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Active
    {
        get => _active;
        set { if (_active == value) return; _active = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.ResolveBackColor(Parent));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var bounds = new Rectangle(0, 1, Math.Max(4, Width - 1), Math.Max(4, Height - 3));
        float radius = UiScale.Px(10);
        using var path = Theme.RoundRect(bounds, radius);

        Color fill = _active ? _toneSoft : _hover ? Color.FromArgb(250, 251, 253) : Theme.Surface;
        Color border = _active ? _tone : _hover ? Theme.BorderStrong : Theme.CardBorder;
        using (var brush = new SolidBrush(fill))
            g.FillPath(brush, path);
        using (var pen = new Pen(border, _active ? 1.6f : 1f))
            g.DrawPath(pen, path);

        // 左侧图标底块
        int tile = UiScale.Px(40);
        int tileX = UiScale.Px(14);
        int tileY = bounds.Top + (bounds.Height - tile) / 2;
        var tileRect = new Rectangle(tileX, tileY, tile, tile);
        using (var tilePath = Theme.RoundRect(tileRect, UiScale.Px(10)))
        using (var tileBrush = new SolidBrush(_active ? Theme.Surface : _toneSoft))
            g.FillPath(tileBrush, tilePath);
        float iconPad = tile * 0.25f;
        UiDraw.Icon(g, _iconKind, new RectangleF(tileX + iconPad, tileY + iconPad, tile - iconPad * 2, tile - iconPad * 2), _tone);

        // 右侧：大数字 + 标题 + 说明
        int textX = tileRect.Right + UiScale.Px(12);
        int textRight = Width - UiScale.Px(14);
        int textW = Math.Max(10, textRight - textX);
        var countFont = Theme.Ui(16.5F, FontStyle.Bold);
        var titleFont = Theme.Ui(10F, FontStyle.Bold);
        var captionFont = Theme.Caption;

        string countText = _count.ToString(CultureInfo.InvariantCulture);
        Size countSize = TextRenderer.MeasureText(countText, countFont, new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        int titleH = TextRenderer.MeasureText(_title.Length > 0 ? _title : "项", titleFont,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
        int captionH = TextRenderer.MeasureText(_caption.Length > 0 ? _caption : "项", captionFont,
            new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Height;
        int lineH = Math.Max(countSize.Height, titleH);
        int blockH = lineH + UiScale.Px(3) + captionH;
        int top = bounds.Top + Math.Max(0, (bounds.Height - blockH) / 2);

        TextRenderer.DrawText(g, countText, countFont, new Rectangle(textX, top, countSize.Width + 4, lineH),
            _tone, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        int titleX = textX + countSize.Width + UiScale.Px(7);
        int titleMaxW = Math.Max(10, textRight - titleX - (_active ? UiScale.Px(16) : 0));
        TextRenderer.DrawText(g, _title, titleFont,
            new Rectangle(titleX, top + (lineH - titleH) / 2, titleMaxW, titleH),
            Theme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        TextRenderer.DrawText(g, _caption, captionFont,
            new Rectangle(textX, top + lineH + UiScale.Px(3), textW, captionH),
            Theme.TextSecondary, TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                                 TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

        // 选中角标：右上角小圆勾
        if (_active)
        {
            int r = UiScale.Px(6);
            var circle = new Rectangle(bounds.Right - r * 2 - UiScale.Px(10), bounds.Top + UiScale.Px(9), r * 2, r * 2);
            using (var dot = new SolidBrush(_tone))
                g.FillEllipse(dot, circle);
            using var checkPen = new Pen(Color.White, Math.Max(1.4f, r * 0.34f))
            {
                StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round
            };
            g.DrawLines(checkPen, new[]
            {
                new PointF(circle.Left + circle.Width * 0.26f, circle.Top + circle.Height * 0.52f),
                new PointF(circle.Left + circle.Width * 0.44f, circle.Top + circle.Height * 0.70f),
                new PointF(circle.Left + circle.Width * 0.76f, circle.Top + circle.Height * 0.34f)
            });
        }

        if (Focused && ShowFocusCues)
        {
            var ring = Rectangle.Inflate(bounds, -3, -3);
            using var ringPath = Theme.RoundRect(ring, Math.Max(2f, radius - 3f));
            using var ringPen = new Pen(Theme.Accent, 2f);
            g.DrawPath(ringPen, ringPath);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        Activated?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter)
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}

/// <summary>小号圆角状态胶囊（顶栏「● 已解锁」等）。</summary>
internal sealed class UiChip : Control
{
    private Color _fillColor = Theme.SuccessSoft;
    private Color _borderColor = Color.FromArgb(190, 229, 208);
    private Color _textColor = Theme.SuccessText;
    private Color? _dotColor = Theme.Success;

    public UiChip()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        Font = Theme.Ui(8.5F, FontStyle.Bold);
        Size = new Size(78, 26);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get => _fillColor; set { _fillColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get => _borderColor; set { _borderColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TextForeColor { get => _textColor; set { _textColor = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? DotColor { get => _dotColor; set { _dotColor = value; Invalidate(); } }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        pevent.Graphics.Clear(Theme.ResolveBackColor(Parent));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        using var path = Theme.RoundRect(bounds, Math.Max(2f, bounds.Height / 2f));
        using (var fill = new SolidBrush(_fillColor))
            g.FillPath(fill, path);
        using (var pen = new Pen(_borderColor, 1f))
            g.DrawPath(pen, path);

        var textRect = new Rectangle(0, 0, Width, Height);
        int dotSpace = _dotColor.HasValue ? UiScale.Px(13) : 0;
        if (_dotColor.HasValue)
        {
            int d = UiScale.Px(6);
            int cy = Height / 2 - d / 2;
            Size textSize = TextRenderer.MeasureText(Text, Font, new Size(int.MaxValue, int.MaxValue),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            int contentW = d + UiScale.Px(5) + textSize.Width;
            int startX = Math.Max(UiScale.Px(8), (Width - contentW) / 2);
            using var dot = new SolidBrush(_dotColor.Value);
            g.FillEllipse(dot, startX, cy, d, d);
            var tr = new Rectangle(startX + d + UiScale.Px(5), 0, Math.Max(4, Width - startX - d - 4), Height);
            TextRenderer.DrawText(g, Text, Font, tr, _textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            return;
        }
        TextRenderer.DrawText(g, Text, Font, textRect, _textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
            TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }
}

/// <summary>
/// 统一卡片容器：白底、1px 细边框、圆角。子控件用 Padding 留出内边距。
/// </summary>
internal sealed class UiCard : Panel
{
    private int _cornerRadius = Theme.RadiusLg;
    private Color _fillColor = Theme.Surface;
    private Color _borderColor = Theme.Border;

    public UiCard()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Surface;
        Padding = new Padding(Theme.SpaceLg);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int CornerRadius
    {
        get => _cornerRadius;
        set { _cornerRadius = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor
    {
        get => _fillColor;
        set { _fillColor = value; BackColor = value; Invalidate(); }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor
    {
        get => _borderColor;
        set { _borderColor = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.ResolveBackColor(Parent));
        using var brush = new SolidBrush(_fillColor);
        var bounds = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        using var path = Theme.RoundRect(bounds, UiScale.Px(_cornerRadius));
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.FillPath(brush, path);
        using var pen = new Pen(_borderColor, 1f);
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>
/// 自绘进度条：圆角底槽 + 品牌色填充；支持确定进度与不确定（来回滑动）两种状态。
/// 不依赖原生 ProgressBar 的可视样式，高 DPI 下也不会只画空槽。
/// </summary>
internal sealed class UiProgressBar : Control
{
    private int _maximum = 1000;
    private int _value;
    private bool _indeterminate;
    private int _offset;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };

    public UiProgressBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 10;
        TabStop = false;
        AccessibleRole = AccessibleRole.ProgressBar;
        _timer.Tick += (_, _) =>
        {
            _offset = (_offset + 4) % 100;
            Invalidate();
        };
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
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

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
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

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Indeterminate
    {
        get => _indeterminate;
        set
        {
            _indeterminate = value;
            SyncTimer();
            Invalidate();
        }
    }

    private void SyncTimer()
    {
        if (_indeterminate && IsHandleCreated && Visible) _timer.Start();
        else _timer.Stop();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SyncTimer();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        SyncTimer();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new SolidBrush(Theme.ResolveBackColor(Parent)))
            g.FillRectangle(bg, ClientRectangle);

        var bounds = new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, Height - 1));
        float radius = Math.Max(2f, bounds.Height / 2f);
        using var trackPath = Theme.RoundRect(bounds, radius);
        using (var track = new SolidBrush(Theme.Border))
            g.FillPath(track, trackPath);

        int filled;
        if (_indeterminate)
        {
            int pillW = Math.Max(bounds.Height * 2, bounds.Width / 4);
            int travel = Math.Max(1, bounds.Width - pillW);
            int x = (int)(travel * (_offset / 100.0));
            filled = x + pillW;
        }
        else
        {
            filled = (int)Math.Round(bounds.Width * ((double)_value / _maximum));
        }

        if (filled <= 0) return;
        int drawW = Math.Min(bounds.Width, Math.Max(bounds.Height, filled));
        var part = new Rectangle(0, 0, drawW, bounds.Height + 1);
        using var partPath = Theme.RoundRect(part, radius);
        using var fill = new SolidBrush(Theme.Accent);
        g.FillPath(fill, partPath);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}