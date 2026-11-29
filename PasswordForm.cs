using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

internal sealed class PasswordForm : Form
{
    private readonly TextBox _pwd = new();
    private readonly TextBox _pwd2 = new();
    private readonly Label _err = new();
    private readonly bool _confirm;

    private PasswordForm(string title, string hint, bool confirm, string? error)
        : this(title, hint, confirm, error, false)
    {
    }

    private PasswordForm(string title, string hint, bool confirm, string? error, bool allowRecovery)
    {
        _confirm = confirm;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(400, confirm ? 262 : 208);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        var lblHint = new Label
        {
            Text = hint,
            Left = 20,
            Top = 16,
            Width = 360,
            Height = 38,
            ForeColor = Color.FromArgb(70, 70, 70)
        };

        var lbl1 = new Label { Text = "密码", Left = 20, Top = 62, AutoSize = true };
        _pwd.Left = 84;
        _pwd.Top = 59;
        _pwd.Width = 296;
        _pwd.UseSystemPasswordChar = true;
        _pwd.MaxLength = 128;

        Controls.AddRange(new Control[] { lblHint, lbl1, _pwd });

        int y = 96;
        if (confirm)
        {
            var lbl2 = new Label { Text = "再输一次", Left = 20, Top = 100, AutoSize = true };
            _pwd2.Left = 84;
            _pwd2.Top = 97;
            _pwd2.Width = 296;
            _pwd2.UseSystemPasswordChar = true;
            _pwd2.MaxLength = 128;
            Controls.Add(lbl2);
            Controls.Add(_pwd2);
            y = 134;
        }

        _err.Left = 84;
        _err.Top = y;
        _err.Width = 296;
        _err.Height = 48;
        _err.ForeColor = Color.Firebrick;
        _err.Text = error ?? "";
        Controls.Add(_err);

        var ok = new Button
        {
            Text = "确定",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(80, 30),
            DialogResult = DialogResult.None
        };
        var cancel = new Button
        {
            Text = "取消",
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(80, 30),
            DialogResult = DialogResult.Cancel
        };

        Button? recover = null;
        if (!confirm && allowRecovery)
        {
            recover = new Button
            {
                Text = "使用密保问题找回",
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(160, 30),
                FlatStyle = FlatStyle.System
            };
            recover.Click += (_, _) =>
            {
                DialogResult = DialogResult.Abort;
                Close();
            };
        }

        ok.Click += OnOk;

        // 布局全部按"实际首选尺寸"倒推：AutoSize 按钮配硬编码 Left，一旦用户开了
        // Windows 的“文本大小”放大，密保按钮就会压住“确定”。这里先量宽高再排，
        // 放不下就把窗体加宽/加高，永远不重叠。
        Size okSize = ok.PreferredSize;
        Size cancelSize = cancel.PreferredSize;
        if (okSize.Width < 80) okSize.Width = 80;
        if (okSize.Height < 30) okSize.Height = 30;
        if (cancelSize.Width < 80) cancelSize.Width = 80;
        if (cancelSize.Height < 30) cancelSize.Height = 30;

        const int margin = 20;
        const int gap = 8;

        Size recoverSize = Size.Empty;
        if (recover != null)
        {
            recoverSize = recover.PreferredSize;
            if (recoverSize.Width < 160) recoverSize.Width = 160;
            if (recoverSize.Height < 30) recoverSize.Height = 30;
        }

        int width = ClientSize.Width;
        if (recover != null)
        {
            int needW = margin * 2 + recoverSize.Width + gap + okSize.Width + gap + cancelSize.Width;
            if (needW > width) width = needW;
        }

        int needH = _err.Bottom + 12 + okSize.Height + 12;
        if (recover != null) needH += recoverSize.Height + gap;
        if (needH > ClientSize.Height || width > ClientSize.Width)
            ClientSize = new Size(width, Math.Max(needH, ClientSize.Height));

        int actionTop = ClientSize.Height - 12 - okSize.Height;
        int cancelLeft = ClientSize.Width - margin - cancelSize.Width;
        int okLeft = cancelLeft - gap - okSize.Width;

        if (recover != null)
        {
            // 单独一行，横向不再和“确定/取消”抢位置
            recover.Location = new Point(margin, actionTop - gap - recoverSize.Height);
            Controls.Add(recover);
        }

        ok.Size = okSize;
        ok.Location = new Point(okLeft, actionTop);
        cancel.Size = cancelSize;
        cancel.Location = new Point(cancelLeft, actionTop);
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        Shown += (_, _) =>
        {
            _pwd.Focus();
            UpdateCapsHint();
        };
        Activated += (_, _) => UpdateCapsHint();
        _pwd.KeyUp += (_, _) => UpdateCapsHint();
        _pwd2.KeyUp += (_, _) => UpdateCapsHint();
    }

