using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>Q-19：防误删锁管理页——看清"锁过什么、锁了多久"，并批量解除。</summary>
internal sealed class LockManagerForm : Form
{
    private readonly IVaultService _svc;
    private readonly ListView _list = new();
    private readonly Label _summary = new();

    private LockManagerForm(IVaultService svc)
    {
        _svc = svc;
        Text = "防误删锁管理";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(760, 440);
        MinimumSize = new Size(620, 360);
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();
        BackColor = Color.White;

        _summary.Left = 14;
        _summary.Top = 12;
        _summary.Width = 730;
        _summary.Height = 38;
        _summary.ForeColor = Color.FromArgb(80, 80, 80);
        Controls.Add(_summary);

        _list.Left = 14;
        _list.Top = 54;
        _list.Width = 732;
        _list.Height = 320;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = true;
        _list.HideSelection = false;
        _list.Columns.Add("项目", 260);
        _list.Columns.Add("类型", 80);
        _list.Columns.Add("锁定时", 150);
        _list.Columns.Add("完整路径", 420);
        _list.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        _list.DoubleClick += (_, _) => Reveal();
        Controls.Add(_list);

        var buttons = new FlowLayoutPanel
        {
            Left = 14,
            Top = 384,
            Width = 732,
            Height = 40,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom
        };
        buttons.Controls.Add(MakeButton("定位", Reveal));
        buttons.Controls.Add(MakeButton("解除所选", UnlockSelected));
        buttons.Controls.Add(MakeButton("全部解除…", UnlockAll));

        var close = new Button
        {
            Text = "关闭",
            Width = 88,
            Height = 30,
            DialogResult = DialogResult.OK
        };
        buttons.Controls.Add(close);
        Controls.Add(buttons);
        AcceptButton = close;
        CancelButton = close;

        Load += (_, _) => Reload();
        UiScale.Apply(this);
    }

    private static Button MakeButton(string text, Action action)
    {
        var b = new Button { Text = text, Width = 92, Height = 30, Margin = new Padding(0, 0, 8, 0) };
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
                row.ForeColor = Color.Firebrick;
                row.SubItems[3].Text = e.Path + "   [已不存在]";
            }
            _list.Items.Add(row);
        }
        _list.EndUpdate();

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

    private void UnlockSelected()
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

        int ok = 0, failed = 0;
        foreach (var e in targets)
        {
            try
            {
                if (_svc.UnlockEntry(e)) ok++;
                else failed++;
            }
            catch (Exception) { failed++; }
        }

        Reload();
        MessageBox.Show(this, $"已解除 {ok} 个" + (failed > 0 ? $"，{failed} 个失败（可能权限不足或被占用）" : "") + "。",
            "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void UnlockAll()
    {
        if (_svc.LockedPaths.Count == 0) return;
        if (MessageBox.Show(this,
                $"解除全部 {_svc.LockedPaths.Count} 个防误删锁？\n\n卸载 FolderVault 前建议这样做。",
                "全部解除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        int ok = 0, failed = 0;
        Cursor = Cursors.WaitCursor;
        try
        {
            ok = _svc.UnlockAllLocked(out failed);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
        Reload();
        MessageBox.Show(this, $"已解除 {ok} 个" + (failed > 0 ? $"，{failed} 个失败" : "") + "。",
            "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public static void Show(IWin32Window? owner, IVaultService svc)
    {
        using var f = new LockManagerForm(svc);
        if (owner != null) f.ShowDialog(owner);
        else f.ShowDialog();
    }
}
