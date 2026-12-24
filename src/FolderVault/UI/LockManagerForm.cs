using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-19：防误删锁管理页——看清"锁过什么、锁了多久"，并批量解除。</summary>
internal sealed class LockManagerForm : Form
{
    private readonly IVaultService _svc;
    private readonly UiListView _list = new();
    private readonly Label _summary = new();
    private readonly Label _emptyState = new();

    private LockManagerForm(IVaultService svc)
    {
        _svc = svc;
        Text = "防误删锁管理";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 460);
        MinimumSize = new Size(620, 380);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();

        _summary.Left = 16;
        _summary.Top = 14;
        _summary.Width = 728;
        _summary.Height = 40;
        _summary.Font = Theme.Body;
        _summary.ForeColor = Theme.TextSecondary;
        _summary.BackColor = Color.Transparent;
        _summary.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_summary);

        _list.Left = 16;
        _list.Top = 62;
        _list.Width = 728;
        _list.Height = 336;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = true;
        _list.HideSelection = false;
        Theme.StyleList(_list, 28);
        _list.Columns.Add("项目", 260);
        _list.Columns.Add("类型", 80);
        _list.Columns.Add("锁定时", 150);
        _list.Columns.Add("完整路径", 420);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _list.DoubleClick += (_, _) => Reveal();
        _list.Resize += (_, _) => FitColumns();
        Controls.Add(_list);

        _emptyState.Text = "暂无防误删锁";
        _emptyState.Font = Theme.Body;
        _emptyState.ForeColor = Theme.TextMuted;
        _emptyState.BackColor = Theme.Surface;
        _emptyState.TextAlign = ContentAlignment.MiddleCenter;
        _emptyState.Bounds = _list.Bounds;
        _emptyState.Anchor = _list.Anchor;
        _emptyState.Visible = false;
        Controls.Add(_emptyState);
        _emptyState.BringToFront();

        int bottomTop = 460 - 16 - 34;
        var buttons = new FlowLayoutPanel
        {
            Left = 16,
            Top = bottomTop,
            Width = 600,
            Height = 34,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
        };
        buttons.Controls.Add(MakeButton("定位", Reveal));
        buttons.Controls.Add(MakeButton("解除所选", UnlockSelected));
        buttons.Controls.Add(MakeButton("全部解除…", UnlockAll, UiButtonKind.Danger));
        Controls.Add(buttons);

        var close = Theme.Button("关闭", UiButtonKind.Secondary, autoSize: false);
        close.Size = new Size(88, 34);
        close.Left = 760 - 16 - 88;
        close.Top = bottomTop;
        close.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        close.DialogResult = DialogResult.OK;
        Controls.Add(close);
        close.BringToFront();
        AcceptButton = close;
        CancelButton = close;

        Load += (_, _) => Reload();
        UiScale.Apply(this);
    }

    private void FitColumns()
    {
        int w = _list.ClientSize.Width;
        if (w < 200 || _list.Columns.Count < 4) return;
        int c1 = UiScale.Px(72);
        int c2 = UiScale.Px(136);
        int c0 = Math.Max(UiScale.Px(180), (int)(w * 0.32));
        _list.Columns[0].Width = c0;
        _list.Columns[1].Width = c1;
        _list.Columns[2].Width = c2;
        _list.Columns[3].Width = Math.Max(UiScale.Px(160), w - c0 - c1 - c2 - 4);
    }

    private static UiButton MakeButton(string text, Action action, UiButtonKind kind = UiButtonKind.Secondary)
    {
        var b = Theme.Button(text, kind, autoSize: false);
        b.Size = new Size(96, 34);
        b.Margin = new Padding(0, 0, 8, 0);
        b.Click += (_, _) => action();
        return b;
    }

    private void Reload()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        var entries = _svc.LockedPaths.OrderByDescending(e => e.LockedAt).ToList();
        foreach (var e in entries)
        {
            var row = new ListViewItem(Path.GetFileName(e.Path.TrimEnd('\\'))) { Tag = e };
            row.SubItems.Add(e.IsDirectory ? "文件夹" : "文件");
            row.SubItems.Add(e.LockedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            row.SubItems.Add(e.Path);
            if (!File.Exists(e.Path) && !Directory.Exists(e.Path))
            {
                row.ForeColor = Theme.RowMissing;
                row.SubItems[3].Text = e.Path + (VaultService.IsLockTargetOffline(e.Path) ? "   [磁盘暂不可用]" : "   [已不存在]");
            }
            _list.Items.Add(row);
        }
        _list.EndUpdate();
        FitColumns();
        _list.Visible = entries.Count > 0;
        _emptyState.Visible = entries.Count == 0;
        if (_emptyState.Visible) _emptyState.BringToFront();

        _summary.Text = entries.Count == 0
            ? "当前没有登记任何防误删锁。\n在「+ 添加到保险箱 → 仅锁定防误删」或右键菜单锁定后会出现在这里。"
            : $"共登记 {entries.Count} 个防误删锁。解除前这些项目不能被修改、重命名或删除。\n" +
              "卸载 FolderVault 前请先在这里全部解除，否则它们会一直保持锁定。";
    }

    private List<LockEntry> SelectedEntries() =>
        _list.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as LockEntry)
            .Where(e => e != null)
            .Select(e => e!)
            .ToList();

    private void Reveal()
    {
        var first = SelectedEntries().FirstOrDefault();
        if (first == null) return;
        try
        {
            if (File.Exists(first.Path))
                Process.Start("explorer.exe", "/select,\"" + first.Path + "\"");
            else if (Directory.Exists(first.Path))
                Process.Start("explorer.exe", "\"" + first.Path + "\"");
            else
                MessageBox.Show(this, "这个项目已经不存在了，可以从台账移除。", "FolderVault",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "无法打开资源管理器：" + ex.Message, "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private async void UnlockSelected()
    {
        var targets = SelectedEntries();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "请先选中要解除的项目。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this, "解除选中的 " + targets.Count + " 个防误删锁？\n\n解除后这些项目可以被修改或删除。",
                "解除防误删锁", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        // P-C：逐项解除需要拿全局锁并读写台账，放到后台可取消任务，界面保持响应。
        var svc = _svc;
        int ok = 0, failed = 0;
        var problems = new List<string>();
        bool completed = await BusyForm.RunCancellableAsync(this, "正在解除防误删锁…", (ct, progress) =>
        {
            int done = 0;
            foreach (var e in targets)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report($"正在解除防误删锁 {++done}/{targets.Count}：{Path.GetFileName(e.Path.TrimEnd('\\'))}");
                try
                {
                    if (svc is VaultService vs)
                    {
                        var outcome = vs.UnlockEntryDetailed(e);
                        if (outcome.Success && outcome.LedgerSynced) ok++;
                        else
                        {
                            failed++;
                            problems.Add(Path.GetFileName(e.Path.TrimEnd('\\')) + " —— " +
                                         (outcome.Message.Length > 0 ? outcome.Message : "解除未完成"));
                        }
                    }
                    else if (svc.UnlockEntry(e)) ok++;
                    else failed++;
                }
                catch (Exception ex)
                {
                    failed++;
                    problems.Add(Path.GetFileName(e.Path.TrimEnd('\\')) + " —— " + ex.Message);
                }
            }
        });

        Reload();
        string extra = _svc is VaultService vsCur && vsCur.LastLockOperationMessage.Length > 0 ? "\n" + vsCur.LastLockOperationMessage : "";
        string detail = problems.Count > 0 ? "\n" + string.Join("\n", problems.Distinct().Take(5)) : "";
        MessageBox.Show(this,
            (!completed ? $"已取消：已解除 {ok} 个，其余 {Math.Max(0, targets.Count - ok)} 个保持原锁定。" :
                $"已解除/处理 {ok} 个" + (failed > 0 ? $"，{failed} 个未完成（磁盘离线、权限不足或占用，台账已保留）" : "") + "。") +
            extra + detail,
            "FolderVault", MessageBoxButtons.OK,
            !completed || failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    private async void UnlockAll()
    {
        if (_svc.LockedPaths.Count == 0) return;
        if (MessageBox.Show(this,
                $"解除全部 {_svc.LockedPaths.Count} 个防误删锁？\n\n卸载 FolderVault 前建议这样做。",
                "全部解除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        int ok = 0, failed = 0;
        bool completed = false;
        try
        {
            completed = await BusyForm.RunCancellableAsync(this, "正在解除全部防误删锁…", (ct, progress) =>
            {
                ok = _svc.UnlockAllLocked(out failed, progress, ct);
            });
        }
        catch (Exception ex)
        {
            Reload();
            MessageBox.Show(this, "批量解除未完成（台账未按不完整结果覆盖）：" + ex.Message,
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        string bulkExtra = _svc is VaultService vsBulk && vsBulk.LastLockOperationMessage.Length > 0 ? "\n" + vsBulk.LastLockOperationMessage : "";
        bool needReview = _svc is VaultService vsReview && vsReview.LastUnlockOutcomes.Any(o => o.NeedsReview);
        Reload();
        MessageBox.Show(this,
            (!completed ? "批量解除已取消：" : "") + $"已解除 {ok} 个" +
            (failed > 0 ? $"，{failed} 个未完成/未处理" : "") + "。" + bulkExtra,
            "FolderVault", MessageBoxButtons.OK, !completed || failed > 0 || needReview ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    public static void Show(IWin32Window? owner, IVaultService svc)
    {
        using var f = new LockManagerForm(svc);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}