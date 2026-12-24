using System.Reflection;
using System.Windows.Forms;
using FolderVault;

namespace FolderVault.Tests;

/// <summary>
/// 主界面「三类保护统一列表」回归：
/// 隐藏 / 密码保护 / 防误删锁定都能在主列表看到、筛选、识别徽标，并生成对应的右键菜单。
/// </summary>
internal static class MainRowsSmoke
{
    private const BindingFlags Flag = BindingFlags.NonPublic | BindingFlags.Instance;

    public static void Run(IVaultService svc, string src, Action<string, bool> check)
    {
        string dir = Path.Combine(src, "uirows");
        Directory.CreateDirectory(dir);

        string hiddenFile = Path.Combine(dir, "统一列表-隐藏.txt");
        File.WriteAllText(hiddenFile, "hidden");
        string protectedFile = Path.Combine(dir, "统一列表-加密.txt");
        File.WriteAllText(protectedFile, "protected");
        string lockedFile = Path.Combine(dir, "统一列表-锁定.txt");
        File.WriteAllText(lockedFile, "locked");
        string lockedDir = Path.Combine(dir, "统一列表-锁定目录");
        Directory.CreateDirectory(lockedDir);
        File.WriteAllText(Path.Combine(lockedDir, "inner.txt"), "inner");

        var h = svc.Hide(hiddenFile);
        var p = svc.ProtectInPlace(protectedFile);
        var lr1 = FileLock.Lock(lockedFile);
        var lr2 = FileLock.Lock(lockedDir);
        check("统一列表前置：隐藏成功", h.Ok);
        check("统一列表前置：原地加密成功", p.Ok);
        check("统一列表前置：文件锁定成功", lr1.Ok);
        check("统一列表前置：文件夹锁定成功", lr2.Ok);
        if (!lr1.Ok || !lr2.Ok) return;
        svc.RegisterLock(lockedFile, false, lr1.OriginalAttributes);
        svc.RegisterLock(lockedDir, true, lr2.OriginalAttributes);
        svc.RefreshLockLedger();

        check("FileLock.IsLocked 能识别本程序锁", FileLock.IsLocked(lockedFile) && FileLock.IsLocked(lockedDir));
        check("FileLock.IsLocked 对未锁定文件返回 false", !FileLock.IsLocked(hiddenFile));

        using var form = new MainForm(svc);
        form.CreateControl();
        form.PerformLayout();
        Invoke(form, "RefreshList", true);

        var list = Get<ListView>(form, "_list");
        var cardAll = Get<UiStatCard>(form, "_cardAll");
        var cardHidden = Get<UiStatCard>(form, "_cardHidden");
        var cardProtected = Get<UiStatCard>(form, "_cardProtected");
        var cardLocked = Get<UiStatCard>(form, "_cardLocked");

        check("总览卡：锁定数量为 2", cardLocked.Count == 2);
        check("总览卡：隐藏 / 密码保护至少各 1 项", cardHidden.Count >= 1 && cardProtected.Count >= 1);
        check("总览卡：全部 = 隐藏 + 密码保护 + 锁定",
            cardAll.Count == cardHidden.Count + cardProtected.Count + cardLocked.Count);

        ListViewItem Find(string name) =>
            list.Items.Cast<ListViewItem>().FirstOrDefault(i => i.Text == name)!;

        var lockedRow = Find("统一列表-锁定.txt");
        var hiddenRow = Find("统一列表-隐藏.txt");
        var protectedRow = Find("统一列表-加密.txt");

        check("主列表包含防误删锁定项目", lockedRow != null);
        check("锁定行 Tag 为 LockEntry", lockedRow?.Tag is LockEntry);
        check("锁定行徽标为「防误删锁定」", lockedRow != null && lockedRow.SubItems[1].Text == "防误删锁定");
        check("锁定行为富绘制行且用盾牌图标",
            lockedRow is UiRowItem { Glyph: UiRowGlyph.Shield });
        check("隐藏行徽标为「已隐藏」", hiddenRow != null && hiddenRow.SubItems[1].Text == "已隐藏");
        check("隐藏行为富绘制行且用保险箱图标",
            hiddenRow is UiRowItem { Glyph: UiRowGlyph.Vault });
        check("密码保护行徽标为「密码保护」", protectedRow != null && protectedRow.SubItems[1].Text == "密码保护");
        check("密码保护行为富绘制行且用钥匙图标",
            protectedRow is UiRowItem { Glyph: UiRowGlyph.Key });

        var threeBadges = new[] { lockedRow, hiddenRow, protectedRow }
            .OfType<UiRowItem>().ToList();
        check("三类徽标配色互不相同",
            threeBadges.Count == 3 &&
            threeBadges.Select(r => r.BadgeBack.ToArgb()).Distinct().Count() == 3 &&
            threeBadges.Select(r => r.BadgeFore.ToArgb()).Distinct().Count() == 3);
        check("三类行首图标底色互不相同",
            threeBadges.Count == 3 &&
            threeBadges.Select(r => r.GlyphSoft.ToArgb()).Distinct().Count() == 3);

        // 按保护方式筛选
        var kindField = typeof(MainForm).GetField("_kindFilter", Flag)!;
        kindField.SetValue(form, MainRowFilter.Locked);
        Invoke(form, "RefreshList", false);
        check("筛选「防误删锁定」只显示锁定项目",
            list.Items.Count == cardLocked.Count &&
            list.Items.Cast<ListViewItem>().All(i => i.Tag is LockEntry && i.SubItems[1].Text == "防误删锁定"));
        check("筛选后锁定总览卡为选中态", cardLocked.Active && !cardAll.Active);

        kindField.SetValue(form, MainRowFilter.Protected);
        Invoke(form, "RefreshList", false);
        check("筛选「密码保护」只显示原地加密项目",
            list.Items.Count == cardProtected.Count &&
            list.Items.Cast<ListViewItem>().All(i => i.Tag is VaultItem { Protected: true }));

        kindField.SetValue(form, MainRowFilter.Hidden);
        Invoke(form, "RefreshList", false);
        check("筛选「隐藏」只显示隐藏项目",
            list.Items.Count == cardHidden.Count &&
            list.Items.Cast<ListViewItem>().All(i => i.Tag is VaultItem { Protected: false }));

        kindField.SetValue(form, MainRowFilter.All);
        Invoke(form, "RefreshList", false);
        check("筛选「全部」恢复所有项目", list.Items.Count == cardAll.Count);

        // 右键菜单按类型动态生成
        var menu = Get<ContextMenuStrip>(form, "_rowMenu");
        List<string> MenuTexts()
        {
            Invoke(form, "PopulateRowMenu");
            return menu.Items.Cast<ToolStripItem>().Select(i => i.Text ?? "").Where(t => t.Length > 0).ToList();
        }
        void SelectOnly(params ListViewItem[] rows)
        {
            list.SelectedItems.Clear();
            foreach (var r in rows) r.Selected = true;
            if (rows.Length > 0) rows[^1].Focused = true;
        }

        SelectOnly(Find("统一列表-锁定.txt"));
        var lockedMenu = MenuTexts();
        check("锁定项右键菜单含打开/定位/解除锁定/转隐藏/转加密/复制路径",
            lockedMenu.Any(t => t == "打开") &&
            lockedMenu.Any(t => t.Contains("在资源管理器中显示")) &&
            lockedMenu.Any(t => t == "解除防误删锁定") &&
            lockedMenu.Any(t => t.Contains("转为隐藏到保险箱")) &&
            lockedMenu.Any(t => t.Contains("转为原地加密")) &&
            lockedMenu.Any(t => t == "复制路径"));
        check("锁定项右键菜单不出现彻底删除", lockedMenu.All(t => !t.Contains("彻底删除")));

        SelectOnly(Find("统一列表-隐藏.txt"));
        var hiddenMenu = MenuTexts();
        check("隐藏项右键菜单含打开/恢复原位/编辑备注/复制原路径/彻底删除",
            hiddenMenu.Any(t => t == "打开") &&
            hiddenMenu.Any(t => t.Contains("恢复原位")) &&
            hiddenMenu.Any(t => t.Contains("编辑备注")) &&
            hiddenMenu.Any(t => t == "复制原路径") &&
            hiddenMenu.Any(t => t.Contains("彻底删除")));

        SelectOnly(Find("统一列表-加密.txt"));
        var protectedMenu = MenuTexts();
        check("密码保护项右键菜单含查看/定位 .fvlock/取消加密/彻底删除",
            protectedMenu.Any(t => t.Contains("打开 / 查看")) &&
            protectedMenu.Any(t => t.Contains("在资源管理器中显示 .fvlock")) &&
            protectedMenu.Any(t => t.Contains("取消加密")) &&
            protectedMenu.Any(t => t.Contains("彻底删除")));

        // 多选：全部为锁定项时也必须提供「解除所选防误删锁定」
        var lockedRows = list.Items.Cast<ListViewItem>().Where(i => i.Tag is LockEntry).ToList();
        SelectOnly(lockedRows.ToArray());
        var multiLockedMenu = MenuTexts();
        check("多选锁定项右键提供解除所选防误删锁定",
            lockedRows.Count == 2 && multiLockedMenu.Any(t => t.StartsWith("解除所选防误删锁定（2 项", StringComparison.Ordinal)));
        check("多选锁定项右键不出现彻底删除", multiLockedMenu.All(t => !t.Contains("彻底删除")));

        // 多选：隐藏 + 锁定混合，分别提供动作并标明只删除保险箱项目
        SelectOnly(Find("统一列表-隐藏.txt"), Find("统一列表-锁定.txt"));
        var mixedMenu = MenuTexts();
        check("混合多选右键提供统一解除保护",
            mixedMenu.Any(t => t.StartsWith("解除所选保护", StringComparison.Ordinal)));
        check("混合多选右键提供仅解除锁定项",
            mixedMenu.Any(t => t.StartsWith("解除所选防误删锁定（1 项", StringComparison.Ordinal)));
        check("混合多选右键复制所选路径带计数",
            mixedMenu.Any(t => t.StartsWith("复制所选路径（2 项", StringComparison.Ordinal)));
        check("混合多选右键彻底删除仅针对保险箱项目",
            mixedMenu.Any(t => t.Contains("彻底删除所选保险箱项目（1 项")));

        // 单选空选菜单
        SelectOnly();
        var emptyMenu = MenuTexts();
        check("空选右键菜单提供添加/刷新/显示全部",
            emptyMenu.Any(t => t.Contains("添加文件 / 文件夹")) &&
            emptyMenu.Any(t => t == "刷新") &&
            emptyMenu.Any(t => t == "显示全部项目"));

        // 解除锁定后：FileLock.IsLocked 变 false，主列表行消失，总览计数同步
        var entry = svc.LockedPaths.FirstOrDefault(e => string.Equals(e.Path, lockedFile, StringComparison.OrdinalIgnoreCase));
        bool unlocked = entry != null && svc.UnlockEntry(entry!);
        check("解除防误删锁定成功", unlocked);
        check("解除后 FileLock.IsLocked 返回 false", !FileLock.IsLocked(lockedFile) && File.Exists(lockedFile));
        Invoke(form, "RefreshList", true);
        check("解除后主列表不再显示该锁定行", Find("统一列表-锁定.txt") == null);
        check("解除后总览锁定计数减为 1", Get<UiStatCard>(form, "_cardLocked").Count == 1);

        // ---- 复查修复回归：上级继承来的锁不入台账 / 转换未完成恢复原锁定 ----
        string inheritDir = Path.Combine(dir, "继承锁目录");
        Directory.CreateDirectory(inheritDir);
        string inheritChild = Path.Combine(inheritDir, "子文件.txt");
        File.WriteAllText(inheritChild, "child");
        var dirLock = FileLock.Lock(inheritDir);
        check("继承锁前置：父目录锁定成功", dirLock.Ok);
        if (dirLock.Ok)
        {
            try
            {
                svc.RegisterLock(inheritDir, true, dirLock.OriginalAttributes);
                var childLock = FileLock.Lock(inheritChild);
                check("继承锁：子项返回 InheritedOnly 且 Ok",
                    childLock.Ok && childLock.Locked && childLock.InheritedOnly);
                check("继承锁：子项不在锁台账里",
                    svc.LockedPaths.All(e => !string.Equals(e.Path, inheritChild, StringComparison.OrdinalIgnoreCase)));

                var okL = new List<string>();
                var failL = new List<string>();
                var warnL = new List<string>();
                Invoke(form, "RunAdd", AddMode.LockOnly, new List<string> { inheritChild }, okL, failL, warnL,
                    CancellationToken.None, new Progress<string>());
                check("继承锁：仅锁定子项按成功处理但不登记台账",
                    okL.Count == 1 && failL.Count == 0 &&
                    svc.LockedPaths.All(e => !string.Equals(e.Path, inheritChild, StringComparison.OrdinalIgnoreCase)));
            }
            finally
            {
                var de = svc.LockedPaths.FirstOrDefault(e =>
                    string.Equals(e.Path, inheritDir, StringComparison.OrdinalIgnoreCase));
                if (de != null) svc.UnlockEntry(de);
            }
        }

        // 为转换而临时解锁后，若转换没完成（取消/失败），仍在原处的项目必须恢复原锁定并重新登记
        string unfinished = Path.Combine(dir, "转换中断.txt");
        File.WriteAllText(unfinished, "unfinished");
        var uLock = FileLock.Lock(unfinished);
        check("恢复锁定前置：文件锁定成功", uLock.Ok);
        if (uLock.Ok)
        {
            svc.RegisterLock(unfinished, false, uLock.OriginalAttributes);
            var uEntry = svc.LockedPaths.FirstOrDefault(e =>
                string.Equals(e.Path, unfinished, StringComparison.OrdinalIgnoreCase));
            check("恢复锁定前置：解锁成功", uEntry != null && svc.UnlockEntry(uEntry));
            check("恢复锁定前置：解锁后不再锁定", !FileLock.IsLocked(unfinished));

            var relockWarnings = new List<string>();
            var relockOutcome = typeof(MainForm)
                .GetMethod("RelockUnfinishedTargets", Flag)!
                .Invoke(form, new object?[] { new[] { unfinished }, relockWarnings, null })!; // U2：第三参数为可选原始属性表
            var relocked = (List<string>)relockOutcome.GetType().GetProperty("Relocked")!.GetValue(relockOutcome)!;
            check("转换中断恢复：仍在原处的项目被重新锁定",
                relocked.Count == 1 && FileLock.IsLocked(unfinished));
            check("转换中断恢复：重新登记进锁台账且无告警",
                relockWarnings.Count == 0 &&
                svc.LockedPaths.Any(e => string.Equals(e.Path, unfinished, StringComparison.OrdinalIgnoreCase)));
        }

        // 防止遗留锁影响临时目录清理
        foreach (var le in svc.LockedPaths.ToList())
        {
            try { svc.UnlockEntry(le); } catch (Exception) { }
        }
    }

    private static T Get<T>(object target, string field) where T : class =>
        (T)target.GetType().GetField(field, Flag)!.GetValue(target)!;

    private static void Invoke(object target, string name, params object?[] args)
    {
        var m = target.GetType().GetMethods(Flag)
            .First(x => x.Name == name && x.GetParameters().Length == args.Length);
        m.Invoke(target, args);
    }
}