using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// A-03：恢复密钥的"设置 / 抄写确认"页。
///
/// 密钥只显示这一次：用户必须勾选"已抄写"并把 12 位重新输入一遍，才会写入配置。
/// 这样不会出现"设置了但没人知道密钥是什么"的假安全。
/// </summary>
internal sealed class RecoveryKeyForm : Form
{
    private readonly string _code;
    private readonly TextBox _display = new();
    private readonly CheckBox _wroteDown = new();
    private readonly TextBox _confirm = new();
    private readonly Label _err = new();

    internal RecoveryKeyForm(string code)
    {
        _code = code;

        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Text = "设置恢复密钥";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 430);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        var title = new Label
        {
            Text = "这是你的恢复密钥（只显示这一次）",
            Left = 24,
            Top = 18,
            Width = 512,
            Height = 26,
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 30, 30)
        };
        Controls.Add(title);

        var hint = new Label
        {
            Text = "忘记主密码时，用它可以把保险箱重新打开。请抄在纸上，或存进密码管理器；" +
                   "不要截图发给别人，也不要和保险箱放在同一块磁盘上。",
            Left = 24,
            Top = 50,
            Width = 512,
            Height = 54,
            ForeColor = Color.FromArgb(80, 80, 80)
        };
        Controls.Add(hint);

        _display.Left = 24;
        _display.Top = 112;
        _display.Width = 400;
        _display.Height = 44;
        _display.ReadOnly = true;
        _display.TextAlign = HorizontalAlignment.Center;
        _display.Font = new Font("Consolas", 18F, FontStyle.Bold);
        _display.BackColor = Color.FromArgb(248, 249, 250);
        _display.Text = code;
        Controls.Add(_display);

        var copy = new Button
        {
            Text = "复制",
            Left = 436,
            Top = 112,
            Width = 100,
            Height = 44,
            FlatStyle = FlatStyle.System
        };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(_code);
                _err.ForeColor = Color.FromArgb(30, 110, 60);
                _err.Text = "已复制到剪贴板；粘贴到密码管理器后请清空剪贴板。";
            }
            catch (Exception ex)
            {
                _err.ForeColor = Color.Firebrick;
                _err.Text = "复制失败：" + ex.Message;
            }
        };
        Controls.Add(copy);

        _wroteDown.Text = "我已经把这串密钥抄下来 / 存进密码管理器";
        _wroteDown.Left = 24;
        _wroteDown.Top = 172;
        _wroteDown.Width = 512;
        _wroteDown.Height = 24;
        Controls.Add(_wroteDown);

        Controls.Add(new Label
        {
            Text = "再输一次以确认（分隔符可省略，O/I/L 会自动纠正为 0/1）：",
            Left = 24,
            Top = 206,
            Width = 512,
            Height = 22
        });
        _confirm.Left = 24;
        _confirm.Top = 232;
        _confirm.Width = 512;
        _confirm.Font = new Font("Consolas", 14F);
        _confirm.MaxLength = 24;
        Controls.Add(_confirm);

        _err.Left = 24;
        _err.Top = 278;
        _err.Width = 512;
        _err.Height = 54;
        _err.ForeColor = Color.Firebrick;
        Controls.Add(_err);

        var ok = new Button
        {
            Text = "确定",
            Left = 356,
            Top = 350,
            Width = 84,
            Height = 32,
            FlatStyle = FlatStyle.System
        };
        var cancel = new Button
        {
            Text = "取消",
            Left = 452,
            Top = 350,
            Width = 84,
            Height = 32,
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.System
        };
        ok.Click += (_, _) =>
        {
            if (!_wroteDown.Checked)
            {
                _err.Text = "请先确认已经抄下这串密钥。它只在本次显示，关闭后无法再次查看。";
                return;
            }
            if (RecoveryKey.Normalize(_confirm.Text) != RecoveryKey.Normalize(_code))
            {
                _err.Text = "两次输入的密钥不一致。请对照上面的 12 位重新输入（分隔符可以省略）。";
                _confirm.SelectAll();
                _confirm.Focus();
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        Shown += (_, _) => _confirm.Focus();
        UiScale.Apply(this, resizable: true);
    }

    /// <summary>
    /// 生成并保存一张恢复密钥。用户放弃（取消 / 没抄写）时不写入任何配置。
    /// </summary>
    public static void ShowSetup(IWin32Window? owner, IVaultService svc)
    {
        string code = VaultService.CreateRecoveryKeyDraft();
        using (var form = new RecoveryKeyForm(code))
        {
            var result = owner == null ? form.ShowDialog() : form.ShowDialog(owner);
            if (result != DialogResult.OK) return;
        }

        try
        {
            // 600k 次 PBKDF2 + 配置落盘，放后台进度框，避免点确定后界面假死
            BusyForm.Run(owner, "正在保存恢复密钥…", () => svc.ApplyRecoveryKey(code));
            Audit.Log("rk", "ui-configured");
            MessageBox.Show(owner,
                "恢复密钥已生效。\n\n" +
                "· 这串密钥只在刚才显示过一次，程序不会保存明文，也无法再次查看；\n" +
                "· 忘记主密码时，在解锁窗口点「用恢复密钥找回」，输入它即可重置密码；\n" +
                "· 想换一张，重新打开「工具 → 设置恢复密钥」即可，旧密钥立即失效。\n\n" +
                "如果刚才没有真正抄下来，请立刻重新设置一次。",
                "恢复密钥已设置", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            Audit.Log("rk", "ui-apply-fail|" + ex.GetType().Name);
            MessageBox.Show(owner, "保存恢复密钥失败：\n\n" + ex.Message,
                "设置恢复密钥", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>从解锁界面进入"用恢复密钥找回"；取消或失败返回 null。</summary>
    public static VaultService? TryRecoverPassword()
    {
        if (!VaultService.TryGetRecoveryKeyConfigured())
        {
            MessageBox.Show("此保险箱没有设置恢复密钥，无法使用该方式找回。\n\n" +
                            "请使用主密码解锁；如果主密码已遗忘，只能依靠此前保存的密码记录、配置恢复副本，" +
                            "或已设置的密保答案。",
                "密码找回", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }

        string? error = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!RecoveryKeyInputForm.TryCollect(null, error, out string code, out string newPassword))
                return null;

            bool ok = false;
            VaultService? svc = null;
            string recoverError = "";
            BusyForm.Run(null, "正在验证恢复密钥并重置密码…",
                () => ok = VaultService.TryRecoverWithRecoveryKey(code, newPassword, out svc, out recoverError));
            error = recoverError;

            if (ok)
            {
                Audit.Log("recover-password", "rk|ui-ok");
                MessageBox.Show("主密码已重置。\n\n" +
                                "恢复密钥仍然有效，可以继续留作备用。注意：本次找回没有轮换数据密钥；" +
                                "如果旧配置副本曾被他人保存，对方仍可能用旧密码解密旧容器。\n\n" +
                                "建议接回所有磁盘后，立即在「工具 → 修改主密码」中再改一次密码，以轮换数据密钥。",
                    "密码找回成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return svc;
            }

            Audit.Log("recover-password", "rk|wrong");
        }

        MessageBox.Show("恢复密钥错误次数过多，已取消找回。\n\n请核对是否抄错字符（O/0、I/L/1 容易混淆）。",
            "密码找回", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }
}

/// <summary>找回时收集"恢复密钥 + 新主密码"。</summary>
internal sealed class RecoveryKeyInputForm : Form
{
    private readonly TextBox _code = new();
    private readonly TextBox _pwd = new();
    private readonly TextBox _pwd2 = new();
    private readonly Label _err = new();

    private RecoveryKeyInputForm(string? error)
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Text = "用恢复密钥重置主密码";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(540, 360);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        Controls.Add(new Label
        {
            Text = "输入当初抄下的 12 位恢复密钥，并设置新的主密码。\n" +
                   "分隔符可省略；O/I/L 会自动纠正为 0/1。",
            Left = 16,
            Top = 14,
            Width = 508,
            Height = 44,
            ForeColor = Color.FromArgb(70, 70, 70)
        });

        Controls.Add(new Label { Text = "恢复密钥", Left = 16, Top = 64, Width = 200 });
        _code.Left = 16;
        _code.Top = 86;
        _code.Width = 508;
        _code.Font = new Font("Consolas", 14F);
        _code.MaxLength = 24;
        Controls.Add(_code);

        Controls.Add(new Label { Text = "新主密码", Left = 16, Top = 134, Width = 200 });
        _pwd.Left = 16;
        _pwd.Top = 156;
        _pwd.Width = 508;
        _pwd.UseSystemPasswordChar = true;
        _pwd.MaxLength = 128;
        Controls.Add(_pwd);

        Controls.Add(new Label { Text = "再输一次", Left = 16, Top = 190, Width = 200 });
        _pwd2.Left = 16;
        _pwd2.Top = 212;
        _pwd2.Width = 508;
        _pwd2.UseSystemPasswordChar = true;
        _pwd2.MaxLength = 128;
        Controls.Add(_pwd2);

        _err.Left = 16;
        _err.Top = 248;
        _err.Width = 508;
        _err.Height = 52;
        _err.ForeColor = Color.Firebrick;
        _err.Text = error ?? "";
        Controls.Add(_err);

        var ok = new Button
        {
            Text = "重置密码",
            Left = 344,
            Top = 312,
            Width = 84,
            Height = 30,
            FlatStyle = FlatStyle.System
        };
        var cancel = new Button
        {
            Text = "取消",
            Left = 440,
            Top = 312,
            Width = 84,
            Height = 30,
            DialogResult = DialogResult.Cancel,
            FlatStyle = FlatStyle.System
        };
        ok.Click += (_, _) =>
        {
            if (RecoveryKey.Normalize(_code.Text).Length != RecoveryKey.Length)
            {
                _err.Text = "恢复密钥格式不正确：应为 12 位（可带分隔符）。";
                return;
            }
            if (!PasswordForm.ValidateNewPassword(_pwd.Text, _pwd2.Text, out string pwdError))
            {
                _err.Text = pwdError;
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;
        UiScale.Apply(this, resizable: true);
    }

    internal string Code => _code.Text;
    internal string NewPassword => _pwd.Text;

    internal static bool TryCollect(IWin32Window? owner, string? error, out string code, out string newPassword)
    {
        using var form = new RecoveryKeyInputForm(error);
        var result = owner == null ? form.ShowDialog() : form.ShowDialog(owner);
        code = form.Code;
        newPassword = form.NewPassword;
        return result == DialogResult.OK;
    }
}
