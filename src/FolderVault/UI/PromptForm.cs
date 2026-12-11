using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-17：轻量文本输入框（备注等一次性输入）。</summary>
internal sealed class PromptForm : Form
{
    private readonly TextBox _box = new();
    private readonly int _maxLength;

    private PromptForm(string title, string hint, string value, int maxLength)
    {
        _maxLength = maxLength;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(460, 172);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        var label = new Label
        {
            Text = hint,
            Left = 16,
            Top = 14,
            Width = 428,
            Height = 40,
            ForeColor = Color.FromArgb(70, 70, 70)
        };

        _box.Left = 16;
        _box.Top = 58;
        _box.Width = 428;
        _box.Height = 26;
        _box.MaxLength = maxLength;
        _box.Text = value;

        var counter = new Label
        {
            Left = 16,
            Top = 90,
            Width = 200,
            Height = 18,
            ForeColor = Color.FromArgb(140, 140, 140),
            Text = "0 / " + maxLength
        };
        void UpdateCounter() => counter.Text = _box.TextLength + " / " + _maxLength;
        _box.TextChanged += (_, _) => UpdateCounter();
        UpdateCounter();

        var ok = new Button
        {
            Text = "保存",
            DialogResult = DialogResult.OK,
            Left = 264,
            Top = 128,
            Width = 80,
            Height = 28
        };
        var cancel = new Button
        {
            Text = "取消",
            DialogResult = DialogResult.Cancel,
            Left = 354,
            Top = 128,
            Width = 80,
            Height = 28
        };

        Controls.AddRange(new Control[] { label, _box, counter, ok, cancel });
        AcceptButton = ok;
        CancelButton = cancel;
        UiScale.Apply(this, resizable: true);
    }

    /// <summary>返回 null 表示取消。</summary>
    public static string? Show(IWin32Window? owner, string title, string hint, string value, int maxLength)
    {
        using var f = new PromptForm(title, hint, value, maxLength);
        var result = owner == null ? f.ShowDialog() : f.ShowDialog(owner);
        return result == DialogResult.OK ? f._box.Text : null;
    }
}
