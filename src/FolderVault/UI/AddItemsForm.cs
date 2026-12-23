using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// A-10：主界面的一站式添加对话框——先选文件/文件夹，再选要做什么。
/// 文件选择用系统对话框（文件可多选、文件夹一次一个），拖进窗口也会进到这里。
/// </summary>
internal sealed class AddItemsForm : Form
{
    internal readonly record struct AddRequest(AddMode Mode, List<string> Paths);

    private readonly List<string> _paths = new();
    private readonly List<string> _skipped = new();
    private readonly List<Label> _wrap = new();
    private readonly UiListView _list = new();
    private readonly Label _count = new();
    private readonly Label _hint = new();
    private readonly UiButton _start = new();
    private readonly RadioButton _modeHide = new();
    private readonly RadioButton _modeProtect = new();
    private readonly RadioButton _modeLock = new();
    private AddRequest? _result;

    internal AddItemsForm(IReadOnlyList<string>? initial)
    {
        Text = "添加到保险箱";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(780, 660);
        Theme.ApplyForm(this);
        Icon = AppIcon.Get();
        AllowDrop = true;
        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
            Padding = new Padding(20, 16, 20, 14),
            BackColor = Theme.Bg
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 8; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles[3] = new RowStyle(SizeType.Percent, 100F);

        var title = new Label
        {
            Text = "添加到保险箱",
            AutoSize = true,
            Font = Theme.Ui(14F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 4)
        };

        var step1 = new Label
        {
            Text = "第 1 步 · 选择要处理的文件或文件夹",
            AutoSize = true,
            Font = Theme.Heading,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 12, 0, 6)
        };

