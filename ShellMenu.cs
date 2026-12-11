using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace FolderVault;

internal static class ShellMenu
{
    private const string LockedProgId = "FolderVault.LockedFile";
    private const string LockedExtension = ".fvlock";
    private const string LockedExtKey = @"Software\Classes\" + LockedExtension;
    private const string LockedProgKey = @"Software\Classes\" + LockedProgId;
    private const string LockedRestoreKey = @"Software\Classes\SystemFileAssociations\" +
                                             LockedExtension + @"\shell\FolderVault.RestoreLocked";
    /// <summary>Q-21：目录空白处右键直接打开主界面（Win11 折叠菜单的兜底入口之一）。</summary>
    private const string BackgroundVerb = @"Software\Classes\Directory\Background\shell\FolderVault.Open";

    private const string ProtectLabel = "加密文件/文件夹（需要主密码）";
    private const string RestoreLabel = "取消加密（恢复原文件）";
    private const string OpenLabel = "打开/查看（需要主密码）";
    private const string BackgroundLabel = "打开 FolderVault 保险箱";

    // Q-21：文案去掉"（FolderVault）"后缀，靠图标区分；Position 控制四项在菜单里的顺序
    private static readonly (string Verb, string Label, string Arg, string Position)[] Verbs =
    {
        ("FolderVault.Hide", "隐藏到保险箱", "--hide", "10"),
        ("FolderVault.Protect", ProtectLabel, "--protect", "20"),
        ("FolderVault.Lock", "锁定防误删", "--lock", "30"),
        ("FolderVault.Unlock", "解除防误删锁定", "--unlock", "40"),
    };

    private static readonly string[] Scopes =
    {
        @"Software\Classes\*",
        @"Software\Classes\Directory",
    };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

    public static void Register(string exePath)
    {
        string fullExe = Path.GetFullPath(exePath);
        // 优先使用和 exe 放在一起的 app.ico：部分 shell 版本对单文件 exe 的图标索引解析不稳定。
        // 最后退回 exe 本身（默认图标索引 0）。不要写成 "\"C:\...\app.exe\",0"，
        // shell 会把引号和逗号当成文件名的一部分，结果显示通用图标。
        string iconFile = Path.Combine(Path.GetDirectoryName(fullExe) ?? "", "app.ico");
        string icon = File.Exists(iconFile) ? iconFile : fullExe;

        foreach (string scope in Scopes)
        {
            foreach (var verb in Verbs)
            {
                string key = scope + @"\shell\" + verb.Verb;
                using var k = Registry.CurrentUser.CreateSubKey(key, true)
                              ?? throw new InvalidOperationException("无法写入注册表：" + key);
                k.SetValue(null, verb.Label);
                k.SetValue("Icon", icon);
                k.SetValue("MultiSelectModel", "Player");
                k.SetValue("Position", verb.Position);
                using var cmd = k.CreateSubKey("command", true)
                                ?? throw new InvalidOperationException("无法写入注册表命令项。");
                cmd.SetValue(null, "\"" + fullExe + "\" " + verb.Arg + " \"%1\"");
            }
        }

        // Q-21：在文件夹空白处右键 → 直接打开主界面（不依赖“显示更多选项”里的文件菜单项）
        using (var bg = Registry.CurrentUser.CreateSubKey(BackgroundVerb, true))
        {
            bg?.SetValue(null, BackgroundLabel);
            bg?.SetValue("Icon", icon);
            bg?.SetValue("Position", "10");
            using var cmd = bg?.CreateSubKey("command", true);
            cmd?.SetValue(null, "\"" + fullExe + "\"");
        }

        // .fvlock 文件关联：双击时由 FolderVault 弹出主密码并临时打开
        using (var ext = Registry.CurrentUser.CreateSubKey(LockedExtKey, true))
            ext?.SetValue(null, LockedProgId);
        using (var prog = Registry.CurrentUser.CreateSubKey(LockedProgKey, true))
            prog?.SetValue(null, "FolderVault 密码保护文件");
        using (var defIcon = Registry.CurrentUser.CreateSubKey(LockedProgKey + @"\DefaultIcon", true))
            defIcon?.SetValue(null, icon);
        using (var open = Registry.CurrentUser.CreateSubKey(LockedProgKey + @"\shell\open", true))
        {
            open?.SetValue(null, OpenLabel);
            open?.SetValue("Icon", icon);
            using var cmd = open?.CreateSubKey("command", true);
            cmd?.SetValue(null, "\"" + fullExe + "\" --open-locked \"%1\"");
        }
        using (var restore = Registry.CurrentUser.CreateSubKey(LockedProgKey + @"\shell\FolderVault.Restore", true))
        {
            restore?.SetValue(null, RestoreLabel);
            restore?.SetValue("Icon", icon);
            using var cmd = restore?.CreateSubKey("command", true);
            cmd?.SetValue(null, "\"" + fullExe + "\" --restore-locked \"%1\"");
        }

        // 即使 .fvlock 关联被其他程序改掉，也保留恢复入口
        using (var restore = Registry.CurrentUser.CreateSubKey(LockedRestoreKey, true))
        {
            restore?.SetValue(null, RestoreLabel);
            restore?.SetValue("Icon", icon);
            restore?.SetValue("MultiSelectModel", "Player");
            using var cmd = restore?.CreateSubKey("command", true);
            cmd?.SetValue(null, "\"" + fullExe + "\" --restore-locked \"%1\"");
        }

        // 通知资源管理器刷新图标/关联缓存
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
    }

