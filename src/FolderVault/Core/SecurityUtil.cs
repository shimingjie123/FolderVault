using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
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
    internal static string CombineRelative(string root, string relative)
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

    /// <summary>
    /// 保险箱目录/容器允许的主体：当前用户 + SYSTEM。
    /// SYSTEM 保留是为了不破坏卷影副本、备份软件与 Defender；管理员与 SYSTEM 本来就在威胁模型之外
    /// （README 已声明），而"同机其他标准账户"必须读不到、也删不掉容器。
    /// </summary>
    private static SecurityIdentifier[]? VaultSids()
    {
        var user = WindowsIdentity.GetCurrent().User;
        if (user == null) return null;
        return new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
    }

    // ---------- A-04：按 Windows 账户隔离 ----------

    private static string? _userKey;

    /// <summary>
    /// 当前账户的稳定短标识（SID 的 SHA256 前 12 个十六进制字符），用于保险箱目录名与容器元数据，
    /// 不落明文 SID。同一账户在任何机器上算法一致，换机后仍能认出自己的容器。
    /// </summary>
    public static string CurrentUserKey => _userKey ??= ComputeUserKey();

    private static string ComputeUserKey()
    {
#if FOLDERVAULT_TESTHOOK
        string? custom = Environment.GetEnvironmentVariable("FOLDERVAULT_USERKEY");
        if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim();
#endif
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? "unknown";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sid)))[..12].ToLowerInvariant();
    }

#if FOLDERVAULT_TESTHOOK
    /// <summary>测试用：切换"当前账户"后清掉缓存的账户键。</summary>
    internal static void ResetUserKeyForTests() => _userKey = null;