        var pickRow = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0)
        };
        pickRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        pickRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var pickButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Dock = DockStyle.Fill,
            Margin = new Padding(0)
        };
        pickButtons.Controls.Add(SmallButton("添加文件…（可多选）", PickFiles));
        pickButtons.Controls.Add(SmallButton("添加文件夹…", PickFolder));
        pickButtons.Controls.Add(SmallButton("移除选中", RemoveSelected));
        pickButtons.Controls.Add(SmallButton("清空", ClearAll));

        _count.AutoSize = true;
        _count.ForeColor = Theme.TextSecondary;
        _count.Anchor = AnchorStyles.Right;
        _count.Margin = new Padding(8, 11, 0, 0);
        _count.Text = "共 0 项";

        pickRow.Controls.Add(pickButtons, 0, 0);
        pickRow.Controls.Add(_count, 1, 0);

        Theme.StyleList(_list, 28);
        _list.View = View.Details;
        _list.Dock = DockStyle.Fill;
        _list.FullRowSelect = true;
        _list.MultiSelect = true;
        _list.HideSelection = false;
        _list.GridLines = false;
        _list.Margin = new Padding(0, 4, 0, 4);
        _list.Columns.Add("名称", 250);
        _list.Columns.Add("类型", 80);
        _list.Columns.Add("位置", 400);
        _list.AllowDrop = true;
        _list.DragEnter += OnDragEnter;
        _list.DragDrop += OnDragDrop;
        _list.Resize += (_, _) => SizeColumns();

        _hint.AutoSize = true;
        _hint.ForeColor = Theme.TextMuted;
        _hint.Margin = new Padding(0, 2, 0, 8);
        _wrap.Add(_hint);

        var step2 = new Label
        {
            Text = "第 2 步 · 要对它们做什么？",
            AutoSize = true,
            Font = Theme.Heading,
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 10, 0, 4)
        };

        var options = new TableLayoutPanel
        {
            ColumnCount = 1,
            RowCount = 6,
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = new Padding(0)
        };
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        for (int i = 0; i < 6; i++) options.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        foreach (var radio in new[] { _modeHide, _modeProtect, _modeLock })
        {
            radio.AutoSize = true;
            radio.ForeColor = Theme.Text;
            radio.Font = Theme.Body;
            radio.BackColor = Color.Transparent;
            radio.Margin = new Padding(0, 4, 0, 0);
        }
        _modeHide.Text = "隐藏到保险箱（推荐）";
        _modeProtect.Text = "原地加密（给文件 / 文件夹加密码）";
        _modeLock.Text = "仅锁定防误删（不加密）";
        _modeHide.Checked = true;

        options.Controls.Add(_modeHide, 0, 0);
        options.Controls.Add(Describe("原位置不再有它；以后只在本窗口输入主密码才能打开或取回。"), 0, 1);
        options.Controls.Add(_modeProtect, 0, 2);
        options.Controls.Add(Describe("文件留在原来的文件夹，变成「名字.fvlock」，双击输密码查看。"), 0, 3);
        options.Controls.Add(_modeLock, 0, 4);
        options.Controls.Add(Describe("文件还在原处，但改不了、删不掉；适合怕手滑。"), 0, 5);

        var footer = new TableLayoutPanel
        {
            ColumnCount = 2,
            RowCount = 1,
            Dock = DockStyle.Fill,
            AutoSize = true,
            Margin = new Padding(0, 10, 0, 0)
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var guide = new LinkLabel
        {
            Text = "隐藏的文件在哪？怎么找回？",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            BackColor = Color.Transparent,
            LinkColor = Theme.Accent,
            ActiveLinkColor = Theme.AccentPressed,
            VisitedLinkColor = Theme.Accent,
            LinkBehavior = LinkBehavior.HoverUnderline,
            Margin = new Padding(0, 11, 0, 0)
        };
        guide.LinkClicked += (_, _) => GuideForm.Show(this, null);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0)
        };
        _start.Text = "开始处理（0 项）";
        _start.Kind = UiButtonKind.Primary;
        _start.MinimumSize = new Size(140, 34);
        _start.Margin = new Padding(0, 0, 8, 0);
        _start.Enabled = false;
        _start.Click += (_, _) => Accept();
        var cancel = Theme.Button("取消", UiButtonKind.Secondary);
        cancel.MinimumSize = new Size(88, 34);
        cancel.DialogResult = DialogResult.Cancel;
        actions.Controls.Add(_start);
        actions.Controls.Add(cancel);

        footer.Controls.Add(guide, 0, 0);
        footer.Controls.Add(actions, 1, 0);

        root.Controls.Add(title, 0, 0);
        root.Controls.Add(step1, 0, 1);
        root.Controls.Add(pickRow, 0, 2);
        root.Controls.Add(_list, 0, 3);
        root.Controls.Add(_hint, 0, 4);
        root.Controls.Add(step2, 0, 5);
        root.Controls.Add(options, 0, 6);
        root.Controls.Add(footer, 0, 7);
        Controls.Add(root);

        AcceptButton = _start;
        CancelButton = cancel;

        // 先按 DPI 换算整棵树，再填充列表：SizeColumns 用的是运行时实测宽度，
        // 反过来（先 SizeColumns 再 Apply）会让 ScaleExtras 把算好的列宽再乘一次，
        // 200% DPI 下「位置」列整列被挤到右边看不见。
        UiScale.Apply(this, resizable: true);
        MinimumSize = new Size(UiScale.Px(620), UiScale.Px(560));
        Resize += (_, _) =>
        {
            SizeColumns();
            UpdateWrapWidth();
        };

        if (initial != null)
        {
            _skipped.Clear();
            foreach (string p in initial)
                if (!TryAddPath(p, out string? error, false))
                    _skipped.Add(SkipLabel(p, error));
        }
        RefreshItems();
        UpdateWrapWidth();
    }

    internal int PathCount => _paths.Count;

    internal bool CanStart => _paths.Count > 0;

    internal AddMode SelectedMode =>
        _modeProtect.Checked ? AddMode.ProtectInPlace :
        _modeLock.Checked ? AddMode.LockOnly : AddMode.Hide;

    /// <summary>加入一项待处理路径。已存在/被父文件夹覆盖时视为成功（静默去重）。</summary>
    internal bool TryAddPath(string path, out string? error) => TryAddPath(path, out error, true);

    internal static AddRequest? Show(IWin32Window owner, IReadOnlyList<string>? initial)
    {
        using var form = new AddItemsForm(initial);
        return form.ShowDialog(owner) == DialogResult.OK ? form._result : null;
    }

    private Label Describe(string text)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            ForeColor = Theme.TextSecondary,
            BackColor = Color.Transparent,
            Margin = new Padding(22, 0, 0, 5)
        };
        _wrap.Add(label);
        return label;
    }

    private static UiButton SmallButton(string text, Action handler)
    {
        var b = Theme.Button(text, UiButtonKind.Secondary);
        b.MinimumSize = new Size(64, 32);
        b.Padding = new Padding(10, 0, 10, 0);
        b.Margin = new Padding(0, 2, 8, 2);
        b.Click += (_, _) => handler();
        return b;
    }

    private void PickFiles()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择要处理的文件",
            Multiselect = true,
            CheckFileExists = true,
            Filter = "所有文件 (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        AddMany(dlg.FileNames);
    }

    private void PickFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择要处理的文件夹（其中的全部内容会一起处理）",
            ShowNewFolderButton = false,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        AddMany(new[] { dlg.SelectedPath });
    }

    private void AddMany(IEnumerable<string> paths)
    {
        _skipped.Clear();
        int before = _paths.Count;
        foreach (string p in paths)
            if (!TryAddPath(p, out string? error, false))
                _skipped.Add(SkipLabel(p, error));

        if (_paths.Count != before) RefreshItems();
        else UpdateHint();
    }

    private void RemoveSelected()
    {
        var picked = _list.SelectedIndices.Cast<int>().OrderByDescending(i => i).ToList();
        if (picked.Count == 0) return;
        foreach (int i in picked)
            if (i >= 0 && i < _paths.Count)
                _paths.RemoveAt(i);
        _skipped.Clear();
        RefreshItems();
    }

    private void ClearAll()
    {
        if (_paths.Count == 0 && _skipped.Count == 0) return;
        _paths.Clear();
        _skipped.Clear();
        RefreshItems();
    }

    private void Accept()
    {
        if (!CanStart) return;
        _result = new AddRequest(SelectedMode, _paths.ToList());
        DialogResult = DialogResult.OK;
        Close();
    }

    private bool TryAddPath(string path, out string? error, bool refresh)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "路径为空。";
            return false;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim().Trim('"'));
            if (full.Length > 3)
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            error = "路径格式不正确。";
            return false;
        }

        if (AppPaths.IsVaultDirectoryPath(full))
        {
            error = "这是保险箱的存放目录（" +
                    (AppPaths.CustomRoot.Length > 0 ? AppPaths.CustomRoot : ".fvaulthide…") +
                    "），请不要直接把文件放进去。";
            return false;
        }
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            error = "路径不存在或已被移走。";
            return false;
        }
        if (_paths.Any(p => string.Equals(p, full, StringComparison.OrdinalIgnoreCase)))
            return true;
        if (_paths.Any(p => Directory.Exists(p) &&
                            full.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return true;

        // 先加了子项、后加父目录：父目录会连同子项一起处理，把已列出的子项并入父目录，避免同一份内容被处理两次
        if (Directory.Exists(full))
        {
            string prefix = full + Path.DirectorySeparatorChar;
            _paths.RemoveAll(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        _paths.Add(full);
        if (refresh) RefreshItems();
        return true;
    }

    private void RefreshItems()
    {
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (string p in _paths)
        {
            bool isDir = Directory.Exists(p);
            string name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            var row = new ListViewItem(name) { Tag = p };
            row.SubItems.Add(isDir ? "文件夹" : "文件");
            row.SubItems.Add(p);
            _list.Items.Add(row);
        }
        _list.EndUpdate();
        SizeColumns();

        _count.Text = "共 " + _paths.Count + " 项";
        _start.Text = "开始处理（" + _paths.Count + " 项）";
        _start.Enabled = _paths.Count > 0;
        UpdateHint();
    }

    private void UpdateHint()
    {
        _hint.ForeColor = Theme.TextMuted;
        if (_skipped.Count == 0)
        {
            _hint.Text = "提示：也可以直接把文件或文件夹拖进这个窗口；支持一次处理多项。";
            return;
        }

        _hint.ForeColor = Theme.Danger;
        string list = string.Join("；", _skipped.Take(3));
        if (_skipped.Count > 3) list += "…";
        _hint.Text = "已跳过 " + _skipped.Count + " 项：" + list;
    }

    private void SizeColumns()
    {
        if (_list.Columns.Count < 3) return;
        int width = _list.ClientSize.Width;
        if (width <= 40) return;

        int type = TextRenderer.MeasureText("文件夹", _list.Font).Width + 30;
        int name = Math.Max(TextRenderer.MeasureText("名称", _list.Font).Width + 110, width * 30 / 100);
        int location = Math.Max(120, width - name - type - 24);
        _list.Columns[0].Width = name;
        _list.Columns[1].Width = type;
        _list.Columns[2].Width = location;
    }

    private void UpdateWrapWidth()
    {
        int width = Math.Max(320, ClientSize.Width - 70);
        foreach (var label in _wrap) label.MaximumSize = new Size(width, 0);
    }

    private static string SkipLabel(string path, string? error)
    {
        string name;
        try
        {
            name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        catch (Exception)
        {
            name = path;
        }
        if (string.IsNullOrEmpty(name)) name = path;
        return name + "（" + (error ?? "无法添加") + "）";
    }

    private static void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        AddMany(paths.Where(p => !string.IsNullOrWhiteSpace(p)));
        _list.Focus();
    }
}
