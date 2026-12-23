using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-17：轻量文本输入框（备注等一次性输入）。</summary>
internal sealed class PromptForm : Form
{
    private readonly UiTextBox _box = new();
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
        ClientSize = new Size(460, 180);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        var label = new Label
        {
            Text = hint,
            Left = 20,
            Top = 16,
            Width = 420,
            Height = 42,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
        };

        _box.Left = 20;
        _box.Top = 60;
        _box.Width = 420;
        _box.Height = 32;
        _box.MaxLength = maxLength;
        _box.Text = value;
        _box.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        var counter = new Label
        {
            Left = 20,
            Top = 100,
            Width = 200,
            Height = 18,
            Font = Theme.Caption,
            ForeColor = Theme.TextMuted,
            BackColor = Color.Transparent,
            Text = "0 / " + maxLength,
            Anchor = AnchorStyles.Top | AnchorStyles.Left
        };
        void UpdateCounter() => counter.Text = _box.TextLength + " / " + _maxLength;
        _box.TextChanged += (_, _) => UpdateCounter();
        UpdateCounter();

        var ok = Theme.Button("保存", UiButtonKind.Primary, autoSize: false);
        ok.Size = new Size(88, 34);
        ok.Left = 352;
        ok.Top = 130;
        ok.DialogResult = DialogResult.OK;
        ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

        var cancel = Theme.Button("取消", UiButtonKind.Secondary, autoSize: false);
        cancel.Size = new Size(88, 34);
        cancel.Left = 256;
        cancel.Top = 130;
        cancel.DialogResult = DialogResult.Cancel;
        cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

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