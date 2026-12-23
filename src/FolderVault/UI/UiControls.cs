using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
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
    Close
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
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        float s = Math.Min(Width, Height);
        if (s < 4) return;
        float inset = Math.Max(1f, s * 0.06f);
        float stroke = Math.Max(1.2f, s * 0.095f);

        using var pen = new Pen(_iconColor, stroke)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };

        switch (_kind)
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
            default:
            {
                float a = inset + s * 0.18f, b = s - inset - s * 0.18f;
                g.DrawLine(pen, a, a, b, b);
                g.DrawLine(pen, a, b, b, a);
                break;
            }
        }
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