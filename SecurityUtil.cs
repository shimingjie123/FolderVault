using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace FolderVault;

internal sealed class SecuritySnapshot
{
    public string RootSddl { get; set; } = "";
    public Dictionary<string, string> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 捕获/恢复 NTFS 安全描述符，并为临时明文目录设置“仅当前用户”ACL。
/// 无法恢复 owner/SACL 时返回警告，不静默降级。
/// </summary>
internal static class SecurityUtil
{
    public static bool IsEncrypted(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Encrypted) != 0; }
        catch (Exception) { return false; }
    }

    public static string GetSddl(string path, bool isDir)
    {
        try
        {
            var sections = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;
            if (isDir)
            {
                var info = new DirectoryInfo(path);
                var sec = info.GetAccessControl(sections);
                return sec.GetSecurityDescriptorSddlForm(sections);
            }
            else
            {
                var info = new FileInfo(path);
                var sec = info.GetAccessControl(sections);
                return sec.GetSecurityDescriptorSddlForm(sections);
            }
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>设置 DACL；owner/group 单独尝试，失败只产生警告。</summary>
    public static bool ApplySddl(string path, bool isDir, string sddl, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(sddl)) return true;

        bool daclOk = false;
        try
        {
            if (isDir)
            {
                var sec = new DirectorySecurity();
                sec.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
                new DirectoryInfo(path).SetAccessControl(sec);
            }
            else
            {
                var sec = new FileSecurity();
                sec.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Access);
                new FileInfo(path).SetAccessControl(sec);
            }
            daclOk = true;
        }
        catch (Exception ex)
        {
            warning = "无法恢复访问控制列表（" + ex.GetType().Name + "）";
        }

        try
        {
            bool ownerMatches = OwnerGroupMatches(path, isDir, sddl);
            if (!ownerMatches)
            {
                if (isDir)
                {
                    var sec = new DirectorySecurity();
                    sec.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Owner | AccessControlSections.Group);
                    new DirectoryInfo(path).SetAccessControl(sec);
                }
                else
                {
                    var sec = new FileSecurity();
                    sec.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Owner | AccessControlSections.Group);
                    new FileInfo(path).SetAccessControl(sec);
                }
            }
        }
        catch (Exception)
        {
            warning ??= "无法恢复所有者/组（权限不足）";
        }

        return daclOk;
    }

    private static bool OwnerGroupMatches(string path, bool isDir, string sddl)
    {
        try
        {
            var desired = new FileSecurity();
            desired.SetSecurityDescriptorSddlForm(sddl, AccessControlSections.Owner | AccessControlSections.Group);
            var desiredOwner = desired.GetOwner(typeof(SecurityIdentifier));
            var desiredGroup = desired.GetGroup(typeof(SecurityIdentifier));

            FileSystemSecurity current = isDir
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Group);
            var currentOwner = current.GetOwner(typeof(SecurityIdentifier));
            var currentGroup = current.GetGroup(typeof(SecurityIdentifier));

            return Equals(desiredOwner, currentOwner) && Equals(desiredGroup, currentGroup);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 先恢复子项，最后恢复根目录，避免根目录过严的 DACL 阻止后续写入。
    /// </summary>
    public static int ApplySnapshot(string root, bool isDir, SecuritySnapshot snap, List<string> warnings)
    {
        int failed = 0;
        if (isDir && snap.Entries.Count > 0)
        {
            var ordered = new List<(string Full, string Sddl)>(snap.Entries.Count);
            int outside = 0;
            foreach (var kv in snap.Entries)
            {
                string full = CombineRelative(root, kv.Key);
                if (full.Length == 0)
                {
                    outside++;
                    continue;
                }
                ordered.Add((full, kv.Value));
            }
            if (outside > 0)
                warnings.Add(outside + " 个安全描述符条目路径越界，已忽略。");

            ordered.Sort((a, b) => b.Full.Length.CompareTo(a.Full.Length));

            foreach (var (full, sddl) in ordered)
            {
                if (!File.Exists(full) && !Directory.Exists(full)) continue;
                bool entryIsDir = Directory.Exists(full);
                if (!ApplySddl(full, entryIsDir, sddl, out var w))
                {
                    failed++;
                    if (w != null) warnings.Add(Path.GetFileName(full) + "：" + w);
                }
            }
        }

        if (!ApplySddl(root, isDir, snap.RootSddl, out var rootWarning))
        {
            failed++;
            if (rootWarning != null) warnings.Add(Path.GetFileName(root) + "：" + rootWarning);
        }

        return failed;
    }

    /// <summary>把元数据里的相对路径安全地拼到根目录下；越界/绝对路径返回空串。</summary>
    private static string CombineRelative(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative)) return "";
        string rel = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(rel)) return "";

        try
        {
            string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) +
                              Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(root, rel));
            return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>给临时明文目录设置仅当前用户可访问的 ACL（关闭继承）。</summary>
    public static bool SecurePrivateDirectory(string dir)
    {
        try
        {
            var user = WindowsIdentity.GetCurrent().User;
            if (user == null) return false;

            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(user,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            // 目录由当前用户创建，owner 已经是当前用户；设置 owner 需要额外特权，失败会拖垮整个 ACL 设置
            new DirectoryInfo(dir).SetAccessControl(sec);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// 路径真实性与边界校验：展开 8.3 短名、解析最终路径、拒绝祖先链上的重解析点。
/// 这些检查用于支撑"系统目录不可隐藏、网络路径不可隐藏"的安全承诺。
/// </summary>
internal static class PathSafety
{
    /// <summary>重解析点报错时的统一建议：OneDrive/网盘的"仅在线"占位文件也会命中这条。</summary>
    internal const string ReparseAdvice =
        "（OneDrive/网盘的“仅在线”占位文件也会被识别成联接点：请先右键选择“始终保留在此设备上”，" +
        "或下载到本地再试）";

    private const uint FileShareReadWriteDelete = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint MaxPathBuffer = 32768;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, [Out] StringBuilder longPath, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr file, [Out] StringBuilder path,
        uint bufferLength, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>把 8.3 短名展开成长文件名；失败时原样返回。</summary>
    public static string ExpandLongPath(string path)
    {
        try
        {
            var sb = new StringBuilder((int)MaxPathBuffer);
            uint n = GetLongPathNameW(path, sb, MaxPathBuffer);
            if (n == 0 || n >= MaxPathBuffer) return path;
            return sb.ToString(0, (int)n);
        }
        catch (Exception)
        {
            return path;
        }
    }

    /// <summary>
    /// 用文件句柄取得最终真实路径（已解析 8.3 与联接/符号链接）。
    /// 返回 false 表示无法解析；路径本身不存在或无权访问时也返回 false。
    /// </summary>
    public static bool TryGetFinalPath(string path, out string finalPath)
    {
        finalPath = path;
        IntPtr h = IntPtr.Zero;
        try
        {
            h = CreateFileW(path, 0, FileShareReadWriteDelete, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;

            var sb = new StringBuilder((int)MaxPathBuffer);
            uint n = GetFinalPathNameByHandleW(h, sb, MaxPathBuffer, 0);
            if (n == 0 || n >= MaxPathBuffer) return false;

            string raw = sb.ToString(0, (int)n);
            if (raw.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                finalPath = @"\\" + raw[8..];
            }
            else if (raw.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                finalPath = raw[4..];
            }
            else if (raw.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                finalPath = raw[4..];
            }
            else
            {
                finalPath = raw;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
        }
    }

    /// <summary>路径中任一组件（含最终组件）是重解析点时抛出异常。</summary>
    public static void EnsureNoReparsePoint(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return;

        string current = root;
        string rest = fullPath.Length > root.Length ? fullPath[root.Length..] : "";
        foreach (var segment in rest.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (Exception ex)
            {
                throw new IOException("无法读取路径组件：" + current, ex);
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("路径包含符号链接或目录联接，无法安全操作：" + current +
                                                    ReparseAdvice);
        }
    }
}
