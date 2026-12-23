using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// 全局设计令牌（颜色 / 字体 / 间距 / 圆角 / 边框）。
/// 所有窗体与自绘控件只从这里取样式，避免各页面各写一套颜色和字号。
/// </summary>
internal static class Theme
{
    public const string FontFamily = "Microsoft YaHei UI";
    public const string MonoFamily = "Consolas";

    // ---------- 间距（96 DPI 设计像素；需要手动缩放的窗体再经 UiScale.Px 换算） ----------
    public const int SpaceXs = 4;
    public const int SpaceSm = 8;
    public const int SpaceMd = 12;
    public const int SpaceLg = 16;
    public const int SpaceXl = 24;
    public const int SpaceXxl = 32;

    // ---------- 圆角 ----------
    public const int RadiusSm = 4;
    public const int RadiusMd = 6;
    public const int RadiusLg = 8;

    // ---------- 中性色 ----------
    /// <summary>窗口背景。</summary>
    public static readonly Color Bg = Color.FromArgb(255, 255, 255);
    /// <summary>卡片、输入框、列表的底。</summary>
    public static readonly Color Surface = Color.FromArgb(255, 255, 255);
    /// <summary>次级区域（工具栏、状态栏、只读文本框、摘要栏）。</summary>
    public static readonly Color SurfaceAlt = Color.FromArgb(247, 248, 250);
    /// <summary>主窗口内容画布（卡片浮在浅灰蓝底上，和纯白对话框区分开）。</summary>
    public static readonly Color Canvas = Color.FromArgb(243, 246, 250);
    /// <summary>卡片默认描边（比普通分隔线略深一点，浅底上更立体）。</summary>
    public static readonly Color CardBorder = Color.FromArgb(226, 231, 239);
    /// <summary>悬停底。</summary>
    public static readonly Color SurfaceHover = Color.FromArgb(240, 242, 246);
    /// <summary>按下底。</summary>
    public static readonly Color SurfacePressed = Color.FromArgb(230, 234, 240);
    public static readonly Color Border = Color.FromArgb(226, 229, 234);
    public static readonly Color BorderStrong = Color.FromArgb(203, 209, 218);

    // ---------- 文字 ----------
    public static readonly Color Text = Color.FromArgb(27, 31, 36);
    public static readonly Color TextSecondary = Color.FromArgb(82, 91, 102);
    public static readonly Color TextMuted = Color.FromArgb(125, 135, 147);
    public static readonly Color TextDisabled = Color.FromArgb(169, 176, 185);

    // ---------- 品牌主色（克制的沉稳蓝） ----------
    public static readonly Color Accent = Color.FromArgb(37, 99, 235);
    public static readonly Color AccentHover = Color.FromArgb(32, 86, 208);
    public static readonly Color AccentPressed = Color.FromArgb(26, 71, 173);
    public static readonly Color AccentSoft = Color.FromArgb(236, 243, 254);
    public static readonly Color AccentBorder = Color.FromArgb(187, 211, 250);
    public static readonly Color FocusRing = Color.FromArgb(143, 180, 248);

    // ---------- 语义色 ----------
    public static readonly Color Danger = Color.FromArgb(194, 58, 58);
    public static readonly Color DangerHover = Color.FromArgb(166, 47, 47);
    public static readonly Color DangerPressed = Color.FromArgb(138, 36, 36);
    public static readonly Color DangerSoft = Color.FromArgb(252, 239, 239);
    public static readonly Color DangerBorder = Color.FromArgb(236, 196, 196);

    public static readonly Color Success = Color.FromArgb(30, 127, 79);
    public static readonly Color SuccessSoft = Color.FromArgb(233, 246, 239);
    public static readonly Color SuccessText = Color.FromArgb(28, 107, 69);

    public static readonly Color Warning = Color.FromArgb(154, 102, 0);
    public static readonly Color WarningSoft = Color.FromArgb(255, 246, 229);

    public static readonly Color Selection = Color.FromArgb(232, 240, 254);
    public static readonly Color RowMissing = Color.FromArgb(194, 58, 58);
    /// <summary>列表隔行底色（极浅，只用来帮眼睛横向对齐）。</summary>
    public static readonly Color RowAlt = Color.FromArgb(250, 251, 252);
    /// <summary>列表行之间的细分隔线。</summary>
    public static readonly Color RowLine = Color.FromArgb(241, 243, 246);

