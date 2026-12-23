using System.Security.AccessControl;
using System.Security.Principal;

namespace FolderVault;

internal sealed class FileLockResult
{
    public bool Ok { get; init; }
    public bool Locked { get; init; }
    /// <summary>
    /// 本次没有真正写入锁定规则：项目只是被上级文件夹继承来的拒绝规则覆盖。
    /// 这种“锁定”不属于单个项目，不能登记进锁台账（否则会变成解除不掉的幽灵记录）。
    /// </summary>
    public bool InheritedOnly { get; init; }
    public string Message { get; init; } = "";
    /// <summary>Q-19：加锁前的原始属性，便于台账在解除时优先还原。</summary>
    public int OriginalAttributes { get; init; }
}

/// <summary>
/// 用 NTFS 权限防止误删：文件设置只读并拒绝删除/改写属性；
/// 文件夹额外放一个隐藏锁标记，避免空文件夹仍然被删除。
/// 当前用户仍可读取；解除锁定会移除本程序添加的拒绝规则并恢复原属性。
/// </summary>
internal static class FileLock
{
    private const FileSystemRights FileRights =
        FileSystemRights.Delete | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;

    /// <summary>旧版文件夹锁的权限集合：保留它才能解除已经存在的锁。</summary>
    private const FileSystemRights DirCore =
        FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;

    /// <summary>
    /// 文件夹锁：在旧集合基础上再禁止新建文件/子目录。
    /// 否则能建出一个既改不了又删不掉的"僵尸文件"，和"内容为只读"的承诺不符。
    /// </summary>
    private const FileSystemRights DirRights =
        DirCore | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories;

    private const string AttributeStream = ":FolderVaultLock";
    private const string DirMarkerName = ".FolderVault.lock";
    private const string DirMarkerText = "FolderVault 防误删锁标记，请勿删除；在右键菜单中解除锁定。";

    public static FileLockResult Lock(string path)
    {
        try
        {
            string full = Normalize(path);
            bool isDir = Directory.Exists(full);
            bool isFile = File.Exists(full);
            if (!isDir && !isFile) return Fail("找不到该项目：" + full);

            if (!Validate(full, out string reason))
                return Fail(reason);
            if (full.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
                return Fail("这是 FolderVault 密码保护文件，请直接使用「恢复原文件」或「打开」，不要锁定。");
            if (full.EndsWith(".fv", StringComparison.OrdinalIgnoreCase))
                return Fail("这是 FolderVault 保险箱容器，锁定会破坏恢复/改密；请在主界面操作。");
            if (isDir) return LockDirectory(full);
            return LockFile(full);
        }
        catch (Exception ex)
        {
            return Fail("锁定失败：" + ex.Message);
        }
    }

    public static FileLockResult Unlock(string path)
    {
        try
        {
            string full = Normalize(path);
            if (Directory.Exists(full)) return UnlockDirectory(full);
            if (File.Exists(full)) return UnlockFile(full);
            return Fail("找不到该项目：" + full);
        }
        catch (Exception ex)
        {
            return Fail("解除锁定失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 只读检测：该项目当前是否处于本程序添加的防误删锁定（含上级文件夹继承的锁定）。
    /// 不修改属性、不写台账，供主界面/添加流程做前置判断，避免用户选了已锁定项目后到一半才失败。
    /// </summary>
    public static bool IsLocked(string path)
    {
        try
        {
            string full = Normalize(path);
            if (Directory.Exists(full))
            {
                var sec = new DirectorySecurity(full, AccessControlSections.Access);
                return FindOurRule(sec, true) != null || HasInheritedDeny(sec, true);
            }
            if (File.Exists(full))
            {
                var sec = new FileSecurity(full, AccessControlSections.Access);
                return FindOurRule(sec, false) != null || HasInheritedDeny(sec, false);
            }
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool Validate(string full, out string reason)
    {
        reason = "不支持锁定该位置。";
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            reason = "不支持网络路径。";
            return false;
        }

        // 与隐藏流程共用同一套真实路径校验：展开 8.3、拒绝祖先链上的重解析点。
        try
        {
            PathSafety.EnsureNoReparsePoint(full);
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }

        if (PathSafety.TryGetFinalPath(full, out string realPath))
        {
            realPath = realPath.Trim();
            if (realPath.Length > 3)
                realPath = realPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (realPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                reason = "不支持网络路径。";
                return false;
            }
            if (Path.IsPathFullyQualified(realPath))
            {
                try { PathSafety.EnsureNoReparsePoint(realPath); }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    return false;
                }
                full = realPath;
            }
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(root.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase))
        {
            reason = "不能锁定磁盘根目录。";
            return false;
        }

        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                reason = "磁盘当前不可用。";
                return false;
            }
            if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = "仅支持 NTFS 磁盘上的防误删锁定。";
                return false;
            }
        }
        catch (Exception)
        {
            reason = "无法识别磁盘或文件系统。";
            return false;
        }

        string[] blocked =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        };
        foreach (string tree in blocked)
        {
            if (string.IsNullOrEmpty(tree)) continue;
            string t = tree.TrimEnd('\\');
            if (string.Equals(full, t, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase))
            {
                reason = "系统目录不允许锁定：" + tree;
                return false;
            }
        }

        if (PathSafety.IsProtectedRootItem(full))
        {
            reason = "卷根上的系统文件/目录不允许锁定。";
            return false;
        }

        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (string.Equals(full, user, StringComparison.OrdinalIgnoreCase))
        {
            reason = "不能锁定用户主目录本身。";
            return false;
        }

        if (AppPaths.IsVaultDirectoryPath(full))
        {
            reason = "不能锁定保险箱自身的数据目录。";
            return false;
        }

        reason = "";
        return true;
    }

