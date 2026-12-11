using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// 运行时用代码创建的窗体不会触发 WinForms 的 AutoScale：实测 192 DPI 下
/// <c>AutoScaleMode.Dpi</c> + <c>AutoScaleDimensions(96,96)</c> 的按钮仍是设计像素（100×30），
/// 而字体按真实 DPI 渲染——固定像素的布局因此被文字撑破、裁掉。
/// <para><see cref="Apply"/> 就是把 AutoScale 该做的事补上：用 <c>Control.Scale</c> 换算整棵控件树
/// （它会连同锚点距离一起换算），再补上 ListView 列宽这类按像素写死的属性；靠文字自动撑开的控件
/// （AutoSize）换算后仍由布局重算，不受影响。</para>
/// </summary>
internal static class UiScale
{
    /// <summary>当前屏幕 DPI 相对 96 DPI 的倍数（1.0 = 100%，2.0 = 200%）。</summary>
    public static float Factor { get; } = ReadFactor();

    /// <summary>把按 96 DPI 设计的像素值换算成当前 DPI 下的像素值。</summary>
    public static int Px(float designPixels) => (int)Math.Round(designPixels * Factor);

    /// <summary>
    /// 按当前 DPI 换算窗体与全部子控件；在构造函数末尾调用一次。
    /// <paramref name="resizable"/> 为 true 时同时把固定对话框改成可缩放（可最大化、
    /// 允许缩到设计尺寸的 60%，内容超出时出滚动条而不是被裁掉）。
    /// </summary>
    public static void Apply(Form form, bool resizable = false)
    {
        form.AutoScaleMode = AutoScaleMode.None;

        float f = Factor;
        if (Math.Abs(f - 1f) > 0.01f)
        {
            form.SuspendLayout();
            // Control.Scale 会连同锚点距离一起换算；手写"逐个改 Left/Top/Width/Height"会让
            // 右/下锚定的控件错位（健康检查页的按钮曾因此互相压住）。
            form.Scale(new SizeF(f, f));
            ScaleExtras(form);
            form.ResumeLayout(false);
        }

        if (resizable)
        {
            form.FormBorderStyle = FormBorderStyle.Sizable;
            form.MaximizeBox = true;
            form.AutoScroll = true;
            form.MinimumSize = new Size((int)(form.Width * 0.6), (int)(form.Height * 0.6));
        }
    }

    /// <summary>补上 Control.Scale 不处理的部分：ListView 列宽等按像素写死的属性。</summary>
    private static void ScaleExtras(Control c)
    {
        if (c is ListView lv)
            foreach (ColumnHeader col in lv.Columns) col.Width = Px(col.Width);

        foreach (Control child in c.Controls) ScaleExtras(child);
    }

    private static float ReadFactor()
    {
        try
        {
            using var g = Graphics.FromHwnd(IntPtr.Zero);
            return Math.Max(1f, g.DpiX / 96f);
        }
        catch (Exception)
        {
            return 1f;
        }
    }
}