    /// <summary>
    /// 注销右键菜单与 .fvlock 关联。
    /// 给了 exePath 时只清理"命令指向那个 exe"的项：卸载安装版时不能把便携版（或另一处安装）
    /// 还在用的注册一并删掉。不给路径时按旧行为全部清理。
    /// </summary>
    public static void Unregister(string? exePath = null)
    {
        string? expected = null;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            try { expected = Path.GetFullPath(exePath); }
            catch (Exception) { expected = null; }
        }

        foreach (string scope in Scopes)
            foreach (var verb in Verbs)
                RemoveVerbIfOwned(scope + @"\shell\" + verb.Verb, expected);

        RemoveVerbIfOwned(BackgroundVerb, expected);

        // .fvlock 关联与 ProgId 本身不带路径：只有它的打开命令指向我们时才摘掉，
        // 否则会连带破坏另一处安装的双击打开。
        if (expected == null || VerbTargets(LockedProgKey + @"\shell\open", expected))
        {
            try
            {
                using var ext = Registry.CurrentUser.OpenSubKey(LockedExtKey);
                if (string.Equals(ext?.GetValue(null) as string, LockedProgId, StringComparison.Ordinal))
                    Registry.CurrentUser.DeleteSubKeyTree(LockedExtKey, false);
            }
            catch (Exception) { }

            try { Registry.CurrentUser.DeleteSubKeyTree(LockedProgKey, false); }
            catch (Exception) { }
        }

        RemoveVerbIfOwned(LockedRestoreKey, expected);

        // 让资源管理器立即丢弃旧的图标/关联缓存
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED
    }

    private static void RemoveVerbIfOwned(string verbKey, string? expected)
    {
        try
        {
            if (expected != null && !VerbTargets(verbKey, expected)) return;
            Registry.CurrentUser.DeleteSubKeyTree(verbKey, false);
        }
        catch (Exception) { }
    }

    private static bool VerbTargets(string verbKey, string expected)
    {
        try
        {
            using var cmd = Registry.CurrentUser.OpenSubKey(verbKey + @"\command");
            return cmd?.GetValue(null) is string line && CommandTargets(line, expected);
        }
        catch (Exception) { return false; }
    }

