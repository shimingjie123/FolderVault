using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Windows.Forms;
using FolderVault;

namespace FolderVault.Tests;

/// <summary>
/// 人工走查用：启动临时隔离数据目录下的主界面并截屏到 FOLDERVAULT_SHOTDIR。
/// 仅在 UiSmoke 以 --shots / --shots-empty 启动时执行，不参与常规冒烟断言。
/// </summary>
internal static class UiShots
{
    private const BindingFlags Flag = BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags SFlag = BindingFlags.NonPublic | BindingFlags.Static;

    public static void Run(bool empty)
    {
        string outDir = Environment.GetEnvironmentVariable("FOLDERVAULT_SHOTDIR") ?? "";
        if (outDir.Length == 0) return;
        Directory.CreateDirectory(outDir);

        if (empty)
        {
            string ed = Path.Combine(AppContext.BaseDirectory, "_shotdata", "empty_" + Guid.NewGuid().ToString("N")[..6]);
            string ev = Path.Combine(AppContext.BaseDirectory, "_shotdata", "evault_" + Guid.NewGuid().ToString("N")[..6]);
            Directory.CreateDirectory(ed);
            Directory.CreateDirectory(ev);
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", ed);
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", ev);
            var emptySvc = VaultService.Create("shot123456");
            using var emptyForm = new MainForm(emptySvc);
            ShowForm(emptyForm);
            Pump(1200);
            Capture(emptyForm, Path.Combine(outDir, "04-empty-onboarding.png"));
            return;
        }

        string data = Path.Combine(AppContext.BaseDirectory, "_shotdata", Guid.NewGuid().ToString("N")[..6]);
        string vaultRoot = Path.Combine(AppContext.BaseDirectory, "_shotdata", "vault_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);

        string src = Path.Combine(AppContext.BaseDirectory, "_shotdata", "src_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(src);

        string report = Path.Combine(src, "毕业论文终稿.docx");
        File.WriteAllText(report, "thesis draft");
        string idcard = Path.Combine(src, "身份证扫描件.pdf");
        File.WriteAllText(idcard, "id scan");
        string photos = Path.Combine(src, "毕业旅行照片");
        Directory.CreateDirectory(photos);
        File.WriteAllText(Path.Combine(photos, "合照.jpg"), "img");
        File.WriteAllText(Path.Combine(photos, "风景.jpg"), "img");
        string finance = Path.Combine(src, "2026年家庭财务表.xlsx");
        File.WriteAllText(finance, "sheet");
        string plan = Path.Combine(src, "项目计划书.docx");
        File.WriteAllText(plan, "plan");
        string cert = Path.Combine(src, "资格证书");
        Directory.CreateDirectory(cert);
        File.WriteAllText(Path.Combine(cert, "扫描件.pdf"), "cert");
        string backup = Path.Combine(src, "旧手机备份.zip");
        File.WriteAllText(backup, "zip");

        var svc = VaultService.Create("shot123456");
        var h1 = svc.Hide(report);
        if (!h1.Ok) throw new Exception("hide failed: " + h1.Message);
        var h2 = svc.Hide(photos);
        if (!h2.Ok) throw new Exception("hide failed: " + h2.Message);
        var p1 = svc.ProtectInPlace(idcard);
        if (!p1.Ok) throw new Exception("protect failed: " + p1.Message);
        var p2 = svc.ProtectInPlace(finance);
        if (!p2.Ok) throw new Exception("protect failed: " + p2.Message);

        var lr1 = FileLock.Lock(plan);
        if (!lr1.Ok) throw new Exception("lock failed: " + lr1.Message);
        svc.RegisterLock(plan, false, lr1.OriginalAttributes);
        var lr2 = FileLock.Lock(cert);
        if (!lr2.Ok) throw new Exception("lock failed: " + lr2.Message);
        svc.RegisterLock(cert, true, lr2.OriginalAttributes);

        foreach (var it in svc.Items)
        {
            if (it.OriginalPath.EndsWith("毕业论文终稿.docx", StringComparison.OrdinalIgnoreCase))
                svc.SetNote(it, "导师批注版，别误删");
            else if (it.OriginalPath.EndsWith("身份证扫描件.pdf", StringComparison.OrdinalIgnoreCase))
                svc.SetNote(it, "常用证件");
        }
        svc.RefreshLockLedger();

        using var form = new MainForm(svc);
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(30, 30);
        ShowForm(form);
        Pump(1800);

        var list = (ListView)typeof(MainForm).GetField("_list", Flag)!.GetValue(form)!;

        // 1）全部项目：选中一条隐藏项，看动态主按钮/状态栏
        if (list.Items.Count > 0)
        {
            list.SelectedItems.Clear();
            list.Items[0].Selected = true;
            list.Items[0].Focused = true;
        }
        Pump(400);
        Capture(form, Path.Combine(outDir, "01-main-all.png"));
        CaptureScreen(form, Path.Combine(outDir, "01b-main-screen.png"));

        // 2）点击「防误删锁定」总览卡筛选
        var kindField = typeof(MainForm).GetField("_kindFilter", Flag)!;
        kindField.SetValue(form, MainRowFilter.Locked);
        Invoke(form, "RefreshList", false);
        Pump(500);
        if (list.Items.Count > 0)
        {
            list.SelectedItems.Clear();
            list.Items[0].Selected = true;
            list.Items[0].Focused = true;
        }
        Pump(250);
        Capture(form, Path.Combine(outDir, "02-filter-locked.png"));

        // 3）锁定项右键菜单（弹出层单独截，合并到一张）
        var rowMenu = (ContextMenuStrip)typeof(MainForm).GetField("_rowMenu", Flag)!.GetValue(form)!;
        if (list.Items.Count > 0)
        {
            var item = list.Items[0];
            var rowRect = list.GetItemRect(item.Index);
            var pt = list.PointToScreen(new Point(rowRect.Left + 180, rowRect.Top + rowRect.Height / 2));
            rowMenu.Show(pt);
            Pump(500);
            CaptureMenu(form, rowMenu, Path.Combine(outDir, "03-context-menu-locked.png"));
            rowMenu.Close();
            Pump(200);
        }

        // 4）密码保护筛选 + 选中一条
        kindField.SetValue(form, MainRowFilter.Protected);
        Invoke(form, "RefreshList", false);
        Pump(400);
        if (list.Items.Count > 0)
        {
            list.SelectedItems.Clear();
            list.Items[0].Selected = true;
            list.Items[0].Focused = true;
        }
        Pump(250);
        Capture(form, Path.Combine(outDir, "05-filter-protected.png"));

        // 5）搜索无结果空态
        var search = (UiTextBox)typeof(MainForm).GetField("_search", Flag)!.GetValue(form)!;
        kindField.SetValue(form, MainRowFilter.All);
        search.Text = "找不到的项目xyz";
        Invoke(form, "RefreshList", false);
        Pump(400);
        Capture(form, Path.Combine(outDir, "06-search-empty.png"));

        // 6）最小尺寸下的布局检查
        kindField.SetValue(form, MainRowFilter.All);
        search.Text = "";
        Invoke(form, "RefreshList", false);
        form.Size = form.MinimumSize;
        Pump(500);
        Capture(form, Path.Combine(outDir, "07-min-size.png"));
        form.Size = new Size(1096, 719);
        Pump(300);

        // 清理临时样本（解除锁以便删除）
        foreach (var le in svc.LockedPaths.ToList())
        {
            try { svc.UnlockEntry(le); } catch { }
        }
    }

    private static void ShowForm(MainForm form)
    {
        form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(30, 30);
        form.Show();
        form.Activate();
        Pump(300);
    }

    private static void Invoke(object target, string name, params object?[] args)
    {
        var m = target.GetType().GetMethods(Flag).First(x => x.Name == name && x.GetParameters().Length == args.Length);
        m.Invoke(target, args);
    }

    private static void Pump(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static void Capture(Form form, string path)
    {
        form.Refresh();
        Application.DoEvents();
        var bounds = form.Bounds;
        using var bmp = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppArgb);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(path, ImageFormat.Png);
        Console.WriteLine("[SHOT] " + path + " form=" + bounds);
    }

    private static void CaptureScreen(Form form, string path)
    {
        var bounds = form.Bounds;
        using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
        bmp.Save(path, ImageFormat.Png);
    }

    private static void CaptureMenu(Form form, ContextMenuStrip menu, string path)
    {
        form.Refresh();
        Application.DoEvents();
        using var bmp = new Bitmap(form.Width, form.Height, PixelFormat.Format32bppArgb);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        int mx = menu.Left - form.Left;
        int my = menu.Top - form.Top;
        using (var mb = new Bitmap(menu.Width, menu.Height, PixelFormat.Format32bppArgb))
        {
            menu.DrawToBitmap(mb, new Rectangle(0, 0, menu.Width, menu.Height));
            using var g = Graphics.FromImage(bmp);
            g.DrawImage(mb, mx, my);
        }
        bmp.Save(path, ImageFormat.Png);
        Console.WriteLine("[SHOT] " + path + " menu=" + menu.Bounds + " at " + mx + "," + my);
    }
}