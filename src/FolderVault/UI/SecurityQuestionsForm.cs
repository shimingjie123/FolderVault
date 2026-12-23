using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// 密保问题的设置与找回表单。设置时回答固定的 3 个问题（父亲、母亲、自己的名字）；
/// 找回时显示已配置的问题、收集答案并要求输入新主密码。
/// </summary>
internal sealed class SecurityQuestionsForm : Form
{
    private readonly bool _recovery;
    private readonly int[] _configuredIds = Array.Empty<int>();
    private readonly UiTextBox[] _answerBoxes = new UiTextBox[SecurityQuestions.Count];
    private readonly UiTextBox _newPwd = new();
    private readonly UiTextBox _newPwd2 = new();
    private readonly Label _err = new();

    public int[] QuestionIds { get; private set; } = Array.Empty<int>();
    public string[] Answers { get; private set; } = Array.Empty<string>();
    public string NewPassword => _newPwd.Text;

    private SecurityQuestionsForm(bool recovery, IReadOnlyList<int>? configuredIds, string? error)
    {
        _recovery = recovery;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        if (configuredIds != null && configuredIds.Count == SecurityQuestions.Count)
            _configuredIds = configuredIds.ToArray();

        Text = recovery ? "用密保问题重置主密码" : "设置密保问题";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        int y = 18;
        var hint = new Label
        {
            Text = recovery
                ? "回答下面 3 个问题并设置新的主密码。答案不正确将无法重置。"
                : "请回答下面 3 个密保问题，忘记主密码时可凭答案重置。\n" +
                  "答案支持中文；请使用不公开、稳定的内容，并牢记填写方式。",
            Left = 16,
            Top = y,
            Width = 508,
            Height = 52,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent
        };
        Controls.Add(hint);
        y += 62;

        for (int i = 0; i < SecurityQuestions.Count; i++)
        {
            int qid = _recovery
                ? (_configuredIds.Length == SecurityQuestions.Count ? _configuredIds[i] : SecurityQuestions.CurrentIds[i])
                : SecurityQuestions.CurrentIds[i];

            Controls.Add(new Label
            {
                Text = (i + 1) + ". " + SecurityQuestions.QuestionText(qid),
                Left = 16,
                Top = y,
                Width = 508,
                Height = 20,
                ForeColor = Theme.Text,
                BackColor = Color.Transparent
            });
            y += 24;

            var answer = new UiTextBox
            {
                Left = 16,
                Top = y,
                Width = 508,
                Height = 32,
                ImeMode = ImeMode.On,
                MaxLength = 128
            };
            _answerBoxes[i] = answer;
            Controls.Add(answer);
            y += 40;
        }

        Controls.Add(new Label
        {
            Text = "答案支持中文，会明文显示以便核对；每个答案至少 2 个字符（忽略空白）。",
            Left = 16,
            Top = y,
            Width = 508,
            Height = 20,
            ForeColor = Theme.TextMuted,
            BackColor = Color.Transparent
        });
        y += 28;

        if (recovery)
        {
            Controls.Add(new Label { Text = "新主密码", Left = 16, Top = y, Width = 200, ForeColor = Theme.Text, BackColor = Color.Transparent });
            _newPwd.Left = 16;
            _newPwd.Top = y + 22;
            _newPwd.Width = 508;
            _newPwd.Height = 32;
            _newPwd.Font = Theme.Mono(10F);
            _newPwd.UseSystemPasswordChar = true;
            _newPwd.MaxLength = 128;
            Controls.Add(_newPwd);
            y += 60;

            Controls.Add(new Label { Text = "再输一次", Left = 16, Top = y, Width = 200, ForeColor = Theme.Text, BackColor = Color.Transparent });
            _newPwd2.Left = 16;
            _newPwd2.Top = y + 22;
            _newPwd2.Width = 508;
            _newPwd2.Height = 32;
            _newPwd2.Font = Theme.Mono(10F);
            _newPwd2.UseSystemPasswordChar = true;
            _newPwd2.MaxLength = 128;
            Controls.Add(_newPwd2);
            y += 60;
        }

        _err.Left = 16;
        _err.Top = y;
        _err.Width = 508;
        _err.Height = 36;
        _err.ForeColor = Theme.Danger;
        _err.BackColor = Color.Transparent;
        _err.Text = error ?? "";
        Controls.Add(_err);
        y += 44;

        ClientSize = new Size(540, y + 52);

        int okW = recovery ? 96 : 84;
        var ok = Theme.Button(recovery ? "重置密码" : "确定", UiButtonKind.Primary, autoSize: false);
        ok.Left = ClientSize.Width - 16 - 84 - 8 - okW;
        ok.Top = ClientSize.Height - 16 - 34;
        ok.Width = okW;
        ok.Height = 34;
        var cancel = Theme.Button("取消", UiButtonKind.Secondary, autoSize: false);
        cancel.Left = ClientSize.Width - 16 - 84;
        cancel.Top = ClientSize.Height - 16 - 34;
        cancel.Width = 84;
        cancel.Height = 34;
        cancel.DialogResult = DialogResult.Cancel;
        ok.Click += OnOk;
        Controls.Add(ok);
        Controls.Add(cancel);
        AcceptButton = ok;
        CancelButton = cancel;

        Shown += (_, _) =>
        {
            FitToWorkingArea();
            _answerBoxes[0].Focus();
        };
        UiScale.Apply(this, resizable: true);
    }

