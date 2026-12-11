using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：恢复原位 / 取消加密
    // ---------- 恢复 ----------

    public RestoreResult Restore(VaultItem item, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            RestoreResult? result = null;
            Store.WithGlobalLock(() => result = RestoreCore(item, progress, ct, true));
            return result!;
        }
        catch (Exception ex)
        {
            Audit.Log("restore", Audit.Mask(item.Name) + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private RestoreResult RestoreCore(VaultItem item, IProgress<ProgressInfo>? progress,
        CancellationToken ct, bool fromIndex = true)
    {
        EnsureCurrentConfig();
        if (fromIndex) EnsureIndexUsable();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        byte[] expected = ExpectedHash(item);
        string target = MakeUniquePath(item.OriginalPath, item.IsDirectory);
        string targetDir = Path.GetDirectoryName(target) ?? throw new IOException("目标路径无效。");
        // 原盘没接回来时，CreateDirectory 只会抛一句英文“找不到路径”，用户不知道要接盘。
        if (!IsVolumeReady(target))
            throw new InvalidOperationException(
                "原路径所在磁盘当前不可用：" + (Path.GetPathRoot(target) ?? target) +
                "。请接回该磁盘后再恢复；也可以把 .fvlock 文件复制到有该磁盘的机器上恢复。");

        // Q-13：恢复要落一份完整明文，提前确认目标卷空间
        SpaceGuard.Ensure(target,
            SpaceGuard.RequiredForRestore(SafeFileLength(item.ContainerPath)), "恢复原位");

        // 隐藏之后原父目录可能被替换成目录联接；恢复前必须重新校验，避免明文被重定向。
        try
        {
            PathSafety.EnsureNoReparsePoint(targetDir, allowMissing: true);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "恢复目标路径包含符号链接或目录联接，已中止恢复：" + ex.Message, ex);
        }

        Directory.CreateDirectory(targetDir);

        // 工作目录必须与目标同卷，才能用改名完成落盘（跨卷 Move 会失败）
        string work = Path.Combine(targetDir,
            ".fv_restore_" + item.Id[..8] + "_" + Guid.NewGuid().ToString("N")[..6]);

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindRestore,
            Phase = "start",
            Id = item.Id,
            Original = item.OriginalPath,
            Pending = "",
            Container = item.ContainerPath,
            Name = item.Name,
            Sha256 = item.Sha256,
            PayloadSha256 = item.PayloadSha256,
            ManifestHash = item.ManifestHash,
            IsDirectory = item.IsDirectory,
            Size = item.Size,
            Protected = item.Protected,
            HiddenAt = item.HiddenAt,
            Target = target,
            WorkDir = work
        };
        // 旧索引没有 Payload/Manifest 哈希时，从容器补读，保证崩溃收尾能强校验。
        FillRecordHashesFromContainer(rec);
        Journal.Save(rec, EncKey, MacKey);

        var warnings = new List<string>();
        bool moved = false;

        try
        {
            Directory.CreateDirectory(work);
            // 私有 ACL 是临时明文的唯一访问控制；设置失败必须中止，而不是带着宽松继承继续解密
            if (!SecurityUtil.SecurePrivateDirectory(work))
            {
                TryDeleteDirectory(work);
                Journal.Clear(rec);
                throw new UnauthorizedAccessException(
                    "无法为恢复工作目录设置“仅当前用户”ACL，已中止本次恢复，避免明文按父目录继承权限暴露。" +
                    "请检查目标目录的权限设置后重试。");
            }

            // 先只做认证，确认容器完整后才落任何明文字节
            VerifyContainer(item.ContainerPath, expected, item.Id, item.OriginalPath, item.IsDirectory, progress, ct);

            ContainerMeta? meta;
            if (item.IsDirectory)
            {
                // Q-14：流式解压到私有工作目录，不再落地 data.tar，峰值空间降到约 1 倍
                string extractDir = Path.Combine(work, "x");
                Directory.CreateDirectory(extractDir);
                meta = ExtractContainerToDirectory(item.ContainerPath, extractDir, expected,
                    item.Id, item.OriginalPath, progress, ct);

                // 目录分支必须先在私有工作目录里套用原 ACL 再整体改名落地：
                // 否则整棵明文树会先按目标父目录（可能是共享/宽松目录）继承权限，形成暴露窗口
                var snap = BuildSecuritySnapshot(meta, warnings);
                string extractPrivateSddl = SecurityUtil.GetSddl(extractDir, true);
                bool preApplied = false;
                if (snap != null)
                {
                    int aclFailed = SecurityUtil.ApplySnapshot(extractDir, true, snap, warnings);
                    preApplied = aclFailed == 0;
                    if (!preApplied)
                    {
                        warnings.Add("部分安全描述符未能提前恢复。");
                        if (SecurityUtil.SecurePrivateDirectory(extractDir))
                            warnings.Add("已先把还原目录收紧为仅当前用户可访问；落地后会再次尝试恢复原 ACL，请核对。");
                        else
                            warnings.Add("无法收紧还原目录权限，请落地后立即核对权限。");
                    }
                }

                // 先落“将要移动”的阶段，再执行改名；崩溃后即便还没写 moved 也能核对目标。
                rec.Phase = "moving";
                rec.Target = target;
                Journal.Save(rec, EncKey, MacKey);

#if FOLDERVAULT_TESTHOOK
                BeforeCommitMove?.Invoke(target);
#endif
                try
                {
                    target = MoveDirectoryNoClobber(extractDir, target);
                }
                catch (IOException) when (preApplied && !string.IsNullOrEmpty(extractPrivateSddl))
                {
                    // 原 ACL 可能禁止改名所需的 DELETE 权限：恢复私有 ACL 后改名，再在目标上套用
                    SecurityUtil.ApplySddl(extractDir, true, extractPrivateSddl, out _);
                    preApplied = false;
                    target = MoveDirectoryNoClobber(extractDir, target);
                }
                moved = true;
                SaveRestorePhase(rec, "moved", target);
                if (snap != null && !preApplied) ApplyRestoredSecurity(meta, target, true, warnings);
                ApplyMetadata(meta, target, true, warnings);
            }
            else
            {
                string tmp = Path.Combine(work, "data.bin");
                meta = DecryptToFile(item.ContainerPath, tmp, expected, item.Id, item.OriginalPath, false, progress, ct);

                // 文件可在移入目标前先套用原 ACL，避免在目标目录出现短暂的“继承宽松权限”窗口
                bool preApplied = false;
                string privateSddl = "";
                if (meta != null && !string.IsNullOrEmpty(meta.SecurityRoot))
                {
                    privateSddl = SecurityUtil.GetSddl(tmp, false);
                    string? aclWarning = null;
                    if (!string.IsNullOrEmpty(privateSddl) &&
                        SecurityUtil.ApplySddl(tmp, false, meta.SecurityRoot, out aclWarning))
                        preApplied = true;
                    if (aclWarning != null) warnings.Add(aclWarning);
                }

                rec.Phase = "moving";
                rec.Target = target;
                Journal.Save(rec, EncKey, MacKey);

#if FOLDERVAULT_TESTHOOK
                BeforeCommitMove?.Invoke(target);
#endif
                try
                {
                    target = MoveFileNoClobber(tmp, target);
                }
                catch (IOException) when (preApplied && !string.IsNullOrEmpty(privateSddl))
                {
                    // 原 ACL 可能禁止改名所需的 DELETE 权限：恢复私有 ACL 后改名，再在目标上套用
                    SecurityUtil.ApplySddl(tmp, false, privateSddl, out _);
                    preApplied = false;
                    target = MoveFileNoClobber(tmp, target);
                }
                moved = true;
                SaveRestorePhase(rec, "moved", target);
                if (!preApplied) ApplyRestoredSecurity(meta, target, false, warnings);
                ApplyMetadata(meta, target, false, warnings);
            }

            bool containerDeleted = TryDeleteFile(item.ContainerPath);
            if (fromIndex)
            {
                RemoveItem(item);
                Persist();
            }
            else
            {
                // 直接按 .fvlock 恢复：只清理指向“这一份容器”的索引记录。
                // 同一 Id 可能还有另一份 .fvlock（用户复制的副本），不能把它的记录一起删掉。
                var existing = Items.FirstOrDefault(x =>
                    string.Equals(x.Id, item.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(x.ContainerPath, item.ContainerPath, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    RemoveItem(existing);
                    try { Persist(); }
                    catch (Exception ex) { warnings.Add("明文已恢复，但索引记录未能清理：" + ex.Message); }
                }
            }

            if (containerDeleted)
            {
                if (item.Protected)
                {
                    try { UnregisterProtectedContainer(item.Id, item.ContainerPath); }
                    catch (Exception ex)
                    {
                        warnings.Add("明文已恢复，但 .fvlock 台账未能清理：" + ex.Message);
                    }
                }
                Journal.Clear(rec);
            }
            else
            {
                SaveRestorePhase(rec, "delete-pending", target);
                warnings.Add("明文已恢复，但容器未能删除，将在下次启动时重试：" + item.ContainerPath);
                Audit.Log("restore", Audit.Mask(item.Name) + "|container-delete-fail");
            }

            Audit.Log("restore", Audit.Mask(item.Name) + "|ok|" + item.Id[..8]);
            return new RestoreResult { Path = target, Warnings = warnings };
        }
        catch (Exception)
        {
            if (!moved)
            {
                // 还没落地明文：容器和索引保持原样，清掉工作目录即可
                TryDeleteDirectory(work);
                Journal.Clear(rec);
            }
            throw;
        }
        finally
        {
            TryDeleteDirectory(work);
        }
    }

    private void SaveRestorePhase(RecoveryRecord rec, string phase, string target)
    {
        try
        {
            rec.Phase = phase;
            rec.Target = target;
            Journal.Save(rec, EncKey, MacKey);
        }
        catch (Exception ex)
        {
            // Q-09：阶段写不进去时，日志里的旧阶段会误导恢复扫描。
            // 标成 unknown，扫描时按“需要人工确认”处理，而不是当成正常收尾。
            rec.Phase = "unknown";
            Audit.Log("journal", "phase-save-failed|" + rec.Kind + "|" + ex.GetType().Name);
        }
    }

    private static void ApplyRestoredSecurity(ContainerMeta? meta, string target, bool isDir, List<string> warnings)
    {
        var snap = BuildSecuritySnapshot(meta, warnings);
        if (snap == null) return;

        int failed = SecurityUtil.ApplySnapshot(target, isDir, snap, warnings);
        if (failed > 0) warnings.Add("部分安全描述符未能恢复，请手动核对权限。");
    }

    private const FileAttributes RestorableAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
        FileAttributes.Archive | FileAttributes.NotContentIndexed | FileAttributes.Temporary;

    /// <summary>恢复属性/时间戳；失败只警告，不影响已落地的明文。</summary>
    private static void ApplyMetadata(ContainerMeta? meta, string target, bool isDir, List<string> warnings)
    {
        if (meta == null) return;
        try
        {
            if (isDir)
            {
                foreach (var kv in meta.EntryMeta ?? new Dictionary<string, EntryMeta>())
                {
                    string? full = SecurityUtil.CombineRelative(target, kv.Key);
                    if (string.IsNullOrEmpty(full) || (!File.Exists(full) && !Directory.Exists(full)))
                        continue;
                    ApplyOneMetadata(full, Directory.Exists(full), kv.Value.Attributes,
                        kv.Value.CreationTimeUtc, kv.Value.LastWriteTimeUtc, kv.Value.LastAccessTimeUtc);
                }
                // 根目录最后应用，避免写子项又把根目录时间改掉
                ApplyOneMetadata(target, true, meta.Attributes, meta.CreationTimeUtc,
                    meta.LastWriteTimeUtc, meta.LastAccessTimeUtc);
            }
            else
            {
                ApplyOneMetadata(target, false, meta.Attributes, meta.CreationTimeUtc,
                    meta.LastWriteTimeUtc, meta.LastAccessTimeUtc);
            }
        }
        catch (Exception ex)
        {
            warnings.Add("文件属性/时间戳未能完整恢复：" + ex.Message);
        }
    }

    private static void ApplyOneMetadata(string path, bool isDir, int attrs, DateTime creationUtc,
        DateTime lastWriteUtc, DateTime lastAccessUtc)
    {
        if (creationUtc != default)
        {
            if (isDir) Directory.SetCreationTimeUtc(path, creationUtc);
            else File.SetCreationTimeUtc(path, creationUtc);
        }
        if (lastWriteUtc != default)
        {
            if (isDir) Directory.SetLastWriteTimeUtc(path, lastWriteUtc);
            else File.SetLastWriteTimeUtc(path, lastWriteUtc);
        }
        if (lastAccessUtc != default)
        {
            if (isDir) Directory.SetLastAccessTimeUtc(path, lastAccessUtc);
            else File.SetLastAccessTimeUtc(path, lastAccessUtc);
        }

        if (attrs == 0) return;
        var current = File.GetAttributes(path);
        var desired = (FileAttributes)attrs & RestorableAttributes;
        if (isDir) desired |= current & FileAttributes.Directory;
        var merged = (current & ~RestorableAttributes) | desired;
        File.SetAttributes(path, merged);
    }

    private static SecuritySnapshot? BuildSecuritySnapshot(ContainerMeta? meta, List<string> warnings)
    {
        if (meta == null || string.IsNullOrEmpty(meta.SecurityRoot))
        {
            warnings.Add("该容器未保存原 ACL/所有者（旧版本或文件系统不支持），还原后权限按目标目录继承。");
            return null;
        }

        var snap = new SecuritySnapshot { RootSddl = meta.SecurityRoot };
        foreach (var kv in meta.SecurityEntries ?? new Dictionary<string, string>())
            snap.Entries[kv.Key] = kv.Value;
        return snap;
    }

}
