using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>解锁框里用户选择了哪种找回方式。</summary>
internal enum UnlockRecovery
{
    None = 0,
    SecurityQuestions = 1,
    RecoveryKey = 2
}

internal sealed class PasswordForm : Form
{
    private readonly UiTextBox _pwd = new();
    private readonly UiTextBox _pwd2 = new();
    private readonly Label _err = new();
    private readonly Label _strength = new();
    private readonly Panel _strengthBar = new();
    private readonly CheckBox _showPwd = new();
    private readonly bool _confirm;

    private PasswordForm(string title, string hint, bool confirm, string? error)
        : this(title, hint, confirm, error, false, false)
    {
    }

    private PasswordForm(string title, string hint, bool confirm, string? error, bool allowRecovery)
        : this(title, hint, confirm, error, allowRecovery, false)
    {
    }

    private PasswordForm(string title, string hint, bool confirm, string? error, bool allowRecovery,
        bool allowRecoveryKey)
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
        ClientSize = new Size(420, confirm ? 340 : 256);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        var lblHint = new Label
        {
            Text = hint,
            Left = 20,
            Top = 16,
            Width = 380,
            Height = 48,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent
        };

        var lbl1 = new Label { Text = "密码", Left = 20, Top = 75, AutoSize = true, ForeColor = Theme.Text, BackColor = Color.Transparent };
        _pwd.Left = 84;
        _pwd.Top = 68;
        _pwd.Width = 316;
        _pwd.Height = 34;
        _pwd.UseSystemPasswordChar = true;
        _pwd.MaxLength = 128;
        _pwd.Font = Theme.Mono(10F);

        Controls.AddRange(new Control[] { lblHint, lbl1, _pwd });

        int y = 106;
        if (confirm)
        {
            var lbl2 = new Label { Text = "再输一次", Left = 20, Top = 115, AutoSize = true, ForeColor = Theme.Text, BackColor = Color.Transparent };
            _pwd2.Left = 84;
            _pwd2.Top = 108;
            _pwd2.Width = 316;
            _pwd2.Height = 34;
            _pwd2.UseSystemPasswordChar = true;
            _pwd2.MaxLength = 128;
            _pwd2.Font = Theme.Mono(10F);
            Controls.Add(lbl2);
            Controls.Add(_pwd2);
            y = 148;
        }

        _showPwd.Text = "显示密码";
        _showPwd.Left = 84;
        _showPwd.Top = y;
        _showPwd.Width = 120;
        _showPwd.Height = 24;
        _showPwd.ForeColor = Theme.TextSecondary;
        _showPwd.BackColor = Color.Transparent;
        _showPwd.CheckedChanged += (_, _) =>
        {
            bool hidden = !_showPwd.Checked;
            _pwd.UseSystemPasswordChar = hidden;
            _pwd2.UseSystemPasswordChar = hidden;
        };
        Controls.Add(_showPwd);
        y += 30;

        if (confirm)
        {
            // 强度条：只有设置新密码时才显示（解锁时提示没有意义）
            _strengthBar.Left = 84;
            _strengthBar.Top = y;
            _strengthBar.Width = 316;
            _strengthBar.Height = 6;
            _strengthBar.BackColor = Theme.Border;
            _strengthBar.Paint += (_, e) => PaintStrength(e.Graphics);
            Controls.Add(_strengthBar);

            _strength.Left = 84;
            _strength.Top = y + 10;
            _strength.Width = 316;
            _strength.Height = 20;
            _strength.ForeColor = Theme.TextMuted;
            _strength.BackColor = Color.Transparent;
            _strength.Text = $"至少 {PasswordPolicy.MinLength} 位；建议混合大小写、数字和符号。";
            Controls.Add(_strength);

            y += 38;
            _pwd.TextChanged += (_, _) => UpdateStrength();
            _pwd2.TextChanged += (_, _) => UpdateStrength();
        }

