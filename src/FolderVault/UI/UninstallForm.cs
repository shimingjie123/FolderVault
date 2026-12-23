using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-20：卸载与清理向导——把"删程序之前该做的事"做成五步清单。</summary>
internal sealed class UninstallForm : Form
{
    private readonly IVaultService _svc;
    private readonly UninstallState _state;

    private readonly CheckBox _chkJournals = NewCheck();
    private readonly CheckBox _chkLocks = NewCheck();
    private readonly CheckBox _chkMenu = NewCheck();
    private readonly CheckBox _chkShortcuts = NewCheck();
    private readonly CheckBox _chkTemp = NewCheck();
    private readonly CheckBox _chkData = NewCheck();

    private readonly Label _dataNote = new();
    private readonly UiButton _run = new();

    public bool ExitRequested { get; private set; }

    private UninstallForm(IVaultService svc)
    {
        _svc = svc;
        _state = Uninstall.Inspect(svc);

        Text = "卸载与清理向导";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(720, 560);
        MinimumSize = new Size(660, 520);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();
        AutoScroll = true;

        int y = 14;
        AddHeader(ref y, "删除 FolderVault 之前，建议按顺序完成下面几件事。\n" +
                         "勾选的项目会在点「开始清理」后执行；不勾选则保留现状。");

        AddStep(ref y, 1, _chkJournals, "处理未完成的恢复记录",
            _state.Journals.Count == 0
                ? "没有待处理的恢复记录。"
                : $"有 {_state.Journals.Count} 条操作中途被打断。清理程序前应先让它们收尾，否则文件可能停在临时状态。");
        _chkJournals.Checked = _state.Journals.Count > 0;

        AddStep(ref y, 2, _chkLocks, "解除全部防误删锁",
            _state.Locks == 0
                ? "没有登记的防误删锁。"
                : $"有 {_state.Locks} 个项目被锁定。卸载后它们会一直保持只读、无法删除，请在离开前解除。");
        _chkLocks.Checked = _state.Locks > 0;

        AddStep(ref y, 3, _chkMenu, "注销右键菜单与 .fvlock 打开方式",
            _state.MenuRegistered
                ? "当前已注册。注销后资源管理器右键不再出现 FolderVault 菜单，.fvlock 也不再关联本程序。"
                : "当前未注册，无需处理。");
        _chkMenu.Checked = _state.MenuRegistered;

        AddStep(ref y, 4, _chkShortcuts, "删除桌面与开始菜单快捷方式",
            _state.DesktopShortcut || _state.StartShortcut
                ? (_state.DesktopShortcut ? "桌面快捷方式存在。" : "") +
                  (_state.StartShortcut ? "开始菜单快捷方式存在。" : "")
                : "没有找到本程序的快捷方式。");
        _chkShortcuts.Checked = _state.DesktopShortcut || _state.StartShortcut;

        AddStep(ref y, 5, _chkTemp, "清理临时目录中的残留明文",
            _state.TempOpenDirs == 0
                ? "临时目录中没有打开过的明文副本。"
                : $"临时目录还有 {_state.TempOpenDirs} 个打开过的副本（%TEMP%\\FolderVault）。" +
                  "勾选后只删除可安全清理的部分，仍在被占用的会跳过。");
        _chkTemp.Checked = _state.TempOpenDirs > 0;

        AddStep(ref y, 0, _chkData, "删除 FolderVault 数据（配置、索引、日志、锁台账）",
            $"数据目录：{AppPaths.Root}（约 {Uninstall.SizeText(_state.DataBytes)}）。");
        _dataNote.Left = 52;
        _dataNote.Top = y;
        _dataNote.Width = 644;
        _dataNote.Height = 64;
        _dataNote.ForeColor = Theme.Danger;
        _dataNote.BackColor = Color.Transparent;
        _dataNote.Text = "删除后，保险箱里的 .fv 容器将永久无法解密；如需保留内容，请先在主界面全部恢复。\n" +
                         "此操作需要再次输入主密码确认。程序会在退出后自动删除数据目录。";
        Controls.Add(_dataNote);
        y += 68;

        _run.Text = "开始清理";
        _run.Kind = UiButtonKind.Primary;
        _run.AutoSize = false;
        _run.Width = 120;
        _run.Height = 36;
        _run.Left = 476;
        _run.Top = y + 6;
        _run.Click += (_, _) => RunPlan();

        var close = Theme.Button("关闭", UiButtonKind.Secondary, autoSize: false);
        close.Text = "关闭";
        close.Width = 92;
        close.Height = 36;
        close.Left = 604;
        close.Top = y + 6;
        close.DialogResult = DialogResult.Cancel;
        Controls.Add(_run);
        Controls.Add(close);
        CancelButton = close;
        ClientSize = new Size(720, y + 66);
        UiScale.Apply(this);
    }

    private static CheckBox NewCheck() => new()
    {
        AutoSize = false,
        Width = 22,
        Height = 22,
        Left = 24,
        BackColor = Color.Transparent
    };

    private void AddHeader(ref int y, string text)
    {
        var label = new Label
        {
            Left = 24,
            Top = y,
            Width = 656,
            Height = 52,
            Text = text,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent
        };
        Controls.Add(label);
        y += 58;
    }

