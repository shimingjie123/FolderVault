using System.Drawing;
using System.Security.Cryptography;
using System.Windows.Forms;

namespace FolderVault;

internal sealed class MainForm : Form
{
    private VaultService _svc;
    private readonly ListView _list = new();
    private readonly ToolStripStatusLabel _statusLabel = new();
    private readonly ToolStripStatusLabel _qaLink = new();
    private readonly System.Windows.Forms.Timer _idle = new() { Interval = 5 * 60 * 1000 };
    private bool _busy;

    public MainForm(VaultService svc)
    {
        _svc = svc;

        Text = "FolderVault · 文件夹保险箱";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        ClientSize = new Size(940, 540);
        MinimumSize = new Size(780, 420);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 9F);
        Icon = AppIcon.Get();

        BuildList();
        BuildToolbar();
        BuildStatus();
        BuildMenu();

        KeyPreview = true;
        MouseMove += (_, _) => Touch();
        KeyDown += (_, _) => Touch();
        _list.MouseMove += (_, _) => Touch();
        _list.KeyDown += (_, _) => Touch();
        _list.SelectedIndexChanged += (_, _) => Touch();

        FormClosing += OnFormClosing;

        _idle.Tick += (_, _) => LockNow();
        _idle.Start();

        Shown += (_, _) =>
        {
            FitToWorkingArea();
            SizeColumns();
        };
        RefreshList();
    }

    /// <summary>避免高 DPI 下默认窗口大于屏幕工作区，导致底部按钮或边缘不可见。</summary>
    private void FitToWorkingArea()
    {
        var area = Screen.FromControl(this).WorkingArea;
        int maxWidth = Math.Max(600, area.Width - 24);
        int maxHeight = Math.Max(360, area.Height - 24);
        if (Width <= maxWidth && Height <= maxHeight) return;

        Size = new Size(Math.Min(Width, maxWidth), Math.Min(Height, maxHeight));
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    // ---------- UI ----------

    private void BuildList()
    {
        _list.Dock = DockStyle.Fill;
        _list.View = View.Details;
        _list.FullRowSelect = true;
        _list.MultiSelect = false;
        _list.GridLines = false;
        _list.HideSelection = false;
        _list.Columns.Add("名称", 220);
        _list.Columns.Add("类型", 70);
        var sizeColumn = _list.Columns.Add("大小", 90, HorizontalAlignment.Right);
        sizeColumn.TextAlign = HorizontalAlignment.Center;
        _list.Columns.Add("原位置", 380);
        _list.Columns.Add("隐藏时间", 140);
        _list.DoubleClick += (_, _) => OpenSelected();
        _list.KeyDown += OnListKeyDown;
        _list.Resize += (_, _) => SizeColumns();
        Controls.Add(_list);
        SizeColumns();
    }

    /// <summary>按可用宽度分配列宽，避免高 DPI 或窄窗口下表头被截断。</summary>
    private void SizeColumns()
    {
        if (_list.Columns.Count < 5) return;
        int width = _list.ClientSize.Width;
        if (width <= 20) return;

        int typeW = Math.Max(
            TextRenderer.MeasureText("类型", _list.Font).Width,
            TextRenderer.MeasureText("文件夹 · 密码", _list.Font).Width) + 24;
        int sizeW = TextRenderer.MeasureText("大小", _list.Font).Width + 72;
        int timeW = Math.Max(
            TextRenderer.MeasureText("隐藏时间", _list.Font).Width,
            TextRenderer.MeasureText("2026-11-29 23:59", _list.Font).Width) + 24;
        int nameMin = TextRenderer.MeasureText("名称", _list.Font).Width + 80;
        int origMin = TextRenderer.MeasureText("原位置", _list.Font).Width + 100;

        int remaining = Math.Max(160, width - typeW - sizeW - timeW - 20);
        int nameW = Math.Max(nameMin, remaining * 35 / 100);
        int origW = Math.Max(origMin, remaining - nameW);

        int overflow = nameW + typeW + sizeW + origW + timeW - width;
        if (overflow > 0) origW = Math.Max(80, origW - overflow);

        _list.Columns[0].Width = nameW;
        _list.Columns[1].Width = typeW;
        _list.Columns[2].Width = sizeW;
        _list.Columns[3].Width = origW;
        _list.Columns[4].Width = timeW;
    }

    private void BuildToolbar()
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(12, 10, 12, 10),
            Margin = new Padding(0),
            BackColor = Color.FromArgb(248, 248, 248)
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var normal = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            WrapContents = false,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        normal.Controls.Add(ActionButton("打开", OpenSelected));
        normal.Controls.Add(ActionButton("恢复原位", RestoreSelected));
        normal.Controls.Add(ActionButton("刷新", RefreshList));

        // 危险操作单独放在右侧，避免和日常操作误点
        var danger = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        danger.Controls.Add(ActionButton("移除失效记录", PurgeMissingRecord));
        danger.Controls.Add(ActionButton("彻底删除", DeleteSelected));
        if (danger.Controls.Count > 0)
            danger.Controls[danger.Controls.Count - 1].Margin = new Padding(0, 2, 0, 2);

        bar.Controls.Add(normal, 0, 0);
        bar.Controls.Add(danger, 1, 0);
        Controls.Add(bar);
    }

    private static Button ActionButton(string text, Action handler)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(88, 32),
            Margin = new Padding(0, 2, 8, 2),
            FlatStyle = FlatStyle.System
        };
        b.Click += (_, _) => handler();
        return b;
    }

    private void BuildStatus()
    {
        var strip = new StatusStrip { SizingGrip = false };
        _statusLabel.Text = "";

        _qaLink.Text = "未设置密保问题，点击设置";
        _qaLink.ToolTipText = "打开「设置密保问题」窗口";
        _qaLink.IsLink = true;
        _qaLink.Visible = false;
        _qaLink.Click += (_, _) => ConfigureSecurityQuestions();

        strip.Items.Add(_statusLabel);
        strip.Items.Add(new ToolStripStatusLabel { Spring = true });
        strip.Items.Add(_qaLink);
        Controls.Add(strip);
    }

    private void BuildMenu()
    {
        var menu = new MenuStrip();

        var file = new ToolStripMenuItem("文件(&F)");
        file.DropDownItems.Add("刷新(&R)", null, (_, _) => RefreshList());
        file.DropDownItems.Add("立即锁定(&L)", null, (_, _) => LockNow());
        file.DropDownItems.Add("打开数据目录(&D)", null, (_, _) => OpenDataFolder());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("退出(&X)", null, (_, _) => Close());

        var act = new ToolStripMenuItem("操作(&A)");
        act.DropDownItems.Add("打开(&O)", null, (_, _) => OpenSelected());
        act.DropDownItems.Add("取消加密 / 恢复原位(&R)", null, (_, _) => RestoreSelected());
        act.DropDownItems.Add("彻底删除(&D)", null, (_, _) => DeleteSelected());
        act.DropDownItems.Add("移除失效记录(&M)", null, (_, _) => PurgeMissingRecord());
        act.DropDownItems.Add(new ToolStripSeparator());
        act.DropDownItems.Add("复制原路径(&C)", null, (_, _) => CopyPath());

        var tools = new ToolStripMenuItem("工具(&T)");
        tools.DropDownItems.Add("注册右键菜单(&G)", null, (_, _) => RegisterMenu());
        tools.DropDownItems.Add("注销右键菜单(&U)", null, (_, _) => UnregisterMenu());
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add("修改主密码(&P)", null, (_, _) => ChangePassword());
        tools.DropDownItems.Add("设置/更新密保问题(&S)", null, (_, _) => ConfigureSecurityQuestions());
        tools.DropDownItems.Add("从容器重建索引(&B)", null, (_, _) => RebuildIndex());
        tools.DropDownItems.Add(new ToolStripSeparator());
        tools.DropDownItems.Add("导出配置恢复副本(&E)…", null, (_, _) => ExportConfigBackup());
        tools.DropDownItems.Add("打开恢复日志目录(&J)", null, (_, _) => OpenJournalFolder());

        var help = new ToolStripMenuItem("帮助(&H)");
        help.DropDownItems.Add("使用说明(&H)", null, (_, _) => ShowHelp());
        help.DropDownItems.Add("关于(&A)", null, (_, _) => ShowAbout());

        menu.Items.AddRange(new ToolStripItem[] { file, act, tools, help });
        Controls.Add(menu);
        MainMenuStrip = menu;
    }

    private void Touch()
    {
        if (_busy) return;
        _idle.Stop();
        _idle.Start();
    }

    /// <summary>退出前让用户决定是否保留仍打开的临时明文副本，避免吞掉未保存的编辑。</summary>
    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_busy) return; // 后台操作失败触发的自动退出不打断

        var open = VaultService.ListOwnOpenDirs();
        if (open.Count > 0)
        {
            string list = string.Join("\n", open.Take(5));
            if (open.Count > 5) list += "\n…";

            var choice = MessageBox.Show(
                $"仍有 {open.Count} 个打开的临时明文副本：\n\n{list}\n\n" +
                "退出后会自动删除这些副本；如果其中还有未保存的修改（例如仍在编辑器里改），这些修改会丢失。\n\n" +
                "是：保留副本并退出（可稍后手动删除）\n" +
                "否：删除副本并退出\n" +
                "取消：返回程序",
                "FolderVault", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button1);

            if (choice == DialogResult.Cancel)
            {
                e.Cancel = true;
                return;
            }
            if (choice == DialogResult.Yes)
            {
                VaultService.KeepOpenDirs(open);
                return;
            }
        }

        VaultService.CleanupLeftovers();
    }

    private void RunBusy(string text, Action work)
    {
        _busy = true;
        _idle.Stop();
        try
        {
            BusyForm.Run(this, text, work);
        }
        finally
        {
            _busy = false;
            Touch();
        }
    }

    /// <summary>可取消的后台操作；返回 false 表示用户取消。</summary>
    private bool RunBusyCancellable(string text, Action<CancellationToken, IProgress<string>> work)
    {
        _busy = true;
        _idle.Stop();
        try
        {
            return BusyForm.RunCancellable(this, text, work);
        }
        finally
        {
            _busy = false;
            Touch();
        }
    }

    /// <summary>闲置超时后清屏并重新验证密码。</summary>
    private void LockNow()
    {
        _idle.Stop();
        if (_busy) { _idle.Start(); return; }

        Audit.Log("lock", "idle");
        _list.Items.Clear();
        _statusLabel.Text = "已锁定";
        _qaLink.Visible = false;

        string? pwd = PasswordForm.AskUnlock("已闲置 5 分钟，请重新输入主密码。",
            VaultService.TryGetSecurityQuestionIds(out _), out bool recoveryRequested);
        if (recoveryRequested)
        {
            var recovered = SecurityQuestionsForm.TryRecoverPassword();
            if (recovered == null) { Close(); return; }

            _svc.Forget();
            _svc = recovered;
            RefreshList();
            _idle.Start();
            return;
        }
        if (pwd == null) { Close(); return; }

        VaultService? svc = null;
        try
        {
            BusyForm.Run(this, "正在解锁…", () => svc = VaultService.TryUnlock(pwd));
        }
        catch (Exception ex)
        {
            MessageBox.Show("解锁失败：" + ex.Message, "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }

        if (svc == null)
        {
            MessageBox.Show("密码不正确，程序将退出。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
            return;
        }

        _svc.Forget(); // 抹掉旧密钥
        _svc = svc;
        RefreshList();
        _idle.Start();
    }

    // ---------- 数据 ----------

    private void RefreshList()
    {
        string? refreshError = null;
        try
        {
            // 必须重读磁盘：另一个 --hide 进程可能刚提交了新记录。
            // 索引锁等待上限是 3 秒（见 RefreshFromDisk），配合等待光标，避免看起来像卡死。
            UseWaitCursor = true;
            _svc.RefreshFromDisk();
        }
        catch (Exception ex)
        {
            refreshError = ex.Message;
        }
        finally
        {
            UseWaitCursor = false;
        }

        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var it in _svc.Items.OrderByDescending(x => x.HiddenAt))
        {
            var row = new ListViewItem(it.Name) { Tag = it };
            string type = it.IsDirectory ? "文件夹" : "文件";
            if (it.Protected) type += " · 密码";
            row.SubItems.Add(type);
            row.SubItems.Add(it.IsDirectory ? FormatSize(it.Size) + "*" : FormatSize(it.Size));
            row.SubItems.Add(it.OriginalPath);
            row.SubItems.Add(it.HiddenAt.ToString("yyyy-MM-dd HH:mm"));
            if (!File.Exists(it.ContainerPath))
            {
                row.ForeColor = Color.Firebrick;
                row.SubItems[3].Text = it.OriginalPath + "   [容器缺失]";
            }
            _list.Items.Add(row);
        }
        _list.EndUpdate();

        if (refreshError != null)
        {
            _statusLabel.Text = "刷新失败：" + refreshError;
            if (Visible) Error("刷新失败：" + refreshError);
        }
        else
        {
            _statusLabel.Text = $"共 {_svc.Items.Count} 项 · 已解锁";
        }

        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
    }

    private VaultItem? Selected()
    {
        if (_list.SelectedItems.Count == 0) return null;
        return _list.SelectedItems[0].Tag as VaultItem;
    }

    private static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "—";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{v:0} {units[i]}" : $"{v:0.0} {units[i]}";
    }

    // ---------- 动作 ----------

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { OpenSelected(); e.Handled = true; }
        else if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
        else if (e.KeyCode == Keys.F5) { RefreshList(); e.Handled = true; }
    }

    private void OpenSelected()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!EnsureContainerPresent(item, "打开")) return;

        string path = "";
        bool isDir = false;

        try
        {
            RunBusy("正在解密并打开…", () =>
            {
                path = _svc.Open(item, out bool d);
                isDir = d;
            });
            _svc.Launch(path, isDir);
            _statusLabel.Text = "已打开：" + item.Name + "（临时副本，退出后会清理）";
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "打开"));
        }
    }

    private void RestoreSelected()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!EnsureIndexReady()) return;
        if (!EnsureContainerPresent(item, "恢复")) return;

        if (MessageBox.Show(item.Protected
                    ? $"取消加密「{item.Name}」？\n\n会还原为原文件，并删除 .fvlock：\n{item.OriginalPath}"
                    : $"把「{item.Name}」放回原位？\n\n{item.OriginalPath}",
                item.Protected ? "取消加密" : "恢复原位",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        Cursor = Cursors.WaitCursor;
        try
        {
            RestoreResult? result = null;
            bool completed = RunBusyCancellable("正在解密并还原…",
                (ct, _) => result = _svc.Restore(item, ct));
            if (!completed)
            {
                _statusLabel.Text = "已取消恢复";
                Info("已取消恢复。容器与索引保持原样，未写入半截明文。");
                return;
            }

            RefreshList();
            bool renamed = result != null &&
                           !string.Equals(result.Path, item.OriginalPath, StringComparison.OrdinalIgnoreCase);
            _statusLabel.Text = renamed ? "已恢复（原位置占用，已改名）" : "已恢复：" + item.Name;

            if (renamed)
            {
                // 自动改名是防覆盖的正确答案，但用户容易以为"恢复失败了"或"覆盖了原文件"
                Info("已恢复，但原位置已有同名项目，所以放到了：\n" + result!.Path +
                     "\n\n原同名项目没有被覆盖。确认内容无误后，可以自行改名或移动。");
            }
            else if (result != null && result.Warnings.Count > 0)
            {
                Info("已恢复，但有以下需要注意的事项：\n\n" + string.Join("\n", result.Warnings.Distinct()));
            }
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "恢复"));
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private void DeleteSelected()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!EnsureIndexReady()) return;
        if (!EnsureContainerPresent(item, "删除")) return;

        if (MessageBox.Show(item.Protected
                    ? $"确定彻底删除「{item.Name}」的密码保护文件？\n\n.fvlock 将进入回收站，数据不会恢复到原位置。" +
                      "\n误删可在回收站把它还原，再用「从容器重建索引」找回。"
                    : $"确定彻底删除「{item.Name}」？\n\n它将进入回收站，不会回到原位置。" +
                      "\n误删可在回收站把 .fv 还原，再用「从容器重建索引」找回。",
                "彻底删除", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        try
        {
            // 送回收站可能等待 shell，且要拿全局操作锁：放后台并显示进度，避免窗口假死
            RunBusy("正在删除到回收站…", () => _svc.DeleteForever(item));
            RefreshList();
            _statusLabel.Text = "已删除：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "删除"));
        }
    }

    /// <summary>
    /// 索引不可用时，恢复/删除/改密一定会失败。先讲清原因并给出重建入口，
    /// 而不是让用户反复点、反复吃同一个错误。
    /// </summary>
    private bool EnsureIndexReady()
    {
        string? why = _svc.IndexMissing
            ? "索引文件缺失（可能被删除，或所在磁盘当前不可用）。"
            : _svc.IndexDamaged
                ? "索引文件已损坏，且没有可用备份。"
                : _svc.IndexUnreadable
                    ? "索引文件当前无法读取（权限不足或被其他程序占用）。"
                    : null;
        if (why == null) return true;

        var choice = MessageBox.Show(
            why + "\n\n在索引恢复前，恢复/删除/移除记录/改密都会失败；容器本身仍然安全。\n\n" +
            "要现在用「工具 → 从容器重建索引」恢复列表吗？",
            "索引不可用", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button1);
        if (choice == DialogResult.Yes) RebuildIndex();
        return false;
    }

    /// <summary>
    /// 容器不在了就别等底层抛异常：先讲清原因，再给两个能执行的下一步。
    /// 返回 false 表示本次操作不应继续。
    /// </summary>
    private bool EnsureContainerPresent(VaultItem item, string action)
    {
        if (File.Exists(item.ContainerPath)) return true;

        var choice = MessageBox.Show(
            $"{action}无法继续：这个项目的容器文件已经找不到了。\n\n{item.ContainerPath}\n\n" +
            "常见原因：容器被移动/改名，或所在磁盘（移动硬盘、网络盘）当前没有接回。\n\n" +
            "· 如果只是挪走了：放回原处后点「刷新」；\n" +
            "· 如果确认丢失：可以移除这条失效记录（只删记录，不删任何文件）。\n\n" +
            "现在要移除这条失效记录吗？",
            "容器文件缺失", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (choice != DialogResult.Yes) return false;

        try
        {
            RunBusy("正在移除失效记录…", () => _svc.PurgeMissing(item));
            RefreshList();
            _statusLabel.Text = "已移除失效记录：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "移除失效记录"));
        }
        return false;
    }

    /// <summary>容器确认丢失时清除索引孤儿记录；不删除任何现有文件。</summary>
    private void PurgeMissingRecord()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        if (!EnsureIndexReady()) return;

        if (File.Exists(item.ContainerPath))
        {
            Info("该项目的容器文件仍然存在，不能按失效记录移除。\n\n" +
                 "如需删除，请使用「彻底删除」或「恢复原位」。");
            return;
        }

        if (MessageBox.Show(
                $"确认移除「{item.Name}」的失效索引记录？\n\n" +
                "程序会再次确认容器确实不存在且所在磁盘已就绪。\n" +
                "此操作只移除列表记录，不会删除任何现有文件。",
                "移除失效记录", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        try
        {
            // 需要确认卷就绪并拿全局操作锁，放后台避免 UI 冻结
            RunBusy("正在移除失效记录…", () => _svc.PurgeMissing(item));
            RefreshList();
            _statusLabel.Text = "已移除失效记录：" + item.Name;
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "移除失效记录"));
        }
    }

    private void CopyPath()
    {
        var item = Selected();
        if (item == null) { Info("请先选中一项。"); return; }
        try { Clipboard.SetText(item.OriginalPath); _statusLabel.Text = "已复制原路径。"; }
        catch (Exception) { }
    }

    private void ConfigureSecurityQuestions()
    {
        if (_svc.SecurityQuestionsConfigured &&
            MessageBox.Show("密保问题已设置。重新设置会让旧答案立即失效，但不会影响保险箱数据。\n\n继续？",
                "设置密保问题", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        SecurityQuestionsForm.ShowSetup(this, _svc);
        _qaLink.Visible = !_svc.SecurityQuestionsConfigured;
    }

    private void ChangePassword()
    {
        if (!EnsureIndexReady()) return;
        string? np = PasswordForm.AskSetPassword();
        if (np == null) return;

        // 先把"有容器找不到"摆到台面上：改密不会修复它们，但用户往往以为改密能顺带救回来
        int missing = _svc.Items.Count(x => !File.Exists(x.ContainerPath));
        if (missing > 0 &&
            MessageBox.Show(
                $"有 {missing} 个容器文件当前找不到。\n\n" +
                "改密只会轮换能找到的容器；这些记录会保留，但不会因此恢复。\n\n" +
                "建议先接回相关磁盘（或移除失效记录）再改密。仍要继续吗？",
                "有容器缺失", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        if (MessageBox.Show(
                "修改主密码会轮换数据密钥，并重加密所有磁盘上的保险箱容器。\n\n" +
                "请务必先接回所有曾用于存放保险箱的磁盘（包括移动硬盘、U 盘、外接盘）。\n" +
                "某个磁盘离线时，它上面的容器可能被永久留在旧密钥下而无法再解密。\n\n" +
                "确认所有相关磁盘都已接回并继续？",
                "修改主密码", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
            return;

        List<string> warnings = new();
        try
        {
            bool completed = RunBusyCancellable("正在轮换数据密钥并重加密全部容器…",
                (ct, progress) => warnings = _svc.ChangePassword(np, progress, ct));
            if (!completed)
            {
                Info("已取消改密。部分容器可能已用新密钥写入。\n\n" +
                     "程序将退出；请使用原主密码重新启动，程序会自动完成剩余收尾。");
                Close();
                return;
            }

            string msg = "主密码已修改。数据密钥已轮换，旧密码连同旧配置副本都无法再解密现有容器。\n\n" +
                         "请在安全位置更新你的配置备份。";
            if (warnings.Count > 0)
                msg += "\n\n注意：\n" + string.Join("\n", warnings.Distinct().Take(5));
            Info(msg);
        }
        catch (Exception ex)
        {
            string extra = File.Exists(RotationManifest.FilePath)
                ? "\n\n轮换尚未完成。程序将退出；请使用原主密码重新启动，程序会自动继续收尾。"
                : "";
            Error(ErrorGuide.Explain(ex, "修改主密码") + extra);
            if (File.Exists(RotationManifest.FilePath)) Close();
        }
    }

    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    private void RebuildIndex()
    {
        if (MessageBox.Show("扫描所有固定磁盘的保险箱目录，从容器里恢复索引记录？\n\n已有记录不会重复添加。",
                "重建索引", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        RebuildResult? result = null;
        try
        {
            bool completed = BusyForm.RunCancellable(this, "正在扫描容器并从容器头恢复索引…",
                (ct, progress) => result = _svc.RebuildFromContainers(ct, progress));

            RefreshList();
            if (!completed)
            {
                _statusLabel.Text = "已取消索引重建";
                Info("已取消。已扫描的合法容器仍可从容器重建，不会影响容器本身。");
                return;
            }

            string msg = $"扫描 {result!.Scanned} 个容器，恢复 {result.Added} 条记录。";
            if (result.Skipped > 0) msg += $"\n已在索引中的容器：{result.Skipped} 个。";
            if (result.Corrupt > 0) msg += $"\n损坏或元数据非法、已跳过：{result.Corrupt} 个。";
            if (!result.Persisted) msg += "\n\n警告：索引持久化失败，重启后这些记录可能再次丢失，请检查磁盘。";
            Info(msg);
        }
        catch (OperationCanceledException)
        {
            Info("已取消索引重建。");
        }
        catch (Exception ex)
        {
            Error(ErrorGuide.Explain(ex, "重建索引"));
        }
    }

    private void RegisterMenu()
    {
        try
        {
            ShellMenu.Register(ExePath);
            Info("右键菜单已注册，共 4 项：\n\n" +
                 "· 隐藏到保险箱（FolderVault）\n" +
                 "· 加密文件/文件夹（需要主密码）\n" +
                 "· 锁定防误删（FolderVault）\n" +
                 "· 解除防误删锁定（FolderVault）\n\n" +
                 ".fvlock 双击即可输入主密码查看；右键它选「取消加密（恢复原文件）」可以还原。\n\n" +
                 "Windows 11 的右键菜单收在「显示更多选项」里，或按 Shift+F10 直接呼出经典菜单。");
        }
        catch (Exception ex)
        {
            Error("注册失败：" + ex.Message);
        }
    }

    private void UnregisterMenu()
    {
        try
        {
            ShellMenu.Unregister();
            Info("右键菜单已注销。");
        }
        catch (Exception ex)
        {
            Error("注销失败：" + ex.Message);
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            AppPaths.EnsureRoot();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + AppPaths.Root + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error("打开失败：" + ex.Message);
        }
    }

    private void OpenJournalFolder()
    {
        try
        {
            AppPaths.EnsureRoot();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + AppPaths.JournalDir + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Error("打开失败：" + ex.Message);
        }
    }

    private void ExportConfigBackup()
    {
        if (!File.Exists(AppPaths.ConfigFile))
        {
            Error("配置文件不存在，无法导出。");
            return;
        }

        using var dlg = new SaveFileDialog
        {
            Title = "导出配置恢复副本",
            FileName = "FolderVault-config-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".json",
            Filter = "JSON 配置|*.json|所有文件|*.*",
            DefaultExt = "json"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            // 在全局锁内导出：避免改密轮换进行中导出到旧配置/旧包裹密钥
            Store.WithGlobalLock(TimeSpan.FromSeconds(10), () =>
            {
                if (!File.Exists(AppPaths.ConfigFile))
                    throw new IOException("配置文件在导出前被移走或不复存在。");
                File.Copy(AppPaths.ConfigFile, dlg.FileName, true);
            });
            Audit.Log("config", "export-ok");
            Info("配置恢复副本已导出。\n\n它只包含用主密码包裹的数据密钥，不包含容器本体，也不包含明文数据。" +
                 "\n请把它和主密码分开保管；拿到副本的人仍需要主密码才能解密。" +
                 "\n恢复时还需各磁盘 .fvaulthide 下的 .fv 容器，请一并备份。");
        }
        catch (Exception ex)
        {
            Audit.Log("config", "export-fail|" + ex.GetType().Name);
            Error("导出失败：" + ex.Message);
        }
    }

    private void ShowHelp()
    {
        MessageBox.Show(
            "1) 隐藏：在资源管理器里右键文件/文件夹 →「显示更多选项」→「隐藏到保险箱（FolderVault）」，输入密码后即可。\n\n" +
            "2) 查看：本窗口列出所有已隐藏项；点「刷新」会重新读取磁盘索引，可看到其他进程刚隐藏的项目。\n\n" +
            "3) 打开：选中后点「打开」或双击，文件会被解到临时目录并用默认程序打开；临时目录仅当前用户可读，退出程序后会清理。\n\n" +
            "4) 恢复：选中后点「恢复原位」，文件回到原来的位置（同名已存在时会自动加序号，绝不覆盖新文件）；原 ACL/所有者会尝试恢复，EFS 加密项目在隐藏时会被拒绝。\n\n" +
            "5) 删除：彻底删除会送进回收站，不会回到原位置。\n\n" +
            "6) 找回：忘记主密码时，可在解锁框点「使用密保问题找回」；前提是之前设置过密保问题。" +
            "密保问题是父亲、母亲、自己的名字，答案支持中文。未设置时，可点击主界面底部状态栏的「未设置密保问题，点击设置」" +
            "或使用「工具 → 设置/更新密保问题」。密保答案可能被离线猜测，安全性低于主密码。\n\n" +
            "7) 加密文件/文件夹（不隐藏）：右键 →「加密文件/文件夹（需要主密码）」。原位置会变成同名的 .fvlock 文件，" +
            "文件夹也一样（加密后不再是文件夹）。双击 .fvlock 输入主密码即可查看；" +
            "右键它 →「取消加密（恢复原文件）」可还原，同样需要主密码。同名已存在时自动改名，不覆盖。\n\n" +
            "8) 防误删锁定：右键文件/文件夹 →「锁定防误删（FolderVault）」。锁定期间内容为只读，" +
            "不能修改、新建、删除、重命名或移出；需要修改时右键 →「解除防误删锁定（FolderVault）」。" +
            "仅支持 NTFS 磁盘，文件夹内会出现一个隐藏锁标记。\n\n" +
            "注意：保险箱内数据是加密的；既忘记主密码又未设置密保问题时无法恢复。重要文件请额外备份。\n" +
            "旧版本容器没有保存 ACL；还原时会明确提示，而不是静默放宽权限。",
            "使用说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static string SelfSha256()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            using var fs = File.OpenRead(exe);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch (Exception)
        {
            return "(无法读取自身文件)";
        }
    }

    private void ShowAbout()
    {
        MessageBox.Show(
            "FolderVault " + Application.ProductVersion + "\n\n" +
            "本地文件夹保险箱：隐藏即移出原位并 AES-256 加密，只有输入主密码才能取回。\n\n" +
            "数据目录：" + AppPaths.Root + "\n" +
            "审计日志：同目录下 audit.log\n\n" +
            "程序 SHA256（仅用于完整性提示，不构成身份认证）：\n" + SelfSha256() + "\n\n" +
            "本程序未做 Authenticode 代码签名。自算哈希和同包附带的 .sha256 只能说明文件有没有被改动，" +
            "不能证明来源可信；被替换过的程序也能显示一个自算哈希。\n" +
            "请只从可信来源获取发布包，并使用与安装包不同的独立渠道（代码仓库 tag、签名过的 release notes 等）" +
            "公布的哈希做比对。",
            "关于", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static void Info(string text) =>
        MessageBox.Show(text, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private void Error(string text) =>
        MessageBox.Show(text, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
}
