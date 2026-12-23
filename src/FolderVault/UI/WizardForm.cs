using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-24：首次启动向导。只展示一次（写 firstrun.done 标记），分 5 步讲清
/// 「能做什么 / 主密码注意事项 / 留后路 / 怎么打开 / 已经准备好了」。
/// 全部用大白话，不出现"容器/台账/KDF"之类的术语。
/// <para>布局原则：窗口可缩放；文字标签自动高度并按宽度换行；内容区可滚动；
/// 固定像素的间距与最小尺寸走 <see cref="UiScale"/> 换算（运行时窗体不会 AutoScale）。</para>
/// </summary>
internal sealed class WizardForm : Form
{
    // 测试用：把快捷方式写到临时目录，并跳过右键菜单注册（只在测试工程里赋值）
#pragma warning disable CS0649
    internal static string? DesktopLinkOverride;
    internal static string? StartMenuLinkOverride;
    internal static bool SkipShellMenuRegister;
#pragma warning restore CS0649

    private readonly Panel[] _steps;
    private readonly FlowLayoutPanel[] _flows;
    private readonly List<Label> _wrapping = new();
    private readonly Panel _content = new();
    private readonly Panel _bar = new();
    private readonly Label _indicator = new();
    private readonly UiButton _back = new();
    private readonly UiButton _next = new();
    private readonly UiButton _skip = new();
    private readonly CheckBox _chkDesktop = new();
    private readonly CheckBox _chkStart = new();
    private readonly CheckBox _chkShell = new();
    private readonly Label _doneBody;
    private readonly List<string> _results = new();
    private readonly int _pad;
    private readonly int _gap;
    private int _step;
    private bool _applied;

    internal int StepCount => _steps.Length;
    internal int CurrentStep => _step;
    internal IReadOnlyList<string> Results => _results;

    /// <summary>向导只在没有标记时展示一次；无论用户怎么关，都写标记避免反复打扰。</summary>
    public static void TryShowOnce()
    {
        try
        {
            if (File.Exists(AppPaths.FirstRunMarker)) return;
            using var form = new WizardForm();
            form.ShowDialog();
            MarkSeen();
        }
        catch (Exception)
        {
            // 向导只是引导，任何失败都不能挡住主流程
        }
    }

    internal static void MarkSeen()
    {
        try
        {
            AppPaths.EnsureRoot();
            File.WriteAllText(AppPaths.FirstRunMarker, DateTime.Now.ToString("o"));
        }
        catch (Exception) { }
    }