    private void AddStep(ref int y, int number, CheckBox check, string title, string detail)
    {
        var head = new Label
        {
            Left = 52,
            Top = y,
            Width = 644,
            Height = 22,
            Text = number > 0 ? number.ToString(CultureInfo.InvariantCulture) + ". " + title : title,
            Font = Theme.Ui(9.5F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent
        };
        var body = new Label
        {
            Left = 52,
            Top = y + 22,
            Width = 644,
            Height = 36,
            Text = detail,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent
        };
        if (number > 0)
        {
            check.Left = 24;
            check.Top = y + 2;
            Controls.Add(check);
        }
        Controls.Add(head);
        Controls.Add(body);
        y += 66;
    }

    private void RunPlan()
    {
        var report = new StringBuilder();
        int failed = 0;

        if (_chkJournals.Checked && _state.Journals.Count > 0)
        {
            try
            {
                Cursor = Cursors.WaitCursor;
                var r = _svc.RecoverAll();
                string summary = "收尾 " + r.Recovered + " 项，冲突 " + r.Conflicts + " 项";
                report.AppendLine("• 恢复记录：" + (r.AnyActivity ? summary : "没有需要收尾的操作") +
                                  (r.Uncleaned.Count > 0 ? $"（{r.Uncleaned.Count} 个日志删不掉，稍后可重试）" : ""));
            }
            catch (Exception ex)
            {
                failed++;
                report.AppendLine("• 恢复记录：失败 —— " + ex.Message);
            }
            finally { Cursor = Cursors.Default; }
        }

        if (_chkLocks.Checked && _state.Locks > 0)
        {
            int ok = _svc.UnlockAllLocked(out int fail);
            failed += fail;
            report.AppendLine($"• 防误删锁：已解除 {ok} 个" + (fail > 0 ? $"，{fail} 个失败" : "") + "。");
        }

        if (_chkMenu.Checked)
        {
            try
            {
                ShellMenu.Unregister();
                report.AppendLine("• 右键菜单与 .fvlock 关联：已注销。");
            }
            catch (Exception ex)
            {
                failed++;
                report.AppendLine("• 右键菜单：注销失败 —— " + ex.Message);
            }
        }

        if (_chkShortcuts.Checked)
        {
            int removed = 0, bad = 0;
            foreach (string link in new[] { Shortcuts.DesktopLink, Shortcuts.StartMenuLink })
            {
                if (!Shortcuts.Exists(link)) continue;
                if (Shortcuts.Remove(link, out _)) removed++;
                else bad++;
            }
            failed += bad;
            report.AppendLine("• 快捷方式：已删除 " + removed + " 个" + (bad > 0 ? "，" + bad + " 个失败" : "") + "。");
        }

        if (_chkTemp.Checked)
        {
            int left = VaultService.CleanupLeftovers();
            report.AppendLine("• 临时残留：" + (left == 0 ? "已清理。" : "还有 " + left + " 个正在使用，稍后会自动清理。"));
        }

        DataRemovalApproved = false;
        if (_chkData.Checked)
        {
            string? pw = PasswordForm.AskPassword("确认删除数据",
                "删除配置与索引后，现有的 .fv / .fvlock 文件将永久无法解密。\n请输入主密码确认：");
            if (pw == null)
            {
                report.AppendLine("• 删除数据：已跳过（未输入密码）。");
            }
            else if (VaultService.TryUnlock(pw) == null)
            {
                failed++;
                report.AppendLine("• 删除数据：密码不正确，已跳过。");
            }
            else
            {
                DataRemovalApproved = true;
            }
        }

        string currentRoot = AppPaths.CustomRoot;
        string dataHint = currentRoot.Length > 0
            ? currentRoot + "（当前自定义数据位置）以及各盘根目录下可能遗留的 .fvaulthide-u-* 目录"
            : "各盘根目录下的 .fvaulthide-u-* 保险箱目录";
        string tail = (failed > 0 ? "\n有 " + failed + " 项失败，可修正后重试。\n" : "\n") +
                      "仍需手工处理：\n" +
                      "1) 结束本程序后删除程序文件/程序所在文件夹（本向导不会删程序文件）。\n" +
                      "2) 原目录中的 .fvlock 原位加密文件不会自动删除，请先「取消加密」恢复或手动处理。\n" +
                      "3) 配置与密钥删除后，保险箱容器将无法解密：" + dataHint + "（若确认不再需要且已备份，可一并删除）。";

        if (DataRemovalApproved)
        {
            // D04：此处只返回“用户已验证密码并选择删除数据”，由主界面先完成退出前临时副本询问与确认；
            // 若用户取消退出，则根本不生成清理计划，更不会在后台先跑删除脚本。
            report.AppendLine("• 删除数据：已确认密码；将在主程序确认退出后再执行，若取消退出则数据保留。");
            ExitRequested = true;
            DialogResult = DialogResult.OK;
            Close();
            return;
        }

        MessageBox.Show(this, report + tail, "清理结果", MessageBoxButtons.OK,
            failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>返回 (是否请求退出主程序, 是否已验证密码选择删除数据)。清理计划由 MainForm 在退出确认后创建。</summary>
    public static (bool ExitRequested, bool DataRemovalApproved) Run(IWin32Window? owner, IVaultService svc)
    {
        using var f = new UninstallForm(svc);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
        return (f.ExitRequested, f.ExitRequested && f.DataRemovalApproved);
    }

    private bool DataRemovalApproved { get; set; }
}