    private static FileLockResult LockFile(string file)
    {
        SecurityIdentifier sid = CurrentUser();
        var security = new FileSecurity(file, AccessControlSections.Access);
        var existing = FindOurRule(security, false);
        if (existing != null)
        {
            return new FileLockResult
            {
                Ok = true,
                Locked = true,
                Message = "该文件已经处于防误删锁定状态。"
            };
        }
        if (HasInheritedDeny(security, false))
            return AlreadyLockedByParent();

        FileAttributes original = File.GetAttributes(file);
        bool markerWritten = false;
        bool aclApplied = false;

        try
        {
            WriteAttributeMarker(file, (int)original);
            markerWritten = true;
            File.SetAttributes(file, original | FileAttributes.ReadOnly);

            security = new FileSecurity(file, AccessControlSections.Access);
            security.AddAccessRule(new FileSystemAccessRule(sid, FileRights, AccessControlType.Deny));
            new FileInfo(file).SetAccessControl(security);
            aclApplied = true;

            return new FileLockResult
            {
                Ok = true,
                Locked = true,
                Message = "已锁定，文件在解除前为只读，且不会被误删。\n\n" +
                          "需要修改或删除时，右键选择「解除防误删锁定（FolderVault）」。",
                OriginalAttributes = (int)original
            };
        }
        catch
        {
            if (aclApplied)
            {
                try
                {
                    var rollback = new FileSecurity(file, AccessControlSections.Access);
                    var rule = FindOurRule(rollback, false);
                    if (rule != null)
                    {
                        rollback.RemoveAccessRuleSpecific(rule);
                        new FileInfo(file).SetAccessControl(rollback);
                    }
                }
                catch (Exception) { }
            }
            try { File.SetAttributes(file, original); } catch (Exception) { }
            if (markerWritten) TryDeleteAttributeMarker(file);
            throw;
        }
    }