#endif

    /// <summary>
    /// A-04：容器文件是否属于当前账户（按 NTFS 所有者判断，供 2.5.0 之前没有 OwnerKey 的旧容器使用）。
    /// 读不到所有者时按"属于自己"处理——宁可多扫一遍自己的数据，也不要把用户的记录误判成别人的。
    /// </summary>
    public static bool FileOwnedByCurrentUser(string path)
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        SecurityIdentifier? sid = identity.User;
        if (sid == null) return true;
        try
        {
            var sec = new FileInfo(path).GetAccessControl(AccessControlSections.Owner);
            if (sec.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner) return true;
            if (owner.Equals(sid)) return true;

            // 提权令牌（UAC 关闭 / CI runner / 服务）创建的文件默认属主是 BUILTIN\Administrators，
            // 而不是用户 SID。只比用户 SID 会把这类进程自己写的旧容器误判成"别人的"，
            // 导致重建索引跳过自己的数据、CanInitialize 误放行初始化。用令牌默认属主再比一次。
            SecurityIdentifier? defaultOwner = _defaultOwner ??= identity.Owner;
            return defaultOwner != null && owner.Equals(defaultOwner);
        }
        catch (Exception) { return true; }
    }

    private static SecurityIdentifier? _defaultOwner;

    /// <summary>把保险箱目录收紧为"仅当前用户 + SYSTEM"（关闭继承，容器文件随之继承）。</summary>
    public static bool SecureVaultDirectory(string dir)
    {
        try
        {
            var sids = VaultSids();
            if (sids == null) return false;

            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in sids)
            {
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            }
            new DirectoryInfo(dir).SetAccessControl(sec);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>把单个容器文件收紧为"仅当前用户 + SYSTEM"（关闭继承）。</summary>
    public static bool SecureVaultFile(string file)
    {
        try
        {
            var sids = VaultSids();
            if (sids == null) return false;

            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            foreach (var sid in sids)
            {
                sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
            }
            new FileInfo(file).SetAccessControl(sec);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 保险箱目录/文件的 DACL 是否已经收紧：关闭继承，且允许列表里只有当前用户与 SYSTEM。
    /// 拒绝规则不影响判断（更严格）；只要出现任何其他允许主体就判为未收紧。
    /// </summary>
    public static bool IsPrivateVaultAcl(string path, bool isDir)
    {
        try
        {
            var sids = VaultSids();
            if (sids == null) return false;

            FileSystemSecurity sec = isDir
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            if (!sec.AreAccessRulesProtected) return false;

            var allowed = new HashSet<SecurityIdentifier>(sids);
            bool userFull = false;
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference is not SecurityIdentifier sid) return false;
                if (!allowed.Contains(sid)) return false;
                if (sid.Equals(sids[0]) &&
                    (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl)
                {
                    userFull = true;
                }
            }
            return userFull;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>读取允许主体列表（测试与诊断用）。</summary>
    internal static List<string> DescribeAllowSids(string path, bool isDir)
    {
        var list = new List<string>();
        try
        {
            FileSystemSecurity sec = isDir
                ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access)
                : new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            foreach (FileSystemAccessRule rule in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                list.Add(rule.IdentityReference.Value + "|" + rule.FileSystemRights);
            }
        }
        catch (Exception) { }
        return list;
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
    private static readonly char[] PathSeparators = { '\\', '/' };

#pragma warning disable CA1838 // Win32 需要 StringBuilder；改成 char 缓冲区需要 unsafe 与手动封送
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, [Out] StringBuilder longPath, uint bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(IntPtr file, [Out] StringBuilder path,
        uint bufferLength, uint flags);
#pragma warning restore CA1838

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        out ByHandleFileInformation info);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindStreamData
    {
        public long StreamSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string StreamName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStreamW(string fileName, int infoLevel,
        out Win32FindStreamData data, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool FindNextStreamW(IntPtr handle, out Win32FindStreamData data);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindClose(IntPtr handle);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>
    /// 目录/文件所在卷的序列号（8 位十六进制）；读不到时返回空串。
    /// A-11：用来识别"盘符漂移"（同一块盘从 D: 变成 E:），而不是把数据判成丢失。
    /// </summary>
    public static string VolumeSerialOf(string path)
    {
        IntPtr h = IntPtr.Zero;
        try
        {
            h = CreateFileW(path, 0, FileShareReadWriteDelete, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return "";
            using var safe = new Microsoft.Win32.SafeHandles.SafeFileHandle(h, ownsHandle: false);
            return GetFileInformationByHandle(safe, out var info)
                ? info.VolumeSerialNumber.ToString("X8", System.Globalization.CultureInfo.InvariantCulture)
                : "";
        }
        catch (Exception)
        {
            return "";
        }
        finally
        {
            if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
        }
    }

    /// <summary>硬链接数；无法读取时按 1 处理（不阻断普通文件）。</summary>
    public static uint GetHardLinkCount(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return GetFileInformationByHandle(handle, out var info) ? info.NumberOfLinks : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }

    /// <summary>硬链接会让“隐藏一个名字”后其他名字仍是明文，必须拒绝。</summary>
    public static void EnsureSingleHardLink(string path)
    {
        if (GetHardLinkCount(path) > 1)
            throw new NotSupportedException(
                "不支持硬链接文件（同一份数据有多个文件名）。请先解除硬链接，或复制成独立文件后再隐藏：\n" + path);
    }

    /// <summary>是否存在非系统/非下载标记的备用数据流（ADS）；这些内容无法写入 tar/容器。</summary>
    public static bool HasUnsupportedAds(string path)
    {
        const int findStreamInfoStandard = 0;
        IntPtr h = IntPtr.Zero;
        try
        {
            h = FindFirstStreamW(path, findStreamInfoStandard, out var data, 0);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;

            while (true)
            {
                string name = data.StreamName ?? "";
                if (!IsIgnorableStream(name)) return true;
                if (!FindNextStreamW(h, out data)) break;
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (h != IntPtr.Zero && h != new IntPtr(-1)) FindClose(h);
        }
    }

    private static bool IsIgnorableStream(string name) =>
        name.Equals("::$DATA", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(":Zone.Identifier:$DATA", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(":SmartScreen:$DATA", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(":OECustomProperty:$DATA", StringComparison.OrdinalIgnoreCase);

    public static void EnsureNoUnsupportedAds(string path)
    {
        if (HasUnsupportedAds(path))
            throw new NotSupportedException(
                "文件包含备用数据流（ADS，例如第三方程序附加的元数据），当前容器格式无法保存。" +
                "请先复制成普通文件或移除该数据流后再隐藏：\n" + path);
    }

    /// <summary>当前用户的下载目录（可能被重定向到其他盘）。</summary>
    public static string? GetDownloadsFolder()
    {
        IntPtr p = IntPtr.Zero;
        try
        {
            Guid id = DownloadsFolderId;
            if (SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out p) != 0 || p == IntPtr.Zero) return null;
            return Marshal.PtrToStringUni(p);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (p != IntPtr.Zero) CoTaskMemFree(p);
        }
    }

    /// <summary>用户库根目录（含被重定向的下载/OneDrive、公共桌面/文档、公共/默认用户目录）。</summary>
    public static List<string> UserLibraryRoots()
    {
        var list = new List<string>();
        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p)) list.Add(p.TrimEnd('\\'));
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add(profile);
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.Desktop,
                     Environment.SpecialFolder.MyDocuments,
                     Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic,
                     Environment.SpecialFolder.MyVideos,
                     Environment.SpecialFolder.Favorites,
                     Environment.SpecialFolder.CommonDesktopDirectory,
                     Environment.SpecialFolder.CommonDocuments
                 })
        {
            try { Add(Environment.GetFolderPath(folder)); }
            catch (Exception) { }
        }

        Add(GetDownloadsFolder());
        Add(Path.Combine(profile, "Downloads"));
        foreach (var v in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            Add(Environment.GetEnvironmentVariable(v));
        Add(Path.Combine(profile, "OneDrive"));

        string? profileParent = Path.GetDirectoryName(profile);
        if (!string.IsNullOrEmpty(profileParent))
        {
            Add(Path.Combine(profileParent, "Public"));
            Add(Path.Combine(profileParent, "Default"));
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>卷根上的系统文件/目录（pagefile、Recovery、$Recycle.Bin 等）。</summary>
    public static bool IsProtectedRootItem(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return false;
        string? parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent)) return false;
        if (!string.Equals(parent.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return false;

        string leaf = Path.GetFileName(fullPath);
        string[] names =
        {
            "Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users",
            "Recovery", "System Volume Information", "$Recycle.Bin", "$WinREAgent", "Config.Msi",
            "pagefile.sys", "hiberfil.sys", "swapfile.sys", "bootmgr", "BOOTNXT", "bootTel.dat",
            "DumpStack.log.tmp"
        };
        return names.Any(n => string.Equals(n, leaf, StringComparison.OrdinalIgnoreCase));
    }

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

    /// <summary>
    /// 路径中任一组件（含最终组件）是重解析点时抛出异常。
    /// allowMissing=true 时遇到第一个不存在的组件就停止（用于恢复目标这类“父目录可能还没建”的场景）。
    /// </summary>
    public static void EnsureNoReparsePoint(string fullPath, bool allowMissing = false)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root)) return;

        string current = root;
        string rest = fullPath.Length > root.Length ? fullPath[root.Length..] : "";
        foreach (var segment in rest.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (Exception ex) when (allowMissing &&
                                       (ex is FileNotFoundException || ex is DirectoryNotFoundException))
            {
                return;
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
