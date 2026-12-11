using System.Runtime.InteropServices;
using System.Text;

namespace FolderVault;

/// <summary>
/// Q-24：桌面 / 开始菜单快捷方式。
/// 用 IShellLink 写 .lnk，不依赖 WScript.Shell（部分加固环境禁用了 WSH）。
/// 只在用户明确要求时创建；程序被移动后由 <see cref="RepairIfMoved"/> 自动纠正指向。
/// </summary>
internal static class Shortcuts
{
    public const string LinkName = "FolderVault.lnk";
    private const string Description = "FolderVault 文件夹保险箱";

    /// <summary>桌面快捷方式路径（跟随 OneDrive 等重定向）。</summary>
    public static string DesktopLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), LinkName);

    /// <summary>开始菜单「所有程序」条目路径。</summary>
    public static string StartMenuLink =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), LinkName);

    public static bool Exists(string linkPath) => File.Exists(linkPath);

    /// <summary>创建（或覆盖）一个指向 exePath 的快捷方式。</summary>
    public static bool Create(string linkPath, string exePath, string? arguments, out string message)
    {
        try
        {
            string fullExe = Path.GetFullPath(exePath);
            string dir = Path.GetDirectoryName(linkPath) ?? "";
            if (dir.Length > 0) Directory.CreateDirectory(dir);

            var link = (IShellLinkW)new ShellLinkCoClass();
            link.SetPath(fullExe);
            link.SetWorkingDirectory(Path.GetDirectoryName(fullExe) ?? "");
            link.SetDescription(Description);
            link.SetArguments(arguments ?? "");
            link.SetShowCmd(1); // SW_SHOWNORMAL

            // 与右键菜单保持一致：旁边有 app.ico 就用它，否则用 exe 自身图标
            string icon = Path.Combine(Path.GetDirectoryName(fullExe) ?? "", "app.ico");
            link.SetIconLocation(File.Exists(icon) ? icon : fullExe, 0);

            ((IPersistFile)link).Save(linkPath, true);
            message = "已创建：" + linkPath;
            return true;
        }
        catch (Exception ex)
        {
            message = "创建快捷方式失败：" + ex.Message;
            return false;
        }
    }

    public static bool Remove(string linkPath, out string message)
    {
        try
        {
            if (File.Exists(linkPath)) File.Delete(linkPath);
            message = "已删除：" + linkPath;
            return true;
        }
        catch (Exception ex)
        {
            message = "删除快捷方式失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>读出快捷方式指向的可执行文件；读不到返回 null。</summary>
    public static string? TargetOf(string linkPath)
    {
        if (!File.Exists(linkPath)) return null;
        try
        {
            var link = (IShellLinkW)new ShellLinkCoClass();
            ((IPersistFile)link).Load(linkPath, 0); // STGM_READ
            var sb = new StringBuilder(1024);
            link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0x4); // SLGP_RAWPATH
            string target = sb.ToString();
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>快捷方式存在且指向 exePath。</summary>
    public static bool PointsTo(string linkPath, string exePath)
    {
        string? target = TargetOf(linkPath);
        if (target == null) return false;
        try { return string.Equals(Path.GetFullPath(target), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase); }
        catch (Exception) { return false; }
    }

    /// <summary>快捷方式存在但指向别的程序（程序被移动/改名）。不存在不算损坏。</summary>
    public static bool NeedsRepair(string linkPath, string exePath) =>
        Exists(linkPath) && !PointsTo(linkPath, exePath);

    /// <summary>
    /// 程序被移动后，把已存在的快捷方式重新指向当前 exe；不存在的不会主动创建。
    /// 返回被修正的个数。
    /// </summary>
    public static int RepairIfMoved(string exePath)
    {
        int fixedCount = 0;
        foreach (string link in new[] { DesktopLink, StartMenuLink })
        {
            if (!NeedsRepair(link, exePath)) continue;
            if (Create(link, exePath, null, out _)) fixedCount++;
        }
        return fixedCount;
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass
    {
    }

    // vtable 顺序必须与 shlobj.h 中 IShellLinkW 完全一致
    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder ppszFileName);
    }
}