    private static FileLockResult UnlockFile(string file)
    {
        var security = new FileSecurity(file, AccessControlSections.Access);
        var rule = FindOurRule(security, false);
        if (rule == null)
        {
            if (HasInheritedDeny(security, false))
                return LockedByParent();
            RestoreAttributes(file);
            TryDeleteAttributeMarker(file);
            return new FileLockResult { Ok = true, Locked = false, Message = "该文件当前未锁定。" };
        }

        security.RemoveAccessRuleSpecific(rule);
        new FileInfo(file).SetAccessControl(security);
        RestoreAttributes(file);
        TryDeleteAttributeMarker(file);

        return new FileLockResult
        {
            Ok = true,
            Locked = false,
            Message = "已解除防误删锁定，可以正常修改或删除。"
        };
    }

    private static FileLockResult LockDirectory(string dir)
    {
        SecurityIdentifier sid = CurrentUser();
        var security = new DirectorySecurity(dir, AccessControlSections.Access);
        var existingRule = FindOurRule(security, true);
        if (existingRule != null)
        {
            if ((existingRule.FileSystemRights & DirRights) == DirRights)
            {
                return new FileLockResult
                {
                    Ok = true,
                    Locked = true,
                    Message = "该文件夹已经处于防误删锁定状态。"
                };
            }

            // 旧版锁没有禁止“新建文件”，会建出改不了也删不掉的僵尸文件：原地升级
            try
            {
                security.RemoveAccessRuleSpecific(existingRule);
                security.AddAccessRule(new FileSystemAccessRule(sid, DirRights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Deny));
                new DirectoryInfo(dir).SetAccessControl(security);
                return new FileLockResult
                {
                    Ok = true,
                    Locked = true,
                    Message = "已把旧版文件夹锁升级为完整锁定：解除前为只读，不能修改、新建、删除或重命名。"
                };
            }
            catch (Exception ex)
            {
                return Fail("升级文件夹锁失败：" + ex.Message + "。原有锁定仍然有效。");
            }
        }
        if (HasInheritedDeny(security, true))
            return AlreadyLockedByParent();

        string marker = Path.Combine(dir, DirMarkerName);
        bool markerCreated = false;
        bool aclApplied = false;

        try
        {
            if (File.Exists(marker))
            {
                string existing = "";
                try { existing = File.ReadAllText(marker); } catch (Exception) { }
                if (!existing.StartsWith("FolderVault", StringComparison.Ordinal))
                    return Fail("文件夹内已有同名文件 " + DirMarkerName + "，为避免覆盖，未执行锁定。");
            }
            else
            {
                File.WriteAllText(marker, DirMarkerText);
                File.SetAttributes(marker, FileAttributes.Hidden | FileAttributes.System);
                markerCreated = true;
            }

            security = new DirectorySecurity(dir, AccessControlSections.Access);
            security.AddAccessRule(new FileSystemAccessRule(sid, DirRights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Deny));
            new DirectoryInfo(dir).SetAccessControl(security);
            aclApplied = true;

            return new FileLockResult
            {
                Ok = true,
                Locked = true,
                Message = "已锁定文件夹及其内容：解除前为只读，不能修改、新建、删除或重命名其中的项目，也不会被误删。\n\n" +
                          "需要修改或删除时，右键选择「解除防误删锁定（FolderVault）」。"
            };
        }
        catch
        {
            if (aclApplied)
            {
                try
                {
                    var rollback = new DirectorySecurity(dir, AccessControlSections.Access);
                    var rule = FindOurRule(rollback, true);
                    if (rule != null)
                    {
                        rollback.RemoveAccessRuleSpecific(rule);
                        new DirectoryInfo(dir).SetAccessControl(rollback);
                    }
                }
                catch (Exception) { }
            }
            if (markerCreated)
            {
                try { File.Delete(marker); } catch (Exception) { }
            }
            throw;
        }
    }