    /// <summary>屏幕较矮（例如 150% 缩放的小屏）时，缩小窗体并允许滚动，保证底部按钮可达。</summary>
    private void FitToWorkingArea()
    {
        var area = Screen.FromControl(this).WorkingArea;
        int maxHeight = Math.Max(320, area.Height - 40);
        if (Height <= maxHeight) return;

        AutoScroll = true;
        AutoScrollMinSize = new Size(0, ClientSize.Height);
        int frame = Height - ClientSize.Height;
        ClientSize = new Size(ClientSize.Width, maxHeight - frame);
        CenterToScreen();
    }

    private void OnOk(object? sender, EventArgs e)
    {
        int[] ids;
        if (_recovery)
        {
            ids = _configuredIds;
        }
        else
        {
            ids = SecurityQuestions.CurrentIds.ToArray();
            if (!SecurityQuestions.AreValidQuestionIds(ids))
            {
                _err.Text = "密保问题配置异常，请重启程序后重试。";
                return;
            }
        }

        var answers = new string[SecurityQuestions.Count];
        for (int i = 0; i < answers.Length; i++)
        {
            answers[i] = _answerBoxes[i].Text;
            if (!SecurityQuestions.IsValidAnswer(answers[i]))
            {
                _err.Text = "第 " + (i + 1) + " 个答案至少需要 2 个字符（忽略空白）。";
                return;
            }
        }

        if (_recovery && !PasswordForm.ValidateNewPassword(_newPwd.Text, _newPwd2.Text, out string pwdError))
        {
            _err.Text = pwdError;
            return;
        }

        QuestionIds = ids;
        Answers = answers;
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>显示设置表单；用户取消返回 false。</summary>
    public static bool TrySetup(IWin32Window? owner, out int[] ids, out string[] answers)
    {
        using var form = new SecurityQuestionsForm(false, null, null);
        var result = owner == null ? form.ShowDialog() : form.ShowDialog(owner);
        ids = form.QuestionIds;
        answers = form.Answers;
        return result == DialogResult.OK;
    }

    /// <summary>显示找回表单（含新密码）；用户取消返回 false。</summary>
    public static bool TryCollectRecovery(IWin32Window? owner, IReadOnlyList<int> ids, string? error,
        out string[] answers, out string newPassword)
    {
        using var form = new SecurityQuestionsForm(true, ids, error);
        var result = owner == null ? form.ShowDialog() : form.ShowDialog(owner);
        answers = form.Answers;
        newPassword = form.NewPassword;
        return result == DialogResult.OK;
    }

    /// <summary>设置/更新密保问题；旧答案会立即失效，数据不受影响。</summary>
    public static void ShowSetup(IWin32Window? owner, IVaultService svc)
    {
        if (!TrySetup(owner, out int[] ids, out string[] answers))
            return;

        try
        {
            // 答案要跑 600k 次 PBKDF2，放到后台并显示进度，避免点确定后主界面卡住
            BusyForm.Run(owner, "正在保存密保问题…", () => svc.ConfigureSecurityQuestions(ids, answers));
            ShowMessage(owner,
                "密保问题已设置。\n\n请牢记 3 个答案；以后忘记主密码时可凭它们重置。" +
                "\n注意：密保答案可能被离线猜测，请不要使用公开信息，也不要把答案写在保险箱所在磁盘上。",
                "设置密保问题", MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ShowMessage(owner, "设置密保问题失败：\n\n" + ex.Message,
                "设置密保问题", MessageBoxIcon.Warning);
        }
    }

    /// <summary>从解锁界面进入密保找回；取消或失败返回 null。</summary>
    public static VaultService? TryRecoverPassword()
    {
        if (!VaultService.TryGetSecurityQuestionIds(out int[] ids))
        {
            MessageBox.Show("此保险箱未设置密保问题，无法使用该方式找回。\n\n" +
                            "请使用主密码解锁；如果主密码已遗忘，只能依靠此前保存的密码记录或配置备份。",
                "密码找回", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return null;
        }

        string? error = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!TryCollectRecovery(null, ids, error, out string[] answers, out string newPassword))
                return null;

            try
            {
                bool ok = false;
                VaultService? svc = null;
                string recoverError = "";
                // 答案 PBKDF2 + 配置重写；放后台进度框，避免密码框假死
                BusyForm.Run(null, "正在验证密保答案并重置密码…",
                    () => ok = VaultService.TryRecoverWithSecurityAnswers(
                        answers, newPassword, out svc, out recoverError));
                error = recoverError;

                if (ok)
                {
                    Audit.Log("recover-password", "ok");
                    MessageBox.Show("主密码已重置。\n\n" +
                                    "旧主密码已不能再解锁。注意：本次找回没有轮换数据密钥；" +
                                    "如果旧配置副本曾被他人保存，对方仍可能用旧密码解密旧容器。\n\n" +
                                    "建议接回所有磁盘后，立即在「工具 → 修改主密码」中再改一次密码，以轮换数据密钥。",
                        "密码找回成功", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return svc;
                }
                Audit.Log("recover-password", "wrong-answers");
            }
            catch (Exception ex)
            {
                Audit.Log("recover-password", "fail|" + ex.GetType().Name);
                MessageBox.Show("无法使用密保问题找回：\n\n" + ex.Message,
                    "密码找回", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return null;
            }
        }

        MessageBox.Show("密保答案错误次数过多，已取消找回。", "密码找回",
            MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return null;
    }

    private static void ShowMessage(IWin32Window? owner, string text, string caption, MessageBoxIcon icon)
    {
        if (owner == null) MessageBox.Show(text, caption, MessageBoxButtons.OK, icon);
        else MessageBox.Show(owner, text, caption, MessageBoxButtons.OK, icon);
    }
}