    // ---------- 保护方式语义色（主界面徽标 / 总览卡片 / 行图标共用） ----------
    /// <summary>隐藏到保险箱：蓝。</summary>
    public static readonly Color HiddenTone = Color.FromArgb(29, 78, 216);
    public static readonly Color HiddenSoft = Color.FromArgb(234, 242, 255);
    public static readonly Color HiddenBorder = Color.FromArgb(198, 218, 255);
    /// <summary>原地密码保护（.fvlock）：紫。</summary>
    public static readonly Color ProtectedTone = Color.FromArgb(109, 40, 217);
    public static readonly Color ProtectedSoft = Color.FromArgb(243, 237, 255);
    public static readonly Color ProtectedBorder = Color.FromArgb(220, 204, 255);
    /// <summary>防误删锁定：青绿。</summary>
    public static readonly Color LockedTone = Color.FromArgb(15, 118, 110);
    public static readonly Color LockedSoft = Color.FromArgb(228, 246, 242);
    public static readonly Color LockedBorder = Color.FromArgb(181, 228, 216);
    /// <summary>「全部」总览卡片：中性石青。</summary>
    public static readonly Color NeutralTone = Color.FromArgb(71, 85, 105);
    public static readonly Color NeutralSoft = Color.FromArgb(238, 242, 247);
    public static readonly Color NeutralBorder = Color.FromArgb(203, 213, 225);

    // ---------- 字体 ----------
    private static readonly Dictionary<(string Family, float Size, FontStyle Style), Font> FontPool = new();

    private static Font GetFont(string family, float size, FontStyle style)
    {
        var key = (family, size, style);
        if (!FontPool.TryGetValue(key, out var font))
        {
            font = new Font(family, size, style);
            FontPool[key] = font;
        }
        return font;
    }

    public static Font Ui(float size = 9F, FontStyle style = FontStyle.Regular) => GetFont(FontFamily, size, style);
    public static Font Mono(float size = 10F, FontStyle style = FontStyle.Regular) => GetFont(MonoFamily, size, style);

    /// <summary>页面主标题（15pt 粗体）。</summary>
    public static Font Title => Ui(15F, FontStyle.Bold);
    /// <summary>区块标题（10.5pt 粗体）。</summary>
    public static Font Heading => Ui(10.5F, FontStyle.Bold);
    /// <summary>正文（9.5pt）。</summary>
    public static Font Body => Ui(9.5F);
    /// <summary>辅助说明（8.5pt）。</summary>
    public static Font Caption => Ui(8.5F);

    /// <summary>按当前 DPI 换算设计像素；供不走 UiScale.Apply 的窗体使用。</summary>
    public static int Px(int designPixels) => UiScale.Px(designPixels);

    /// <summary>把统一外观应用到窗体（背景、文字、基础字体、菜单/状态栏渲染器）。</summary>
    public static void ApplyForm(Form form)
    {
        InstallRenderer();
        form.BackColor = Bg;
        form.ForeColor = Text;
        form.Font = Ui(9F);
    }

    /// <summary>只装渲染器（不覆盖窗体已有字号的自绘窗体用）。</summary>
    public static void InstallRenderer()
    {
        if (ToolStripManager.Renderer is not ThemeRenderer)
            ToolStripManager.Renderer = new ThemeRenderer();
    }

    /// <summary>批量给已有列表套用统一外观：统一底色、正文色，并用 1px 透明图撑出行高。</summary>
    public static void StyleList(ListView list, int rowHeight = 28)
    {
        // 对话框里的列表用系统细边框（浅灰，接近 Border 令牌）；主界面会把它放进自绘宿主里再改成 None。
        list.BorderStyle = BorderStyle.FixedSingle;
        list.BackColor = Surface;
        list.ForeColor = Text;
        list.Font = Ui(9F);
        list.GridLines = false;
        list.HideSelection = false;
        if (list.SmallImageList == null)
            list.SmallImageList = CreateRowSpacer(rowHeight);
    }

    private static ImageList CreateRowSpacer(int designHeight)
    {
        var images = new ImageList { ImageSize = new Size(1, Math.Max(1, UiScale.Px(designHeight))) };
        var bmp = new Bitmap(1, Math.Max(1, UiScale.Px(designHeight)));
        images.Images.Add(bmp);
        return images;
    }

    /// <summary>
    /// 找到一个真正不透明的底色：自绘控件铺底时用它。
    /// 直接读 <c>Parent.BackColor</c> 在父级是 Transparent 时会拿到 A=0，GDI 清屏后就变成黑块。
    /// </summary>
    public static Color ResolveBackColor(Control? control)
    {
        for (var cur = control; cur != null; cur = cur.Parent)
        {
            Color back = cur.BackColor;
            if (back.A == 255) return back;
        }
        return Bg;
    }