    private static FileLockResult UnlockDirectory(string dir)
    {
        var security = new DirectorySecurity(dir, AccessControlSections.Access);
        var rule = FindOurRule(security, true);
        if (rule == null)
        {
            if (HasInheritedDeny(security, true))
                return LockedByParent();
            TryDeleteDirMarker(dir);
            return new FileLockResult { Ok = true, Locked = false, Message = "该文件夹当前未锁定。" };
        }

        security.RemoveAccessRuleSpecific(rule);
        new DirectoryInfo(dir).SetAccessControl(security);
        TryDeleteDirMarker(dir);

        return new FileLockResult
        {
            Ok = true,
            Locked = false,
            Message = "已解除文件夹的防误删锁定。"
        };
    }

    private static FileSystemAccessRule? FindOurRule(FileSystemSecurity security, bool directory)
    {
        SecurityIdentifier sid = CurrentUser();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Deny) continue;
            if (rule.IdentityReference is not SecurityIdentifier ruleSid || !ruleSid.Equals(sid)) continue;
            FileSystemRights required = directory ? DirCore : FileRights;
            FileSystemRights allowed = directory ? DirRights : FileRights;
            if ((rule.FileSystemRights & required) != required) continue;
            if ((rule.FileSystemRights & ~(allowed | FileSystemRights.Synchronize)) != 0) continue;
            if (directory && rule.InheritanceFlags !=
                (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) continue;
            return rule;
        }
        return null;
    }

    private static bool HasInheritedDeny(FileSystemSecurity security, bool directory)
    {
        SecurityIdentifier sid = CurrentUser();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Deny || !rule.IsInherited) continue;
            if (rule.IdentityReference is not SecurityIdentifier ruleSid || !ruleSid.Equals(sid)) continue;
            FileSystemRights required = directory ? DirCore : FileRights;
            if ((rule.FileSystemRights & required) == required) return true;
        }
        return false;
    }

    private static void RestoreAttributes(string file)
    {
        int? original = ReadAttributeMarker(file);
        if (original.HasValue)
            File.SetAttributes(file, (FileAttributes)original.Value);
        else
        {
            FileAttributes attrs = File.GetAttributes(file);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        }
    }

    private static void WriteAttributeMarker(string file, int attributes)
    {
        using var fs = new FileStream(file + AttributeStream,
            FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(fs);
        writer.Write(attributes);
    }

    private static int? ReadAttributeMarker(string file)
    {
        try
        {
            using var fs = new FileStream(file + AttributeStream,
                FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(fs);
            return int.TryParse(reader.ReadToEnd(), out int value) ? value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void TryDeleteAttributeMarker(string file)
    {
        try { File.Delete(file + AttributeStream); }
        catch (Exception) { }
    }

    private static void TryDeleteDirMarker(string dir)
    {
        string marker = Path.Combine(dir, DirMarkerName);
        try
        {
            if (!File.Exists(marker)) return;
            string text = "";
            try { text = File.ReadAllText(marker); } catch (Exception) { }
            if (text.StartsWith("FolderVault", StringComparison.Ordinal))
                File.Delete(marker);
        }
        catch (Exception) { }
    }

    private static string Normalize(string path)
    {
        string full = Path.GetFullPath(path.Trim().Trim('"'));
        full = PathSafety.ExpandLongPath(full);
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static SecurityIdentifier CurrentUser() =>
        WindowsIdentity.GetCurrent().User ?? throw new UnauthorizedAccessException("无法识别当前用户。");

    private static FileLockResult Fail(string message) =>
        new() { Ok = false, Locked = false, Message = message };

    private static FileLockResult AlreadyLockedByParent() =>
        new()
        {
            Ok = true,
            Locked = true,
            InheritedOnly = true,
            Message = "该项目已由上级文件夹的权限锁定，当前无法重复锁定或在此解除。"
        };

    private static FileLockResult LockedByParent() =>
        new()
        {
            Ok = false,
            Locked = true,
            Message = "该项目由上级文件夹的权限锁定，请在上级文件夹上解除锁定。"
        };
}
