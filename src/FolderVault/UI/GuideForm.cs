using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

/// <summary>
/// A-10：给第一次用的人看的图文说明——隐藏的文件去哪了、怎么取回、找不到时怎么办。
/// 入口：主界面空列表引导卡、状态栏「怎么找回？」、帮助菜单、添加对话框。
/// </summary>
internal sealed class GuideForm : Form
{
    private readonly Action? _addNow;
    private readonly List<Label> _wrap = new();
    private bool _launchAdd;

    internal GuideForm(Action? addNow)
    {
        _addNow = addNow;

        Text = "FolderVault · 藏哪了、怎么找回";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Theme.ApplyForm(this);
        Font = Theme.Ui(10F);
        Icon = AppIcon.Get();

        Rectangle work = Screen.PrimaryScreen?.WorkingArea
                         ?? new Rectangle(Point.Empty, SystemInformation.PrimaryMonitorSize);
        int w = Math.Min(760, (int)(work.Width * 0.85));
        int h = Math.Min(640, (int)(work.Height * 0.85));
        ClientSize = new Size(w, h);

        var body = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Theme.Bg,
            Padding = new Padding(28, 20, 24, 12)
        };

        var stack = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = Theme.Bg
        };
        stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        int row = 0;
        AddRow(stack, ref row, new Label
        {
            Text = "隐藏的文件在哪？怎么找回？",
            AutoSize = true,
            Font = Theme.Ui(16F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 0, 0, 8)
        });
        AddRow(stack, ref row, WrapLabel(
            "先看这一页，大部分疑问这里都有答案。下面的按钮名称和主窗口里的一致。", 9.5F,
            Theme.TextMuted, new Padding(0, 0, 0, 4)));

        AddSection(stack, ref row, "一、隐藏的文件在哪里？",
            "· 就在 FolderVault 主界面的列表里：解锁后看到的每一行，就是一个被藏起来的文件或文件夹。\n" +
            "· 原位置（例如 D:\\工作\\报告.docx）已经没有了，所以在资源管理器里搜不到——这是正常的。\n" +
            "· 磁盘上还有一份加密数据包，放在 " + AppPaths.VaultLocationHint() + "。" +
            "它是解密唯一的来源，请不要手动删除、改名或移动。\n" +
            "· 如果你用的是「原地加密」：文件没有被藏起来，只是变成同目录下的「名字.fvlock」。");

        AddSection(stack, ref row, "二、怎么取回（恢复原位）—— 4 步",
            "1. 打开 FolderVault，输入主密码解锁。\n" +
            "2. 在列表里找到它：顶部搜索框输入名字的一部分即可筛选；点列标题可以排序。\n" +
            "3. 选中那一行（按住 Ctrl 可多选，一起恢复），点窗口下方「恢复原位」。\n" +
            "4. 确认后等待进度条走完：文件回到原来的文件夹。如果那里已有同名文件，不会覆盖，" +
            "会存成「名字 (2)」。\n" +
            "取回成功后，这一行会从列表消失——这是「已经还回去了」，不是丢了。");

        AddSection(stack, ref row, "三、只想看看内容（不取回）",
            "· 双击那一行或点「打开」：会解密到临时文件夹，并用默认程序打开。\n" +
            "· 在临时副本上修改不会写回保险箱；需要长期修改，请先「恢复原位」。\n" +
            "· 退出程序时会问保留还是删除临时副本；编辑器里还有未保存内容时选「保留」。");

        AddSection(stack, ref row, "四、列表里找不到它？",
            "· 先点「刷新」（F5）：别的窗口或用右键菜单刚藏的文件，需要刷新后才出现。\n" +
            "· 看看顶部搜索框是不是还留着筛选词，清空它。\n" +
            "· 这一行是红色的「[容器缺失]」：加密数据包不在原来的磁盘上。接回移动硬盘 / 修复盘符后" +
            "点「刷新」；确认永久丢失，可选中后「移除失效记录」（只删记录，不删文件）。\n" +
            "· 列表整个是空的或提示索引损坏：工具 →「从容器重建索引」。\n" +
            "· 从别的电脑拷来的 .fvlock：工具 →「扫描并登记 .fvlock」。");

        AddSection(stack, ref row, "五、三件不要做的事",
            "· 不要手动删除 / 改名 .fvaulthide* 目录和里面的 .fv 文件。\n" +
            "· 不要把 .fv / .fvlock 交给「清理软件」，也不要让网盘「按需下载」把它截断。\n" +
            "· 忘记主密码时：解锁窗口点「用恢复密钥找回」或「使用密保问题找回」；" +
            "两者都没设置就无法解密。重要文件请另外备份。");

        body.Controls.Add(stack);

        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Bottom,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(28, 12, 24, 16),
            BackColor = Theme.Surface
        };
        bar.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Border);
            e.Graphics.DrawLine(pen, 0, 0, bar.Width, 0);
        };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var note = new Label
        {
            Text = "提示：本页随时可以在「帮助」菜单重新打开。",
            AutoSize = true,
            ForeColor = Theme.TextMuted,
            BackColor = Color.Transparent,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 11, 0, 0)
        };

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            Margin = new Padding(0)
        };
        if (_addNow != null)
        {
            var tryNow = Theme.Button("现在选文件试试…", UiButtonKind.Primary);
            tryNow.MinimumSize = new Size(140, 34);
            tryNow.Margin = new Padding(0, 0, 8, 0);
            tryNow.Click += (_, _) =>
            {
                _launchAdd = true;
                DialogResult = DialogResult.OK;
                Close();
            };
            actions.Controls.Add(tryNow);
        }

        var ok = Theme.Button("知道了", _addNow == null ? UiButtonKind.Primary : UiButtonKind.Secondary);
        ok.MinimumSize = new Size(96, 34);
        ok.DialogResult = DialogResult.OK;
        ok.Margin = new Padding(0);
        actions.Controls.Add(ok);

        bar.Controls.Add(note, 0, 0);
        bar.Controls.Add(actions, 1, 0);

        Controls.Add(body);
        Controls.Add(bar);

        AcceptButton = ok;
        CancelButton = ok;

        UiScale.Apply(this);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimumSize = new Size(UiScale.Px(560), UiScale.Px(420));
        Resize += (_, _) => UpdateWrapWidth();
        UpdateWrapWidth();
    }

    /// <summary>打开引导页；addNow 非空时底部多一个「现在选文件试试…」。</summary>
    internal static void Show(IWin32Window owner, Action? addNow)
    {
        using var form = new GuideForm(addNow);
        form.ShowDialog(owner);
        if (form._launchAdd) addNow?.Invoke();
    }

    private static void AddRow(TableLayoutPanel table, ref int row, Control control)
    {
        table.RowCount = row + 1;
        table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        table.Controls.Add(control, 0, row);
        row++;
    }

    private void AddSection(TableLayoutPanel stack, ref int row, string title, string text)
    {
        AddRow(stack, ref row, new Label
        {
            Text = title,
            AutoSize = true,
            Font = Theme.Ui(11F, FontStyle.Bold),
            ForeColor = Theme.Text,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 18, 0, 6)
        });
        AddRow(stack, ref row, WrapLabel(text, 9.5F, Theme.TextSecondary, new Padding(0, 0, 0, 2)));
    }

    private Label WrapLabel(string text, float size, Color color, Padding margin)
    {
        var label = new Label
        {
            Text = text,
            AutoSize = true,
            Font = Theme.Ui(size),
            ForeColor = color,
            BackColor = Color.Transparent,
            Margin = margin
        };
        _wrap.Add(label);
        return label;
    }

    private void UpdateWrapWidth()
    {
        int width = Math.Max(320, ClientSize.Width - 90);
        foreach (var label in _wrap) label.MaximumSize = new Size(width, 0);
    }
}