    public WizardForm()
    {
        // 自己做 DPI 换算：运行时创建的窗体不会触发 AutoScale（见 UiScale）。
        AutoScaleMode = AutoScaleMode.None;
        Text = "FolderVault · 新手引导";
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        Theme.InstallRenderer();
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        Font = Theme.Ui(10F);
        Icon = AppIcon.Get();

        _pad = UiScale.Px(28);
        _gap = UiScale.Px(12);

        // 默认尺寸按 96 DPI 设计，再受屏幕工作区限制（小屏不会被默认尺寸顶出屏幕）
        Rectangle work = Screen.PrimaryScreen?.WorkingArea
                         ?? new Rectangle(Point.Empty, SystemInformation.PrimaryMonitorSize);
        int w = Math.Min(UiScale.Px(760), (int)(work.Width * 0.85));
        int h = Math.Min(UiScale.Px(580), (int)(work.Height * 0.85));
        ClientSize = new Size(w, h);
        MinimumSize = new Size(Math.Min(UiScale.Px(600), w), Math.Min(UiScale.Px(460), h));

        _indicator.Dock = DockStyle.Top;
        _indicator.Height = UiScale.Px(44);
        _indicator.Padding = new Padding(_pad, UiScale.Px(12), 0, 0);
        _indicator.TextAlign = ContentAlignment.MiddleLeft;
        _indicator.Font = Theme.Ui(9F);
        _indicator.ForeColor = Theme.TextMuted;
        _indicator.BackColor = Theme.SurfaceAlt;

        _content.Dock = DockStyle.Fill;
        _content.AutoScroll = true;
        _content.BackColor = Theme.Bg;
        _content.Padding = new Padding(_pad, UiScale.Px(8), _pad, UiScale.Px(12));
        _content.Resize += (_, _) => UpdateWrapWidth();

        _steps = new[]
        {
            BuildStep("欢迎使用 FolderVault",
                "FolderVault 把你的私密文件锁在本机保险箱里。全程离线：不联网、不上传。\n\n" +
                "三件事，按需要选：\n" +
                "• 隐藏加密：文件移进保险箱，原位置不留痕迹（最常用）\n" +
                "• 原位加密：文件留在原地，变成必须输主密码才能打开的 .fvlock\n" +
                "• 防误删锁定：只防止误删、误改，不加密（适合怕手滑）\n\n" +
                "开始方式：主界面左上角「+ 添加到保险箱」，或者直接把文件拖进窗口。"),
            BuildStep("主密码是唯一的钥匙",
                "• 忘记主密码就打不开数据，程序也帮不了你（除非设置了密保问题）\n" +
                "• 至少 6 位（可用纯数字，但不能是连续或重复数字）；建议 12 位以上并混用大小写、数字和符号；别用生日、手机号、姓名拼音\n" +
                "• 区分大小写；首尾空格会被拒绝，中间的空格可以正常用\n" +
                "• 不要和重要账号共用同一个密码\n" +
                "• 密码只在本机使用：程序不会上传，但也绝不会替你保存明文\n\n" +
                "先在心里记牢，再点确定。"),
            BuildStep("记得留一条后路",
                "• 恢复密钥（推荐）：工具 → 设置恢复密钥。生成 12 位、只显示一次，抄在纸上即可；\n" +
                "  忘记主密码时，在解锁窗口点「用恢复密钥找回」就能重置。\n" +
                "• 密保问题：设置后可以用答案重置主密码（工具 → 设置/更新密保问题）。\n" +
                "  答案要准确、稳定，别用会变的东西；两者可以同时设置。\n" +
                "• 配置恢复副本：工具 → 导出配置恢复副本，存到 U 盘或网盘。\n" +
                "  换电脑、重装系统后，只有它能解开原来的文件。\n" +
                "• 加密后的文件（.fv / .fvlock）不要手动改名、移动或用清理工具删除。\n" +
                "• 换电脑时：配置文件和加密后的文件要一起带走。"),
            BuildStep("怎么打开它",
                "选好后，程序会替你把入口准备好："),
            BuildStep("准备好了",
                "")
        };
        _flows = _steps.Select(p => (FlowLayoutPanel)p.Controls[0]).ToArray();

        // 第 4 步的勾选项
        _chkDesktop.Text = "在桌面创建快捷方式（双击就能打开主界面）";
        _chkStart.Text = "添加到开始菜单";
        _chkShell.Text = "注册右键菜单（右键文件或文件夹 → FolderVault）";
        foreach (var chk in new[] { _chkDesktop, _chkStart, _chkShell })
        {
            chk.AutoSize = true;
            chk.Checked = true;
            chk.Margin = new Padding(0, UiScale.Px(4), 0, UiScale.Px(10));
            chk.ForeColor = Theme.Text;
            chk.BackColor = Color.Transparent;
            _flows[3].Controls.Add(chk);
        }
        _flows[3].Controls.Add(NewWrappingLabel(
            "右键菜单和快捷方式都会跟着程序走：以后把程序挪了位置，会自动修正指向。\n" +
            "想改随时可以在「工具 → 入口与集成」里调整。",
            Theme.TextSecondary));

        // 第 5 步的结果区
        _doneBody = NewWrappingLabel("", Theme.TextSecondary);
        _flows[4].Controls.Add(_doneBody);

        // 底部按钮条：左「上一步」，右「跳过 / 下一步」，位置由 LayoutButtons 跟随宽度重算
        _back.Kind = UiButtonKind.Secondary;
        _next.Kind = UiButtonKind.Primary;
        _skip.Kind = UiButtonKind.Subtle;
        foreach (var b in new[] { _back, _next, _skip })
        {
            b.AutoSize = true;
            b.MinimumSize = new Size(UiScale.Px(108), UiScale.Px(36));
            b.Padding = new Padding(UiScale.Px(14), 0, UiScale.Px(14), 0);
        }
        _back.Text = "上一步";
        _back.Click += (_, _) => Back();
        _next.Text = "下一步";
        _next.Click += (_, _) => Next();
        _skip.Text = "跳过";
        _skip.Click += (_, _) => Close();

        _bar.Dock = DockStyle.Bottom;
        _bar.BackColor = Theme.Surface;
        _bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, _bar.Width, 0);
        };
        _bar.Controls.AddRange(new Control[] { _back, _next, _skip });
        _bar.Resize += (_, _) => LayoutButtons();

        // 先加填充区再加分栏：底栏与指示条各占一边，内容区拿剩下的空间
        Controls.Add(_content);
        Controls.Add(_indicator);
        Controls.Add(_bar);
        foreach (var p in _steps) _content.Controls.Add(p);

        _bar.Height = Math.Max(UiScale.Px(64), _next.PreferredSize.Height + UiScale.Px(24));
        LayoutButtons();
        UpdateWrapWidth();
        ShowStep(0);
    }

    private Panel BuildStep(string title, string body)
    {
        var panel = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Visible = false
        };

        var flow = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top,
            Margin = new Padding(0)
        };
        panel.Controls.Add(flow);

        var lblTitle = NewWrappingLabel(title, Theme.Text,
            Theme.Ui(16F, FontStyle.Bold));
        lblTitle.Margin = new Padding(0, UiScale.Px(10), 0, UiScale.Px(16));
        flow.Controls.Add(lblTitle);

        if (body.Length > 0)
            flow.Controls.Add(NewWrappingLabel(body, Theme.TextSecondary));

        return panel;
    }

    /// <summary>自动高度的文字标签：宽度由 <see cref="UpdateWrapWidth"/> 约束，超过就换行而不是被裁掉。</summary>
    private Label NewWrappingLabel(string text, Color color, Font? font = null)
    {
        var lbl = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = color,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, UiScale.Px(12))
        };
        if (font != null) lbl.Font = font;
        _wrapping.Add(lbl);
        return lbl;
    }

    private void UpdateWrapWidth()
    {
        int width = Math.Max(UiScale.Px(240),
            _content.ClientSize.Width - _content.Padding.Horizontal - UiScale.Px(6));
        foreach (var lbl in _wrapping) lbl.MaximumSize = new Size(width, 0);
    }

    private void LayoutButtons()
    {
        int top = Math.Max(2, (_bar.ClientSize.Height - _next.Height) / 2);
        int right = _bar.ClientSize.Width - _pad;
        _next.Location = new Point(Math.Max(0, right - _next.Width), top);
        _skip.Location = new Point(Math.Max(0, _next.Left - _gap - _skip.Width), top);
        _back.Location = new Point(_pad, top);
    }

    private void ShowStep(int index)
    {
        _step = Math.Clamp(index, 0, _steps.Length - 1);
        for (int i = 0; i < _steps.Length; i++) _steps[i].Visible = i == _step;

        _indicator.Text = $"第 {_step + 1} / {_steps.Length} 步";
        _back.Enabled = _step > 0;
        _skip.Visible = _step < _steps.Length - 1;
        _next.Text = _step == _steps.Length - 1 ? "完成" : "下一步";
        LayoutButtons();

        if (_step == _steps.Length - 1 && !_applied) ApplyChoices();
    }

    internal void Next()
    {
        if (_step >= _steps.Length - 1)
        {
            Close();
            return;
        }
        ShowStep(_step + 1);
    }

    internal void Back() => ShowStep(_step - 1);

    /// <summary>把第 4 步的选择落到真实入口上，并把结果写进第 5 步。</summary>
    internal void ApplyChoices()
    {
        _applied = true;
        _results.Clear();

        string exe;
        try { exe = Path.GetFullPath(Environment.ProcessPath ?? Application.ExecutablePath); }
        catch (Exception) { exe = Application.ExecutablePath; }

        string desktop = DesktopLinkOverride ?? Shortcuts.DesktopLink;
        string start = StartMenuLinkOverride ?? Shortcuts.StartMenuLink;

        if (_chkDesktop.Checked) AddResult("桌面快捷方式", Shortcuts.Create(desktop, exe, null, out string m1), m1);
        if (_chkStart.Checked) AddResult("开始菜单条目", Shortcuts.Create(start, exe, null, out string m2), m2);
        if (_chkShell.Checked)
        {
            if (SkipShellMenuRegister)
            {
                _results.Add("• 右键菜单：已跳过（测试模式）");
            }
            else
            {
                try
                {
                    ShellMenu.Register(exe);
                    _results.Add("• 右键菜单：已注册");
                }
                catch (Exception ex)
                {
                    _results.Add("⚠ 右键菜单注册失败：" + ex.Message);
                }
            }
        }
        if (_results.Count == 0) _results.Add("• 本次没有创建任何入口，可随时在「工具 → 入口与集成」里补上。");

        _results.Add("");
        _results.Add("• " + EnvironmentCheck.SummaryLine());
        _results.Add("主界面常用操作：左上角「+ 添加到保险箱」添加文件；选中一行后可恢复、解密、改密、设置密保。");
        _results.Add("遇到问题：工具 → 导出诊断信息，把生成的文件发给开发者即可。");
        _doneBody.Text = string.Join("\n", _results);
    }

    private void AddResult(string name, bool ok, string message)
    {
        _results.Add((ok ? "• " : "⚠ ") + name + "：" + (ok ? "已就绪" : "失败（" + message + "）"));
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        MarkSeen();
        base.OnFormClosed(e);
    }
}
