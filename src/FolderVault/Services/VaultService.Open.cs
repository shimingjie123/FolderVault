using System.Diagnostics;
using System.Formats.Tar;
using System.Security.Cryptography;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：打开（解密到临时目录后用默认程序）
    // ---------- 打开（解到临时目录后用默认程序） ----------

    /// <summary>
    /// 移除"容器已确认丢失"的失效索引记录。仅当所在卷就绪、容器与暂存都不存在时允许；
    /// 走全局锁 + 删除日志 + Persist，与恢复扫描使用同一条收尾路径。
    /// </summary>
    public void PurgeMissing(VaultItem item)
    {
        try
        {
            Store.WithGlobalLock(() => PurgeMissingCore(item));
        }
        catch (Exception ex)
        {
            Audit.Log("purge", Audit.Mask(item.Name) + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    private void PurgeMissingCore(VaultItem staleItem)
    {
        EnsureCurrentConfig();
        EnsureIndexUsable();

        // I07：按 ID 取磁盘最新记录再核对，绝不拿调用方手里的旧路径判断后直接按 ID 删新记录。
        MergeDiskIndexForRewrite();
        var current = Items.FirstOrDefault(x => string.Equals(x.Id, staleItem.Id, StringComparison.OrdinalIgnoreCase))
                      ?? throw new InvalidOperationException("这条记录已不在最新索引中（可能已被其它窗口处理）。");

        if (!IsVolumeReady(current.ContainerPath))
            throw new InvalidOperationException(
                "容器所在磁盘当前不可用，无法确认容器是否真的丢失。请接回该磁盘后再移除记录。");
        if (File.Exists(current.ContainerPath) || Directory.Exists(current.ContainerPath))
            throw new InvalidOperationException("容器文件仍然存在（可能已迁移到新位置），已拒绝移除索引记录并刷新列表。");
        if (!string.IsNullOrEmpty(current.PendingPath) &&
            (File.Exists(current.PendingPath) || Directory.Exists(current.PendingPath)))
            throw new InvalidOperationException("该项目的暂存副本仍然存在，请先重启程序让它自动还原后再试。");

        var rec = new RecoveryRecord
        {
            Kind = Journal.KindDelete,
            Phase = "start",
            Id = current.Id,
            Original = current.OriginalPath,
            Pending = "",
            Container = current.ContainerPath,
            Name = current.Name,
            Sha256 = current.Sha256,
            IsDirectory = current.IsDirectory,
            Size = current.Size,
            Protected = current.Protected,
            HiddenAt = current.HiddenAt
        };
        Journal.Save(rec, EncKey, MacKey);

        RemoveItem(current);
        Persist();
        if (current.Protected) TryUnregisterProtected(current.Id, current.ContainerPath);
        Journal.Clear(rec);

        // 失效的隐藏日志会反复报"容器已损坏且无暂存"，容器确认不存在后一并清掉
        try
        {
            var hideRec = Journal.Load(current.Id, Journal.KindHide, EncKey, MacKey);
            if (hideRec != null &&
                !File.Exists(hideRec.Pending) && !Directory.Exists(hideRec.Pending))
                Journal.Clear(hideRec);
        }
        catch (Exception) { }

        Audit.Log("purge", Audit.Mask(current.Name) + "|ok|" + current.Id[..8]);
    }

    public string Open(VaultItem item, out bool isDirectory, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        EnsureCurrentConfig();

        if (!File.Exists(item.ContainerPath))
            throw new FileNotFoundException("容器文件已丢失：" + item.ContainerPath);

        string ownerTag = Environment.ProcessId + "_" + Store.CurrentProcessStartTicks();
        string work = Path.Combine(AppPaths.TempRoot,
            "open_" + ownerTag + "_" + item.Id[..8] + "_" + Guid.NewGuid().ToString("N")[..6]);

        // Q-13/Q-14：目录改为流式解压，不再额外落一份 data.tar
        SpaceGuard.Ensure(AppPaths.TempRoot,
            SpaceGuard.RequiredForOpen(SafeFileLength(item.ContainerPath), item.IsDirectory), "打开");

        if (!EnsureTempRoot())
        {
            Audit.Log("open", "temp-root-acl-fail");
            throw new UnauthorizedAccessException(
                "无法为临时目录设置“仅当前用户”ACL，已中止打开，避免明文按继承权限暴露。请检查 %TEMP% 的权限设置。");
        }
        Directory.CreateDirectory(work);
        if (!SecurityUtil.SecurePrivateDirectory(work))
        {
            TryDeleteDirectory(work);
            Audit.Log("open", "work-acl-fail");
            throw new UnauthorizedAccessException(
                "无法为临时明文目录设置“仅当前用户”ACL，已中止打开，避免明文按继承权限暴露。请检查 %TEMP% 的权限设置。");
        }
        RegisterPendingCleanup(work);

        byte[] expected = ExpectedHash(item);
        isDirectory = item.IsDirectory;

        try
        {
            // 先认证再落盘：失败时下面 catch 会把半截明文清掉
            VerifyContainer(item.ContainerPath, expected, item.Id, item.OriginalPath, item.IsDirectory, progress, ct);

            if (item.IsDirectory)
            {
                // Q-14：解密流直接喂 TarReader，峰值空间约 1 倍
                string extractDir = Path.Combine(work, "content");
                Directory.CreateDirectory(extractDir);
                ExtractContainerToDirectory(item.ContainerPath, extractDir, expected,
                    item.Id, item.OriginalPath, progress, ct);
                MarkPendingDecrypted(work);
                Audit.Log("open", Audit.Mask(item.Name) + "|ok|" + item.Id[..8]);
                return extractDir;
            }

            string safeName = SafeLeafName(item.Name);
            string dest = Path.Combine(work, safeName);
            DecryptToFile(item.ContainerPath, dest, expected, item.Id, item.OriginalPath, false, progress, ct);
            MarkPendingDecrypted(work);
            Audit.Log("open", Audit.Mask(item.Name) + "|ok|" + item.Id[..8]);
            return dest;
        }
        catch (Exception ex)
        {
            // 未认证明文不留在磁盘上
            TryDeleteDirectory(work);
            Audit.Log("open", Audit.Mask(item.Name) + "|fail|" + ex.GetType().Name);
            throw;
        }
    }

    /// <summary>直接按 .fvlock 文件打开：不依赖索引，先读容器元数据再解密到临时目录。</summary>
    public string OpenProtectedContainer(string containerPath, out bool isDirectory,
        CancellationToken ct = default)
    {
        EnsureCurrentConfig();
        VaultItem item = BuildProtectedItem(containerPath, ct);
        return Open(item, out isDirectory, null, ct);
    }

    /// <summary>直接按 .fvlock 文件恢复到元数据记录的原路径；不依赖索引。</summary>
    public RestoreResult RestoreProtectedContainer(string containerPath, CancellationToken ct = default)
    {
        EnsureCurrentConfig();
        VaultItem item = BuildProtectedItem(containerPath, ct);
        RestoreResult? result = null;
        try
        {
            Store.WithGlobalLock(() => result = RestoreCore(item, null, ct, false));
            return result!;
        }
        catch (Exception ex)
        {
            Audit.Log("restore", Audit.Mask(item.Name) + "|direct-fail|" + ex.GetType().Name);
            throw;
        }
    }

    private VaultItem BuildProtectedItem(string containerPath, CancellationToken ct)
    {
        string full = Normalize(containerPath);
        if (!File.Exists(full))
            throw new FileNotFoundException("找不到密码保护文件：" + full);
        if (!full.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不是 FolderVault 的 .fvlock 密码保护文件。");

        var read = ContainerMeta.ReadWithHashes(full, EncKey, MacKey, ct);
        ContainerMeta meta = read.Meta ?? throw new CryptographicException("容器元数据缺失或损坏。");
        // 后续流程会用 Id 的前 8 位构造临时目录名；这里必须先确认它是合法 GUID，
        // 否则损坏/旧格式容器会抛 ArgumentOutOfRangeException 而不是可读的错误。
        if (!Guid.TryParseExact(meta.Id, "N", out _))
            throw new CryptographicException("容器元数据中的操作 ID 非法，无法打开或恢复。");
        if (string.IsNullOrWhiteSpace(meta.Name) || !Path.IsPathFullyQualified(meta.OriginalPath))
            throw new CryptographicException("容器缺少可用的原文件名或原路径。");

        return new VaultItem
        {
            Id = meta.Id,
            Name = meta.Name,
            OriginalPath = meta.OriginalPath,
            IsDirectory = meta.IsDirectory,
            Size = meta.Size,
            HiddenAt = meta.HiddenAt,
            ContainerPath = full,
            Sha256 = Convert.ToBase64String(read.FullHash),
            PayloadSha256 = read.PayloadHash.Length == 32 ? Convert.ToBase64String(read.PayloadHash) : "",
            ManifestHash = meta.ManifestHash,
            Protected = true
        };
    }

    public static void Launch(string target, bool isDirectory)
    {
        if (isDirectory)
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = "\"" + target + "\"", UseShellExecute = true });
        else
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
    }

    private static readonly string[] ReservedDeviceNames =
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static string SafeLeafName(string name)
    {
        string leaf = Path.GetFileName(name);
        if (string.IsNullOrWhiteSpace(leaf)) leaf = "item";
        foreach (char c in Path.GetInvalidFileNameChars())
            leaf = leaf.Replace(c, '_');

        // Windows 保留设备名（CON/NUL/COM1…）即使带扩展名也不能作为普通文件名
        string stem = leaf.Split('.')[0].TrimEnd(' ', '.');
        if (ReservedDeviceNames.Any(x => string.Equals(x, stem, StringComparison.OrdinalIgnoreCase)))
            leaf = "_" + leaf;

        leaf = leaf.TrimEnd(' ', '.');
        return leaf.Length == 0 ? "item" : leaf;
    }

}