    /// <summary>命令行里的可执行文件是否就是 exePath（按 Windows 命令行规则取第一个参数）。</summary>
    internal static bool CommandTargets(string? commandLine, string exePath)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        string? actual = ParseExecutable(commandLine);
        if (actual == null) return false;
        try
        {
            return string.Equals(Path.GetFullPath(actual), Path.GetFullPath(exePath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    public static bool IsRegistered()
    {
        // 只要求 2.5.0 的核心项存在；缺少 Q-21 新增项时由 NeedsRepair 提示“需要修复”
        foreach (string key in CoreCommandKeys())
        {
            using var cmd = Registry.CurrentUser.OpenSubKey(key);
            if (cmd?.GetValue(null) is not string) return false;
        }
        using var ext = Registry.CurrentUser.OpenSubKey(LockedExtKey);
        return string.Equals(ext?.GetValue(null) as string, LockedProgId, StringComparison.Ordinal);
    }

    /// <summary>
    /// 注册项缺失、命令缺失，或命令行真实可执行文件不是当前程序时需要重写。
    /// 什么都不存在视为用户主动注销，不在每次启动时强行恢复。
    /// </summary>
    public static bool NeedsRepair(string exePath)
    {
        string expected;
        try { expected = Path.GetFullPath(exePath); }
        catch (Exception) { return true; }

        int existing = 0;
        foreach (string key in CoreCommandKeys())
        {
            using var cmdKey = Registry.CurrentUser.OpenSubKey(key);
            if (cmdKey == null) continue;
            existing++;

            if (cmdKey.GetValue(null) is not string cmd || !CommandTargets(cmd, expected)) return true;
        }

        using var ext = Registry.CurrentUser.OpenSubKey(LockedExtKey);
        bool extOk = string.Equals(ext?.GetValue(null) as string, LockedProgId,
            StringComparison.Ordinal);

        // 所有 FolderVault 注册项都不存在：用户主动注销过，不强行恢复
        if (existing == 0 && ext == null) return false;
        if (existing < CoreCommandKeys().Length || !extOk) return true;

        // Q-21：2.5.0 注册过但缺少“空白处右键”项，也要补一遍
        using (var bgCmd = Registry.CurrentUser.OpenSubKey(BackgroundVerb + @"\command"))
        {
            if (bgCmd?.GetValue(null) is not string bg || !CommandTargets(bg, expected)) return true;
        }

        // 命令没变但菜单文案升级（例如「加密保护」→「加密文件/文件夹」，去掉「（FolderVault）」后缀）时也要重写一遍
        return !LabelIs(@"Software\Classes\*\shell\FolderVault.Protect", ProtectLabel) ||
               !LabelIs(@"Software\Classes\*\shell\FolderVault.Hide", "隐藏到保险箱") ||
               !LabelIs(BackgroundVerb, BackgroundLabel) ||
               !LabelIs(LockedProgKey + @"\shell\FolderVault.Restore", RestoreLabel);
    }

    private static bool LabelIs(string key, string expected)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return string.Equals(k?.GetValue(null) as string, expected, StringComparison.Ordinal);
    }

    private static string[] CoreCommandKeys() => new[]
    {
        @"Software\Classes\*\shell\FolderVault.Hide\command",
        @"Software\Classes\Directory\shell\FolderVault.Hide\command",
        @"Software\Classes\*\shell\FolderVault.Protect\command",
        @"Software\Classes\Directory\shell\FolderVault.Protect\command",
        @"Software\Classes\*\shell\FolderVault.Lock\command",
        @"Software\Classes\Directory\shell\FolderVault.Lock\command",
        @"Software\Classes\*\shell\FolderVault.Unlock\command",
        @"Software\Classes\Directory\shell\FolderVault.Unlock\command",
        LockedProgKey + @"\shell\open\command",
        LockedProgKey + @"\shell\FolderVault.Restore\command",
        LockedRestoreKey + @"\command",
    };

    /// <summary>全部应存在的命令项（含 Q-21 新增的“目录空白处”入口）。</summary>
    private static string[] RequiredCommandKeys() =>
        CoreCommandKeys().Append(BackgroundVerb + @"\command").ToArray();

    /// <summary>按 Windows 命令行规则取第一个参数，避免只做子串匹配。</summary>
    private static string? ParseExecutable(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;

        IntPtr argv = CommandLineToArgvW(commandLine, out int count);
        if (argv == IntPtr.Zero || count < 1) return null;

        try
        {
            IntPtr first = Marshal.ReadIntPtr(argv, 0);
            return first == IntPtr.Zero ? null : Marshal.PtrToStringUni(first);
        }
        finally
        {
            LocalFree(argv);
        }
    }
}
