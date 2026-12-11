using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-23：统一错误卡。三段式排版（发生了什么 / 数据安全吗 / 下一步），
/// 附带「复制诊断信息」「术语解释」，避免把 Win32 原文直接甩给用户。
/// </summary>
internal sealed class ErrorCardForm : Form
{
    private readonly ErrorCard _card;
    private readonly LinkLabel _detailLink = new();
    private readonly Label _detail = new();
    private bool _detailShown;

    private ErrorCardForm(ErrorCard card, string caption)
    {
        _card = card;
        Text = caption;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9F);
        ClientSize = new Size(560, 420);

        int y = 14;

        var title = new Label
        {
            Text = card.Title,
            Font = new Font("Microsoft YaHei UI", 11.5F, FontStyle.Bold),
            ForeColor = Color.FromArgb(150, 40, 40),
            AutoSize = false,
            Location = new Point(18, y),
            Size = new Size(524, 46)
        };
        Controls.Add(title);
        y += 50;

        var safetyBox = new Panel
        {
            Location = new Point(18, y),
            Size = new Size(524, 58),
            BackColor = Color.FromArgb(240, 248, 240),
            Padding = new Padding(10, 8, 10, 8)
        };
        safetyBox.Controls.Add(new Label
        {
            Text = "你的数据安全吗\n" + card.Safety,
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(40, 90, 50),
            AutoSize = false
        });
        Controls.Add(safetyBox);
        y += 66;

        var stepsTitle = new Label
        {
            Text = "下一步",
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            Location = new Point(18, y),
            AutoSize = true
        };
        Controls.Add(stepsTitle);
        y += 22;

        var steps = new Label
        {
            Text = StepsText(card.Steps),
            Location = new Point(18, y),
            Size = new Size(524, 96),
            AutoSize = false
        };
        Controls.Add(steps);
        y += 100;

        if (!string.IsNullOrEmpty(card.Extra))
        {
            var extra = new Label
            {
                Text = card.Extra,
                Location = new Point(18, y),
                Size = new Size(524, 40),
                ForeColor = Color.FromArgb(90, 90, 90),
                AutoSize = false
            };
            Controls.Add(extra);
            y += 44;
        }

        _detailLink.Text = "技术细节（排查时用）";
        _detailLink.Location = new Point(18, y);
        _detailLink.AutoSize = true;
        _detailLink.LinkColor = Color.FromArgb(60, 100, 160);
        _detailLink.LinkClicked += (_, _) => ToggleDetail();
        Controls.Add(_detailLink);
        y += 24;

        _detail.Text = card.Detail;
        _detail.Location = new Point(18, y);
        _detail.Size = new Size(524, 46);
        _detail.ForeColor = Color.FromArgb(110, 110, 110);
        _detail.Visible = false;
        _detail.AutoSize = false;
        Controls.Add(_detail);

        var copy = new Button
        {
            Text = "复制诊断信息",
            Location = new Point(18, 372),
            Size = new Size(118, 30)
        };
        copy.Click += (_, _) => CopyDiagnostics();
        Controls.Add(copy);

        var terms = new Button
        {
            Text = "术语看不懂？",
            Location = new Point(144, 372),
            Size = new Size(110, 30)
        };
        terms.Click += (_, _) => ShowGlossary();
        Controls.Add(terms);

        var ok = new Button
        {
            Text = "知道了",
            DialogResult = DialogResult.OK,
            Location = new Point(442, 372),
            Size = new Size(100, 30)
        };
        Controls.Add(ok);
        AcceptButton = ok;
        CancelButton = ok;
        UiScale.Apply(this, resizable: true);
    }

    private static string StepsText(IReadOnlyList<string> steps)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < steps.Count; i++) sb.AppendLine((i + 1) + ". " + steps[i]);
        return sb.ToString().TrimEnd();
    }

    private void ToggleDetail()
    {
        _detailShown = !_detailShown;
        _detail.Visible = _detailShown;
        _detailLink.Text = _detailShown ? "收起技术细节" : "技术细节（排查时用）";
        if (_detailShown) Height = Math.Max(Height, UiScale.Px(520));
    }

    private void CopyDiagnostics()
    {
        string text;
        try
        {
            text = _card.ToText() + "\n" + Diagnostics.Build(null);
        }
        catch (Exception ex)
        {
            text = _card.ToText() + "\n（诊断信息生成失败：" + ex.Message + "）";
        }
        try
        {
            Clipboard.SetText(CrashReporter.Redact(text));
            MessageBox.Show(this, "已复制到剪贴板（路径已脱敏）。粘贴到反馈里即可。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "复制失败：" + ex.Message, "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowGlossary()
    {
        var sb = new StringBuilder();
        foreach (var (term, plain) in ErrorGuide.Glossary) sb.AppendLine("· " + term + " —— " + plain);
        MessageBox.Show(this, sb.ToString(), "术语对照", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>主界面统一弹错误卡。</summary>
    public static void Show(IWin32Window? owner, Exception ex, string action, string? extra = null)
    {
        try
        {
            var card = ErrorGuide.Card(ex, action, extra);
            using var f = new ErrorCardForm(card, "FolderVault — " + action);
            if (owner != null) f.ShowDialog(owner);
            else f.ShowDialog();
        }
        catch (Exception)
        {
            // 兜底：连错误卡都画不出来时，至少给一句纯文本
            MessageBox.Show(ErrorGuide.Explain(ex, action), "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>把纯文本错误也升级成卡片（没有异常对象时）。</summary>
    public static void ShowText(IWin32Window? owner, string title, string detail, string? safety = null,
        IReadOnlyList<string>? steps = null)
    {
        var card = new ErrorCard(title,
            safety ?? "本次操作没有修改任何现有数据。",
            steps ?? DefaultSteps,
            detail);
        using var f = new ErrorCardForm(card, "FolderVault");
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }

    private static readonly string[] DefaultSteps =
    {
        "按提示处理后重试。",
        "需要时用「工具 → 导出诊断信息」把情况发给我们。"
    };

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Debug.WriteLine("[FolderVault] error card shown: " + _card.Title);
    }
}