    /// <summary>生成圆角矩形路径。</summary>
    public static GraphicsPath RoundRect(Rectangle bounds, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Max(1f, Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height)));
        if (bounds.Width <= d || bounds.Height <= d)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>统一样式按钮。</summary>
    public static UiButton Button(string text, UiButtonKind kind = UiButtonKind.Secondary, bool autoSize = true)
    {
        var b = new UiButton { Text = text, Kind = kind, AutoSize = autoSize };
        if (!autoSize)
        {
            b.AutoSize = false;
            b.Size = new Size(UiScale.Px(88), UiScale.Px(34));
        }
        return b;
    }

    /// <summary>统一样式标签。</summary>
    public static Label Label(string text, Font? font = null, Color? color = null, bool autoSize = true) => new()
    {
        Text = text,
        AutoSize = autoSize,
        Font = font ?? Ui(9F),
        ForeColor = color ?? Text,
        BackColor = Color.Transparent,
        UseMnemonic = false
    };

    /// <summary>1px 分隔线。</summary>
    public static Panel Separator() => new()
    {
        BackColor = Border,
        Height = 1,
        Dock = DockStyle.Top,
        Margin = new Padding(0)
    };

    /// <summary>顶部带 1px 分隔线的面板（工具栏、底栏、状态栏用）。</summary>
    public static Panel BarPanel(DockStyle dock, int height)
    {
        var panel = new Panel { Dock = dock, Height = height, BackColor = SurfaceAlt };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(Border);
            if (dock == DockStyle.Top)
                e.Graphics.DrawLine(pen, 0, 0, panel.Width, 0);
            else
                e.Graphics.DrawLine(pen, 0, 0, panel.Width, 0);
        };
        return panel;
    }

    // ---------- ToolStrip 渲染器 ----------
    /// <summary>新建统一样式的右键菜单：无左侧图标灰条、圆角悬停、紧凑留白。</summary>
    public static ContextMenuStrip NewContextMenu() => new()
    {
        Renderer = new ThemeRenderer(),
        BackColor = Surface,
        ForeColor = Text,
        Font = Ui(9.5F),
        ShowImageMargin = false,
        ShowCheckMargin = false,
        Padding = new Padding(4),
        DropShadowEnabled = true
    };

    /// <summary>把下拉菜单里的「图标栏 / 勾选栏」灰条关掉，并套用统一圆角与字号。</summary>
    public static void StyleDropDowns(MenuStrip menu)
    {
        foreach (ToolStripItem item in menu.Items)
        {
            if (item is not ToolStripDropDownItem { HasDropDownItems: true } ddi) continue;
            ddi.DropDown.Font = Ui(9.5F);
            ddi.DropDown.BackColor = Surface;
            ddi.DropDown.Renderer = new ThemeRenderer();
            if (ddi.DropDown is ToolStripDropDownMenu dm)
            {
                dm.ShowImageMargin = false;
                dm.ShowCheckMargin = false;
                dm.Padding = new Padding(4);
            }
        }
    }

    private sealed class ThemeRenderer : ToolStripProfessionalRenderer
    {
        public ThemeRenderer() : base(new ThemeColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            // 顶栏菜单项画成圆角浅底，下拉项沿用整行高亮
            if (e.Item is ToolStripMenuItem { IsOnDropDown: false } && e.Item.Selected && e.Item.Enabled)
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var bounds = new Rectangle(1, 2, Math.Max(1, e.Item.Width - 2), Math.Max(1, e.Item.Height - 4));
                using var path = RoundRect(bounds, 6f);
                using var brush = new SolidBrush(SurfaceHover);
                g.FillPath(brush, path);
                return;
            }
            base.OnRenderMenuItemBackground(e);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? TextDisabled
                : e.Item.IsOnDropDown
                    ? (e.Item.Selected ? Text : TextSecondary)
                    : Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == false ? TextDisabled : TextSecondary;
            base.OnRenderArrow(e);
        }
    }

    private sealed class ThemeColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => SurfaceHover;
        public override Color MenuItemSelected => SurfaceHover;
        public override Color MenuItemSelectedGradientBegin => SurfaceHover;
        public override Color MenuItemSelectedGradientEnd => SurfaceHover;
        public override Color MenuItemPressedGradientBegin => AccentSoft;
        public override Color MenuItemPressedGradientEnd => AccentSoft;
        public override Color MenuStripGradientBegin => Surface;
        public override Color MenuStripGradientEnd => Surface;
        public override Color ToolStripDropDownBackground => Surface;
        public override Color ImageMarginGradientBegin => SurfaceAlt;
        public override Color ImageMarginGradientMiddle => SurfaceAlt;
        public override Color ImageMarginGradientEnd => SurfaceAlt;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Surface;
        public override Color StatusStripGradientBegin => SurfaceAlt;
        public override Color StatusStripGradientEnd => SurfaceAlt;
        public override Color ToolStripBorder => Border;
        public override Color ToolStripGradientBegin => Surface;
        public override Color ToolStripGradientMiddle => Surface;
        public override Color ToolStripGradientEnd => Surface;
        public override Color OverflowButtonGradientBegin => SurfaceAlt;
        public override Color OverflowButtonGradientEnd => SurfaceAlt;
        public override Color ButtonSelectedHighlight => AccentSoft;
        public override Color ButtonPressedHighlight => AccentSoft;
        public override Color ButtonSelectedGradientBegin => AccentSoft;
        public override Color ButtonSelectedGradientEnd => AccentSoft;
        public override Color ButtonPressedGradientBegin => SurfaceHover;
        public override Color ButtonPressedGradientEnd => SurfaceHover;
    }
}