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

    private const string ProtectLabel = "加密文件/文件夹（需要主密码）";
    private const string RestoreLabel = "取消加密（恢复原文件）";
    private const string OpenLabel = "打开/查看（需要主密码）";

    private static readonly (string Verb, string Label, string Arg)[] Verbs =
    {
        ("FolderVault.Hide", "隐藏到保险箱（FolderVault）", "--hide"),
        ("FolderVault.Protect", ProtectLabel, "--protect"),
        ("FolderVault.Lock", "锁定防误删（FolderVault）", "--lock"),
        ("FolderVault.Unlock", "解除防误删锁定（FolderVault）", "--unlock"),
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
                using var cmd = k.CreateSubKey("command", true)
                                ?? throw new InvalidOperationException("无法写入注册表命令项。");
                cmd.SetValue(null, "\"" + fullExe + "\" " + verb.Arg + " \"%1\"");
            }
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

    public static void Unregister()
    {
        foreach (string scope in Scopes)
        {
            foreach (var verb in Verbs)
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(scope + @"\shell\" + verb.Verb, false); }
                catch (Exception) { }
            }
        }

        try
        {
            using var ext = Registry.CurrentUser.OpenSubKey(LockedExtKey);
            if (string.Equals(ext?.GetValue(null) as string, LockedProgId, StringComparison.Ordinal))
                Registry.CurrentUser.DeleteSubKeyTree(LockedExtKey, false);
        }
        catch (Exception) { }

        try { Registry.CurrentUser.DeleteSubKeyTree(LockedProgKey, false); }
        catch (Exception) { }
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(
                @"Software\Classes\SystemFileAssociations\" + LockedExtension + @"\shell\FolderVault.RestoreLocked",
                false);
        }
        catch (Exception) { }
    }

    public static bool IsRegistered()
    {
        foreach (string key in RequiredCommandKeys())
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
        foreach (string key in RequiredCommandKeys())
        {
            using var cmdKey = Registry.CurrentUser.OpenSubKey(key);
            if (cmdKey == null) continue;
            existing++;

            if (cmdKey.GetValue(null) is not string cmd) return true;
            string? actual = ParseExecutable(cmd);
            if (actual == null) return true;
            try
            {
                if (!string.Equals(Path.GetFullPath(actual), expected, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception)
            {
                return true;
            }
        }

        using var ext = Registry.CurrentUser.OpenSubKey(LockedExtKey);
        bool extOk = string.Equals(ext?.GetValue(null) as string, LockedProgId,
            StringComparison.Ordinal);

        // 所有 FolderVault 注册项都不存在：用户主动注销过，不强行恢复
        if (existing == 0 && ext == null) return false;
        if (existing < RequiredCommandKeys().Length || !extOk) return true;

        // 命令没变但菜单文案升级（例如「加密保护」→「加密文件/文件夹」）时也要重写一遍
        return !LabelIs(@"Software\Classes\*\shell\FolderVault.Protect", ProtectLabel) ||
               !LabelIs(LockedProgKey + @"\shell\FolderVault.Restore", RestoreLabel);
    }

    private static bool LabelIs(string key, string expected)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return string.Equals(k?.GetValue(null) as string, expected, StringComparison.Ordinal);
    }

    private static string[] RequiredCommandKeys() => new[]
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
