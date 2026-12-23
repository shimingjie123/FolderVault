using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// Q-24：「入口与集成」状态页。把"右键菜单 / 桌面快捷方式 / 开始菜单"三件事集中到一处，
/// 明确显示当前状态，并提供一键修复，避免用户去猜注册表或找不到 exe。
/// </summary>
internal sealed class IntegrationForm : Form
{
    // 测试用：把快捷方式与右键菜单操作限制在临时目录 / 直接跳过（只在测试工程里赋值）
#pragma warning disable CS0649
    internal static string? DesktopLinkOverride;
    internal static string? StartMenuLinkOverride;
    internal static bool SkipShellMenuActions;
#pragma warning restore CS0649

    private readonly Label _shellStatus = new();
    private readonly Label _desktopStatus = new();
    private readonly Label _startStatus = new();
    private readonly Label _summary = new();
    private readonly UiButton _shellAction = new();
    private readonly UiButton _desktopAction = new();
    private readonly UiButton _startAction = new();

    internal string ShellStatusText => _shellStatus.Text;
    internal string DesktopStatusText => _desktopStatus.Text;
    internal string StartStatusText => _startStatus.Text;

    public IntegrationForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        Text = "FolderVault · 入口与集成";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 366);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        var title = new Label
        {
            Text = "从哪里打开 FolderVault",
            Left = 24,
            Top = 20,
            Width = 512,
            Height = 30,
            Font = Theme.Ui(15F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent
        };
        Controls.Add(title);

        var hint = new Label
        {
            Text = "三项入口互相独立，可以只留常用的。程序换了位置后，这里会显示「需要修复」。",
            Left = 24,
            Top = 54,
            Width = 512,
            Height = 36,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent
        };
        Controls.Add(hint);

        AddRow("右键菜单", _shellStatus, _shellAction, 106, ShellAction);
        Controls.Add(Separator(152));
        AddRow("桌面快捷方式", _desktopStatus, _desktopAction, 160, DesktopAction);
        Controls.Add(Separator(206));
        AddRow("开始菜单", _startStatus, _startAction, 214, StartAction);

        _summary.Left = 24;
        _summary.Top = 266;
        _summary.Width = 512;
        _summary.Height = 40;
        _summary.Font = Theme.Body;
        _summary.ForeColor = Theme.TextSecondary;
        _summary.BackColor = Color.Transparent;
        Controls.Add(_summary);

        var close = Theme.Button("关闭", UiButtonKind.Primary, autoSize: false);
        close.Left = 560 - 24 - 96;
        close.Top = 366 - 18 - 34;
        close.Width = 96;
        close.Height = 34;
        close.DialogResult = DialogResult.OK;
        Controls.Add(close);
        AcceptButton = close;
        CancelButton = close;

        RefreshStatus();
        UiScale.Apply(this, resizable: true);
    }

    private static Panel Separator(int top) => new()
    {
        Left = 24,
        Top = top,
        Width = 512,
        Height = 1,
        BackColor = Theme.Border
    };

    private void AddRow(string name, Label status, UiButton action, int top, EventHandler onClick)
    {
        var lbl = new Label
        {
            Text = name,
            Left = 24,
            Top = top + 6,
            Width = 108,
            Height = 22,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent
        };
        status.Left = 136;
        status.Top = top + 6;
        status.Width = 296;
        status.Height = 22;
        status.BackColor = Color.Transparent;
        action.AutoSize = false;
        action.Kind = UiButtonKind.Secondary;
        action.Left = 444;
        action.Top = top;
        action.Width = 92;
        action.Height = 34;
        action.Click += onClick;

        Controls.AddRange(new Control[] { lbl, status, action });
    }

    private static string ExePath()
    {
        try { return Path.GetFullPath(Environment.ProcessPath ?? Application.ExecutablePath); }
        catch (Exception) { return Application.ExecutablePath; }
    }

    private static string DesktopLink => DesktopLinkOverride ?? Shortcuts.DesktopLink;
    private static string StartLink => StartMenuLinkOverride ?? Shortcuts.StartMenuLink;

    /// <summary>重新读取三项入口的真实状态。</summary>
    internal void RefreshStatus()
    {
        string exe = ExePath();

        bool registered = false, shellRepair = false;
        try
        {
            registered = ShellMenu.IsRegistered();
            shellRepair = registered && ShellMenu.NeedsRepair(exe);
        }
        catch (Exception) { }

        if (!registered)
        {
            _shellStatus.Text = "未注册（右键菜单里没有 FolderVault）";
            _shellStatus.ForeColor = Theme.Warning;
            _shellAction.Text = "注册";
        }
        else if (shellRepair)
        {
            _shellStatus.Text = "需要修复（指向的程序已不是当前位置）";
            _shellStatus.ForeColor = Theme.Danger;
            _shellAction.Text = "修复";
        }
        else
        {
            _shellStatus.Text = "已注册";
            _shellStatus.ForeColor = Theme.Success;
            _shellAction.Text = "注销";
        }

        DescribeLink(_desktopStatus, _desktopAction, DesktopLink, exe, "桌面");
        DescribeLink(_startStatus, _startAction, StartLink, exe, "开始菜单");

        bool allReady = registered && !shellRepair &&
                        Shortcuts.PointsTo(DesktopLink, exe) && Shortcuts.PointsTo(StartLink, exe);
        _summary.Text = allReady
            ? "三项入口都已就绪。"
            : "还有入口没准备好，点右侧按钮即可补上；不补也不影响使用。";
    }

    private static void DescribeLink(Label status, UiButton action, string link, string exe, string where)
    {
        if (!Shortcuts.Exists(link))
        {
            status.Text = $"未创建（{where}里没有入口）";
            status.ForeColor = Theme.Warning;
            action.Text = "创建";
        }
        else if (!Shortcuts.PointsTo(link, exe))
        {
            status.Text = "需要修复（指向的程序已不是当前位置）";
            status.ForeColor = Theme.Danger;
            action.Text = "修复";
        }
        else
        {
            status.Text = "已创建";
            status.ForeColor = Theme.Success;
            action.Text = "删除";
        }
    }

    private void ShellAction(object? sender, EventArgs e)
    {
        if (SkipShellMenuActions) return;
        try
        {
            if (_shellAction.Text == "注销")
            {
                if (MessageBox.Show(this, "注销后，右键菜单里将不再出现 FolderVault。\n\n随时可以回到这里重新注册。",
                        "注销右键菜单", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    return;
                ShellMenu.Unregister();
            }
            else
            {
                ShellMenu.Register(ExePath());
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "操作失败：" + ex.Message, "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        RefreshStatus();
    }

    private void DesktopAction(object? sender, EventArgs e) => LinkAction(DesktopLink, _desktopAction.Text);
    private void StartAction(object? sender, EventArgs e) => LinkAction(StartLink, _startAction.Text);

    private void LinkAction(string link, string action)
    {
        string exe = ExePath();
        bool ok;
        string message;
        if (action == "删除")
        {
            ok = Shortcuts.Remove(link, out message);
        }
        else
        {
            ok = Shortcuts.Create(link, exe, null, out message);
        }

        if (!ok)
            MessageBox.Show(this, message, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
        RefreshStatus();
    }
}