    private bool _capsHint;

    private void ShowError(string text)
    {
        _capsHint = false;
        _err.ForeColor = Color.Firebrick;
        _err.Text = text;
    }

    /// <summary>大写锁定是输错密码最常见的原因，直接提示，而不是等失败三次。</summary>
    private void UpdateCapsHint()
    {
        bool on;
        try { on = Console.CapsLock; }
        catch (Exception) { return; }

        if (on)
        {
            if (_err.Text.Length != 0 && !_capsHint) return; // 已有真正的错误提示，不覆盖
            _capsHint = true;
            _err.ForeColor = Color.FromArgb(150, 95, 0);
            _err.Text = "提示：大写锁定（Caps Lock）已开启，密码区分大小写。";
        }
        else if (_capsHint)
        {
            _capsHint = false;
            _err.ForeColor = Color.Firebrick;
            _err.Text = "";
        }
    }

    public string Password => _pwd.Text;

    private static readonly string[] WeakWords =
    {
        "12345678", "123456789", "1234567890", "password", "passw0rd", "p@ssword",
        "admin123", "administrator", "qwerty", "qwertyui", "11111111", "88888888",
        "abcd1234", "abc12345", "iloveyou", "letmein", "welcome", "monkey",
        "dragon", "football", "baseball", "sunshine", "princess", "login123",
        "folder", "vault123", "secret123", "changeme", "test1234", "654321"
    };

    private static readonly string[] Sequences =
    {
        "qwertyuiop", "asdfghjkl", "zxcvbnm", "1234567890", "0987654321",
        "abcdefghij", "9876543210"
    };

    private static bool IsWeak(string p)
    {
        if (p.Distinct().Count() == 1) return true;

        string lower = p.ToLowerInvariant();
        foreach (var w in WeakWords)
            if (lower.Contains(w, StringComparison.Ordinal)) return true;

        foreach (var s in Sequences)
            if (lower.Contains(s, StringComparison.Ordinal)) return true;

        return false;
    }

    /// <summary>设置新密码时的统一校验；confirm 为 null 时不检查两次输入。</summary>
    public static bool ValidateNewPassword(string p, string? confirm, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(p) || p.Length < 8)
        {
            error = "密码至少 8 位。";
            return false;
        }
        // 首尾空白肉眼看不出来，是“明明确认过密码却解不开”的头号原因
        if (char.IsWhiteSpace(p[0]) || char.IsWhiteSpace(p[^1]))
        {
            error = "密码首尾不要有空格或换行：下次输入时看不出来，很容易对不上。";
            return false;
        }
        if (IsWeak(p))
        {
            error = "这个密码太弱：别用重复字符、常见弱口令或键盘连续串。纯数字也可以，但建议 12 位以上。";
            return false;
        }
        if (confirm != null && p != confirm)
        {
            error = "两次输入的密码不一致。";
            return false;
        }
        return true;
    }

    private void OnOk(object? sender, EventArgs e)
    {
        string p = _pwd.Text;

        if (_confirm)
        {
            if (!ValidateNewPassword(p, _pwd2.Text, out string err))
            {
                ShowError(err);
                return;
            }
        }
        else if (p.Length == 0)
        {
            ShowError("请输入密码。");
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>设置新密码（需二次确认）。取消返回 null。</summary>
    public static string? AskSetPassword(string? error = null)
    {
        using var f = new PasswordForm("设置主密码",
            "请设置一个至少 8 位的主密码，可以使用纯数字。\n忘记且未设置密保问题时就再也打不开保险箱了。", true, error);
        return f.ShowDialog() == DialogResult.OK ? f.Password : null;
    }

    /// <summary>输入密码解锁。取消返回 null。</summary>
    public static string? AskUnlock(string? error = null) =>
        AskUnlock(error, false, out _);

    /// <summary>输入密码解锁；allowRecovery 时提供"使用密保问题找回"按钮。</summary>
    public static string? AskUnlock(string? error, bool allowRecovery, out bool recoveryRequested)
    {
        using var f = new PasswordForm("解锁保险箱",
            "请输入主密码以继续。", false, error, allowRecovery);
        var result = f.ShowDialog();
        recoveryRequested = result == DialogResult.Abort;
        return result == DialogResult.OK ? f.Password : null;
    }
}
