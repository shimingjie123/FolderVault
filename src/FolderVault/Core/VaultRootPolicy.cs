namespace FolderVault;

/// <summary>
/// A-11：自定义保险箱根目录的合法性校验。
/// 与 <see cref="VaultService"/> 对"要隐藏的项目"的校验保持同一套语义——
/// 根目录会成为容器的家，放错地方比藏错文件更严重（全库读不到）。
/// </summary>
internal static class VaultRootPolicy
{
    /// <summary>不允许把容器藏在系统树里（与隐藏项目的黑名单同一份）。</summary>
    internal static readonly string[] BlockedTrees =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    };

    /// <summary>容器文件名 &lt;id&gt;.fv、临时文件 &lt;id&gt;.fv.part.&lt;pid&gt;.&lt;ticks&gt; 需要留的余量。</summary>
    private const int FileNameBudget = 40;

    private const int MaxRootPathLength = 240;

    /// <summary>校验根目录；<paramref name="forMigration"/> 为真时允许目录里已有本程序的保险箱子目录。</summary>
    public static (bool Ok, string Error) Validate(string path, bool forMigration)
    {
        string full;
        try
        {
            full = Normalize(path);
        }
        catch (Exception ex)
        {
            return (false, "路径无法识别：" + ex.Message);
        }
        if (full.Length == 0) return (false, "请选择一个文件夹。");

        // 1) 祖先链上不能有符号链接/联接点（否则 ACL 与路径校验都会指向别处）
        try
        {
            PathSafety.EnsureNoReparsePoint(full, allowMissing: true);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        // 2) 解析真实路径后重新判断，防止 8.3 短名或联接绕过下面的黑名单
        if (PathSafety.TryGetFinalPath(full, out string realPath) && Path.IsPathFullyQualified(realPath))
        {
            realPath = realPath.Trim();
            if (realPath.Length > 3)
                realPath = realPath.TrimEnd(System.IO.Path.DirectorySeparatorChar,
                    System.IO.Path.AltDirectorySeparatorChar);
            if (realPath.StartsWith(@"\\", StringComparison.Ordinal))
                return (false, "不支持网络路径。请选择本机固定磁盘上的文件夹。");
            full = realPath;
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            return (false, "不支持网络路径。请选择本机固定磁盘上的文件夹。");

        // 3) 必须是本机固定磁盘上的 NTFS（容器轮换用 File.Replace，ACL 依赖 NTFS）
        string? root = System.IO.Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return (false, "无法识别磁盘根目录。");
        if (string.Equals(root.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase))
            return (false, "不能直接用整个磁盘根目录（" + root + "），请在其中新建一个文件夹。");

        DriveInfo drive;
        try { drive = new DriveInfo(root); }
        catch (Exception ex) { return (false, "无法读取磁盘信息：" + ex.Message); }

        if (!drive.IsReady) return (false, "所选磁盘当前不可用：" + root);
        if (drive.DriveType != DriveType.Fixed)
            return (false, "仅支持本机固定磁盘（当前为 " + drive.DriveType + "）。");
        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            return (false, "仅支持 NTFS（当前为 " + drive.DriveFormat + "）：FAT/exFAT 保存不了 ACL，改密也会失败。");

        // 4) 不能是系统目录、用户库根、卷根系统项
        if (PathSafety.IsProtectedRootItem(full))
            return (false, "这是卷根上的系统文件/目录，已拒绝。");
        foreach (var tree in BlockedTrees)
        {
            if (string.IsNullOrEmpty(tree)) continue;
            string t = tree.TrimEnd('\\');
            if (string.Equals(full, t, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase))
                return (false, "系统目录不允许存放保险箱数据：" + tree);
        }
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (string.Equals(full, profile, StringComparison.OrdinalIgnoreCase))
            return (false, "不能直接用用户主目录。");
        if (PathSafety.UserLibraryRoots().Any(p =>
                string.Equals(full, p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            return (false, "这是 Windows 的用户库目录（桌面/文档/下载等），请在其中新建一个专用文件夹。");

        // 5) 不能是程序自己所在的目录或其上级/下级
        string exeDir = (AppContext.BaseDirectory ?? "").TrimEnd('\\');
        if (exeDir.Length > 0 &&
            (string.Equals(full, exeDir, StringComparison.OrdinalIgnoreCase) ||
             exeDir.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase) ||
             full.StartsWith(exeDir + "\\", StringComparison.OrdinalIgnoreCase)))
            return (false, "不能放在 FolderVault 程序自己的目录里：" + exeDir);

        // 6) 不能与数据目录（配置/索引）相同、互为父子
        string dataRoot = AppPaths.Root.TrimEnd('\\');
        if (string.Equals(full, dataRoot, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(dataRoot + "\\", StringComparison.OrdinalIgnoreCase) ||
            dataRoot.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase))
            return (false, "不能与 FolderVault 的数据目录重叠：" + dataRoot);

        // 7) 不能指向某个已有保险箱目录内部
        if (AppPaths.IsVaultDirectoryPath(full))
            return (false, "这已经是保险箱数据目录（.fvaulthide…），请选择它的上一级文件夹。");

        // 8) 长度余量：容器名与 .part 后缀不能再撑破 260/32767 的边界
        if (full.Length + FileNameBudget > MaxRootPathLength)
            return (false, "路径太长（" + full.Length + " 字符），请换一个层级更浅的文件夹。");

        // 9) 目录必须为空，或已经是本程序的根目录
        bool exists = Directory.Exists(full);
        if (exists)
        {
            string own = System.IO.Path.Combine(full, AppPaths.UserVaultDirName);
            bool hasOwnDir = Directory.Exists(own);
            bool empty;
            try
            {
                empty = !Directory.EnumerateFileSystemEntries(full).Any();
            }
            catch (Exception ex)
            {
                return (false, "无法读取该文件夹：" + ex.Message);
            }

            if (!empty && !hasOwnDir)
                return (false, "这个文件夹里已经有其它内容。请新建一个空文件夹，避免和你的文件混在一起。");

            if (!empty && hasOwnDir && !forMigration)
                return (false, "这个文件夹已经是保险箱根目录了。");
        }

        return (true, "");
    }

    public static string Normalize(string path) => AppPaths.NormalizeRootPublic(path);

    /// <summary>根目录是否可用（存在、可写）：迁移/启动时的轻量检查。</summary>
    public static bool IsUsable(string root) =>
        !string.IsNullOrEmpty(root) && Directory.Exists(root);
}