        _err.Left = 84;
        _err.Top = y;
        _err.Width = 316;
        _err.Height = 44;
        _err.ForeColor = Theme.Danger;
        _err.BackColor = Color.Transparent;
        _err.Text = error ?? "";
        Controls.Add(_err);

        var ok = Theme.Button("确定", UiButtonKind.Primary);
        ok.MinimumSize = new Size(84, 34);
        ok.DialogResult = DialogResult.None;
        var cancel = Theme.Button("取消", UiButtonKind.Secondary);
        cancel.MinimumSize = new Size(84, 34);
        cancel.DialogResult = DialogResult.Cancel;

        var recoveryButtons = new List<Button>();
        if (!confirm && allowRecovery)
        {
            recoveryButtons.Add(MakeRecoveryButton("使用密保问题找回", DialogResult.Abort));
        }
        // A-03：恢复密钥是"离线抄下来"的方式，比密保答案更难猜，单独给一个入口
        if (!confirm && allowRecoveryKey)
        {
            recoveryButtons.Add(MakeRecoveryButton("用恢复密钥找回", DialogResult.Retry));
        }

        ok.Click += OnOk;

        // 按钮按文字自动撑开（AutoSize），所以这一排不能写死像素：先让 UiScale 换算固定控件，
        // 再用真实像素排按钮，放不下就把窗体加宽/加高，永远不重叠。
        foreach (var b in recoveryButtons) Controls.Add(b);
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        UiScale.Apply(this, resizable: true);
        LayoutActions(ok, cancel, recoveryButtons);
        Resize += (_, _) => LayoutActions(ok, cancel, recoveryButtons);

