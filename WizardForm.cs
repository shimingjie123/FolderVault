using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-24：首次启动向导。只展示一次（写 firstrun.done 标记），分 5 步讲清
/// 「能做什么 / 主密码注意事项 / 留后路 / 怎么打开 / 已经准备好了」。
/// 全部用大白话，不出现"容器/台账/KDF"之类的术语。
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
    private readonly Label _indicator = new();
    private readonly Button _back = new();
    private readonly Button _next = new();
    private readonly Button _skip = new();
    private readonly CheckBox _chkDesktop = new();
    private readonly CheckBox _chkStart = new();
    private readonly CheckBox _chkShell = new();
    private readonly Label _doneBody = new();
    private readonly List<string> _results = new();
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
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Text = "FolderVault · 新手引导";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 430);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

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
                "• 建议 12 位以上，混用大小写、数字和符号；别用生日、手机号、姓名拼音\n" +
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

        // 第 4 步的勾选项
        Panel entry = _steps[3];
        _chkDesktop.Text = "在桌面创建快捷方式（双击就能打开主界面）";
        _chkStart.Text = "添加到开始菜单";
        _chkShell.Text = "注册右键菜单（右键文件或文件夹 → FolderVault）";
        foreach (var (chk, top) in new[] { (_chkDesktop, 92), (_chkStart, 122), (_chkShell, 152) })
        {
            chk.Left = 28;
            chk.Top = top;
            chk.Width = 500;
            chk.Height = 24;
            chk.Checked = true;
            entry.Controls.Add(chk);
        }
        var note = new Label
        {
            Text = "右键菜单和快捷方式都会跟着程序走：以后把程序挪了位置，会自动修正指向。\n" +
                   "想改随时可以在「工具 → 入口与集成」里调整。",
            Left = 28,
            Top = 192,
            Width = 504,
            Height = 70,
            ForeColor = Color.FromArgb(90, 90, 90)
        };
        entry.Controls.Add(note);

        // 第 5 步的结果区
        _doneBody.Left = 28;
        _doneBody.Top = 76;
        _doneBody.Width = 504;
        _doneBody.Height = 220;
        _doneBody.ForeColor = Color.FromArgb(60, 60, 60);
        _steps[4].Controls.Add(_doneBody);

        _indicator.Left = 28;
        _indicator.Top = 14;
        _indicator.Width = 200;
        _indicator.Height = 20;
        _indicator.ForeColor = Color.FromArgb(120, 120, 120);
        Controls.Add(_indicator);

        _back.Text = "上一步";
        _back.Left = 28;
        _back.Top = 384;
        _back.Width = 96;
        _back.Height = 32;
        _back.Click += (_, _) => Back();

        _next.Text = "下一步";
        _next.Left = 436;
        _next.Top = 384;
        _next.Width = 96;
        _next.Height = 32;
        _next.Click += (_, _) => Next();

        _skip.Text = "跳过";
        _skip.Left = 330;
        _skip.Top = 384;
        _skip.Width = 96;
        _skip.Height = 32;
        _skip.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { _back, _next, _skip });
        foreach (var p in _steps) Controls.Add(p);

        ShowStep(0);
    }

    private static Panel BuildStep(string title, string body)
    {
        var panel = new Panel { Left = 0, Top = 0, Width = 560, Height = 370, Visible = false };

        var lblTitle = new Label
        {
            Text = title,
            Left = 28,
            Top = 40,
            Width = 504,
            Height = 30,
            Font = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 30, 30)
        };
        panel.Controls.Add(lblTitle);

        if (body.Length > 0)
        {
            var lblBody = new Label
            {
                Text = body,
                Left = 28,
                Top = 78,
                Width = 504,
                Height = 280,
                ForeColor = Color.FromArgb(60, 60, 60)
            };
            panel.Controls.Add(lblBody);
        }
        return panel;
    }

    private void ShowStep(int index)
    {
        _step = Math.Clamp(index, 0, _steps.Length - 1);
        for (int i = 0; i < _steps.Length; i++) _steps[i].Visible = i == _step;

        _indicator.Text = $"第 {_step + 1} / {_steps.Length} 步";
        _back.Enabled = _step > 0;
        _skip.Visible = _step < _steps.Length - 1;
        _next.Text = _step == _steps.Length - 1 ? "完成" : "下一步";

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