        Shown += (_, _) =>
        {
            _pwd.Focus();
            UpdateCapsHint();
        };
        Activated += (_, _) => UpdateCapsHint();
        _pwd.KeyUp += (_, _) => UpdateCapsHint();
        _pwd2.KeyUp += (_, _) => UpdateCapsHint();
    }

    /// <summary>按真实像素排底部按钮与找回入口；窗体放不下就加宽/加高。</summary>
    private void LayoutActions(Button ok, Button cancel, List<Button> recoveryButtons)
    {
        int margin = UiScale.Px(20);
        int gap = UiScale.Px(8);

        int width = ClientSize.Width;
        int needWidth = margin * 2 + ok.Width + gap + cancel.Width;
        foreach (var b in recoveryButtons)
            needWidth = Math.Max(needWidth, margin * 2 + b.Width);

        int stackHeight = 0;
        foreach (var b in recoveryButtons) stackHeight += b.Height + gap;

        int needH = _err.Bottom + UiScale.Px(12) + ok.Height + UiScale.Px(12) + stackHeight;
        if (needH > ClientSize.Height || needWidth > width)
            ClientSize = new Size(Math.Max(needWidth, width), Math.Max(needH, ClientSize.Height));

        int actionTop = ClientSize.Height - UiScale.Px(12) - ok.Height;
        int cancelLeft = ClientSize.Width - margin - cancel.Width;
        cancel.Location = new Point(cancelLeft, actionTop);
        ok.Location = new Point(cancelLeft - gap - ok.Width, actionTop);

        int stackTop = actionTop - gap;
        for (int i = recoveryButtons.Count - 1; i >= 0; i--)
        {
            var b = recoveryButtons[i];
            stackTop -= b.Height;
            b.Location = new Point(margin, stackTop);
            stackTop -= gap;
        }
    }

    private static UiButton MakeRecoveryButton(string text, DialogResult result)
    {
        var button = Theme.Button(text, UiButtonKind.Secondary);
        button.MinimumSize = new Size(160, 34);
        button.Click += (_, _) =>
        {
            button.FindForm()!.DialogResult = result;
            button.FindForm()!.Close();
        };
        return button;
    }

    private bool _capsHint;

    private void ShowError(string text)
    {
        _capsHint = false;
        _err.ForeColor = Theme.Danger;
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
            _err.ForeColor = Theme.Warning;
            _err.Text = "提示：大写锁定（Caps Lock）已开启，密码区分大小写。";
        }
        else if (_capsHint)
        {
            _capsHint = false;
            _err.ForeColor = Theme.Danger;
            _err.Text = "";
        }
    }

    public string Password => _pwd.Text;

    // ---------- 强度 ----------

    internal static (int Score, string Label, Color Color) EvaluateStrength(string p)
    {
        if (string.IsNullOrEmpty(p)) return (0, "尚未输入", Theme.TextDisabled);

        int score = PasswordPolicy.Score(p);
        return score switch
        {
            0 => (0, "太短：至少 " + PasswordPolicy.MinLength + " 位", Theme.Danger),
            1 => (1, "弱：容易被猜到，建议加长并混合字符", Color.FromArgb(180, 83, 9)),
            2 => (2, "一般：够用，但再长一些更安全", Color.FromArgb(161, 126, 0)),
            3 => (3, "较强", Theme.Success),
            _ => (4, "很强", Color.FromArgb(22, 107, 66))
        };
    }

    private void UpdateStrength()
    {
        var (score, label, color) = EvaluateStrength(_pwd.Text);
        _strength.Text = score == 0
            ? $"至少 {PasswordPolicy.MinLength} 位；建议混合大小写、数字和符号。"
            : "强度：" + label;
        _strength.ForeColor = score == 0 ? Theme.TextMuted : color;
        _strengthBar.Invalidate();
        if (_pwd2.Text.Length > 0)
        {
            if (_pwd2.Text != _pwd.Text) ShowError("两次输入的密码不一致。");
            else if (!_err.Text.StartsWith("提示：大写锁定", StringComparison.Ordinal)) ShowError("");
        }
    }

    private void PaintStrength(Graphics g)
    {
        var (score, _, color) = EvaluateStrength(_pwd.Text);
        if (score <= 0) return;
        int w = _strengthBar.Width * score / 4;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var bounds = new Rectangle(0, 0, Math.Max(2, w), Math.Max(2, _strengthBar.Height));
        using var path = Theme.RoundRect(bounds, bounds.Height / 2f);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    private static bool IsWeak(string p) => PasswordPolicy.IsWeak(p);

    /// <summary>设置新密码时的统一校验；confirm 为 null 时不检查两次输入。</summary>
    public static bool ValidateNewPassword(string p, string? confirm, out string error) =>
        PasswordPolicy.Validate(p, confirm, out error);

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
            $"请设置一个至少 {PasswordPolicy.MinLength} 位的主密码，可以使用纯数字。\n" +
            "忘记且未设置密保问题时就再也打不开保险箱了。", true, error);
        return f.ShowDialog() == DialogResult.OK ? f.Password : null;
    }

    /// <summary>输入密码解锁；可分别提供"密保问题找回"与"恢复密钥找回"入口。</summary>
    public static string? AskUnlock(string? error, bool allowSecurityQuestions, bool allowRecoveryKey,
        out UnlockRecovery recovery)
    {
        using var f = new PasswordForm("解锁保险箱",
            "请输入主密码以继续。", false, error, allowSecurityQuestions, allowRecoveryKey);
        var result = f.ShowDialog();
        recovery = result switch
        {
            DialogResult.Abort => UnlockRecovery.SecurityQuestions,
            DialogResult.Retry => UnlockRecovery.RecoveryKey,
            _ => UnlockRecovery.None
        };
        return result == DialogResult.OK ? f.Password : null;
    }

    /// <summary>兼容旧调用：只关心是否请求密保找回。</summary>
    public static string? AskUnlock(string? error, bool allowRecovery, out bool recoveryRequested)
    {
        string? pwd = AskUnlock(error, allowRecovery, false, out UnlockRecovery recovery);
        recoveryRequested = recovery != UnlockRecovery.None;
        return pwd;
    }

    /// <summary>通用口令输入框（导入配置等一次性场景，不参与解锁重试）。</summary>
    public static string? AskPassword(string title, string hint)
    {
        using var f = new PasswordForm(title, hint, false, null, false);
        return f.ShowDialog() == DialogResult.OK ? f.Password : null;
    }
}
