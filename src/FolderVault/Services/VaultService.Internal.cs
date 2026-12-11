using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：底层工具与源快照（路径解析、容器定位、属性还原）
    // ---------- 底层工具 ----------

    private static string Normalize(string path)
    {
        string full = Path.GetFullPath(path.Trim().Trim('"'));
        // 8.3 短名（如 PROGRA~1）不展开就能绕过系统目录黑名单
        full = PathSafety.ExpandLongPath(full);
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static readonly string[] BlockedTrees =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    };

    /// <summary>把卷根记进配置：改密时据此发现"曾用过但当前离线"的磁盘，避免漏掉未入索引的容器。</summary>
    private void RememberVolume(string fullPath)
    {
        try
        {
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root)) return;

            var cfg = LoadConfigWithLedger();
            cfg.KnownVolumes ??= new List<string>();
            if (cfg.KnownVolumes.Any(x => string.Equals(x, root, StringComparison.OrdinalIgnoreCase))) return;

            cfg.KnownVolumes.Add(root);
            SaveConfigSealed(cfg);
        }
        catch (Exception)
        {
            // 记录失败不阻塞隐藏；改密守卫仍有索引检查兜底
            Audit.Log("hide", "volume-ledger-fail");
        }
    }

    private static string Validate(string full)
    {
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("找不到该项目：" + full);

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("不支持网络路径。");

        // 符号链接/联接点会绕过路径黑名单，也会让打包过程冲进目标目录（甚至成环）。
        // 必须在解析最终路径之前检查，否则最终组件会被悄悄解析成目标而失去拒绝语义。
        PathSafety.EnsureNoReparsePoint(full);

        // 取得真实最终路径后统一做黑名单与同卷判断，防止中间目录联接或 8.3 短名绕过
        if (PathSafety.TryGetFinalPath(full, out string realPath))
        {
            realPath = realPath.Trim();
            if (realPath.Length > 3)
                realPath = realPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (realPath.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("不支持网络路径。");
            if (Path.IsPathFullyQualified(realPath))
            {
                PathSafety.EnsureNoReparsePoint(realPath);
                full = realPath;
            }
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(root.TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏磁盘根目录。");

        // 只支持本机固定磁盘；映射网络盘、可移动盘与重建扫描范围保持一致
        var drive = new DriveInfo(root);
        if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            throw new InvalidOperationException("仅支持隐藏本机固定磁盘上的项目（当前为 " +
                                                drive.DriveType + "）。");
        // 容器轮换使用 File.Replace（要求 NTFS）；ACL 捕获也依赖 NTFS。
        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "仅支持 NTFS 磁盘（当前为 " + drive.DriveFormat + "）。FAT/exFAT 无法保存 ACL，" +
                "改密轮换也会失败；请把项目移到 NTFS 磁盘或使用其他备份方式。");

        if (PathSafety.IsProtectedRootItem(full))
            throw new InvalidOperationException(
                "这是卷根上的系统文件/目录，隐藏后可能导致系统无法启动或恢复，已拒绝。");

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\');
        if (string.Equals(full, profile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏用户主目录本身。");

        // 任何用户的配置文件根目录（C:\Users\<name>）都不允许整体隐藏，包括其他账户和 Public/Default。
        string? usersRoot = Path.GetDirectoryName(profile);
        if (!string.IsNullOrEmpty(usersRoot) &&
            string.Equals(Path.GetDirectoryName(full), usersRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "不能整体隐藏用户配置文件根目录（" + Path.GetFileName(full) + "）。" +
                "请改为隐藏其中的具体文件或子文件夹。");

        if (IsUserLibraryRoot(full))
            throw new InvalidOperationException(
                "这是 Windows 的用户库目录（" + Path.GetFileName(full) + "）。整个藏起来会让桌面或资源管理器" +
                "突然空掉，其他程序也可能找不到默认保存位置。请改为隐藏其中的具体文件或子文件夹。");

        foreach (var tree in BlockedTrees)
        {
            if (string.IsNullOrEmpty(tree)) continue;
            var t = tree.TrimEnd('\\');
            if (full.StartsWith(t + "\\", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, t, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("系统目录不允许隐藏：" + tree);
        }

        if (AppPaths.IsVaultDirectoryPath(full))
            throw new InvalidOperationException("不能隐藏保险箱自身的数据目录。");

        // 不能把程序自己所在的目录（或它的上级）藏起来：运行中的 exe 会被移走，
        // 快捷方式、右键菜单和本次会话立刻失效，而且现场很难自救。
        string exeDir = (AppContext.BaseDirectory ?? "").TrimEnd(Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        if (exeDir.Length > 0 &&
            (string.Equals(full, exeDir, StringComparison.OrdinalIgnoreCase) ||
             exeDir.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                "不能隐藏 FolderVault 自己所在的目录（或它的上级目录）：" + exeDir +
                "。请先把程序移到别的位置，或只隐藏该目录下的具体文件。");

        string leaf = Path.GetFileName(full);
        if (leaf.StartsWith("~fv~", StringComparison.OrdinalIgnoreCase) ||
            leaf.StartsWith(".fv_restore_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能隐藏 FolderVault 自身的暂存项目。");
        if (leaf.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("这是密码保护文件，请直接打开或恢复，不要再次隐藏/加密。");

        return full;
    }

    /// <summary>
    /// 桌面、文档、下载、图片、音乐、视频、收藏夹、OneDrive 这些"用户库"的根目录不参与隐藏：
    /// 一次误操作就会让整个桌面/资源管理器空掉，且很多程序依赖这些默认路径。
    /// </summary>
    private static bool IsUserLibraryRoot(string full) =>
        PathSafety.UserLibraryRoots().Any(p =>
            string.Equals(full, p.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    private (byte[] PlainHash, byte[] PayloadHash) EncryptPathToContainer(string srcPath, string containerPath,
        ContainerMeta meta, bool isDir, IProgress<ProgressInfo>? progress, CancellationToken ct)
    {
        byte[] frame = ContainerMeta.BuildFrame(meta);
        long total = Math.Max(1, meta.Size + frame.Length);

        using var output = new FileStream(containerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.WriteThrough);
        // Q-12：按真实写出的明文字节上报；目录的 tar 头开销很小，百分比按总量收敛到 100%
        using var counting = new CountingWriteStream(output, total,
            done => progress?.Report(new ProgressInfo(Math.Min(done, total), total, "加密", meta.Name)));
        using var payloadHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var writer = Crypto.CreateContainerWriter(counting, EncKey, MacKey, frame, ct))
        {
            if (isDir)
            {
                // tar 直接写进加密流：磁盘上不再出现明文中间文件
                WriteDirectoryToTar(srcPath, writer, ct);
            }
            else
            {
                using var input = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
                byte[] buf = new byte[81920];
                int n;
                while ((n = input.Read(buf, 0, buf.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    payloadHash.AppendData(buf, 0, n);
                    writer.Write(buf, 0, n);
                }
            }

            writer.Finish();
            counting.Flush();
            output.Flush(true);

            if (writer.PlainHash.Length != 32) throw new CryptographicException("无法计算明文哈希。");
            return (writer.PlainHash, isDir ? Array.Empty<byte>() : payloadHash.GetHashAndReset());
        }
    }

    /// <summary>
    /// 自行递归打包：文件与目录都检查重解析点/EFS，访问失败或超过上限直接中止，
    /// 不再用 TarFile.CreateFromDirectory 的静默跳过语义。
    /// </summary>
    private static void WriteDirectoryToTar(string root, Stream destination, CancellationToken ct)
    {
        using var tar = new TarWriter(destination, TarEntryFormat.Pax, true);

        var stack = new Stack<(string Full, string Rel)>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            stack.Push((entry, Path.GetFileName(entry)));

        int guard = 0;
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (full, rel) = stack.Pop();
            if (++guard > 200_000)
                throw new InvalidOperationException("目录条目超过 200000 个，已中止隐藏。");

            FileAttributes attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("目录内含符号链接/联接点，无法安全打包：" + full +
                                                    PathSafety.ReparseAdvice);
            if ((attrs & FileAttributes.Encrypted) != 0)
                throw new NotSupportedException("不支持 EFS 加密项目，请先解密：" + full);

            if ((attrs & FileAttributes.Directory) != 0)
            {
                var dirEntry = new PaxTarEntry(TarEntryType.Directory, rel + "/")
                {
                    ModificationTime = Directory.GetLastWriteTimeUtc(full)
                };
                tar.WriteEntry(dirEntry);
                foreach (var child in Directory.EnumerateFileSystemEntries(full))
                    stack.Push((child, rel + "/" + Path.GetFileName(child)));
            }
            else
            {
                // 捕获快照后到实际打包之间仍可能被改成硬链接/加 ADS，这里再挡一次。
                PathSafety.EnsureSingleHardLink(full);
                PathSafety.EnsureNoUnsupportedAds(full);
                tar.WriteEntry(full, rel);
            }
        }
    }

    /// <summary>Q-16：独立校验一个容器的 HMAC 与元数据绑定，不写出明文。</summary>
    public (bool Ok, string Error) VerifyItemIntegrity(VaultItem item)
    {
        try
        {
            byte[] hash = string.IsNullOrEmpty(item.Sha256)
                ? Array.Empty<byte>()
                : Convert.FromBase64String(item.Sha256);
            VerifyContainer(item.ContainerPath, hash, item.Id, item.OriginalPath, item.IsDirectory);
            return (true, "");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private void VerifyContainer(string container, byte[] expectedHash, string? expectedId = null,
        string? expectedOriginal = null, bool? expectedIsDir = null, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        long total = SafeFileLength(container);
        using var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        using var counting = new CountingWriteStream(Stream.Null, total,
            done => progress?.Report(new ProgressInfo(Math.Min(done, total), total, "校验")));
        using var sink = new FrameStripStream(counting);
        Crypto.DecryptStream(input, sink, EncKey, MacKey, out var hash, ct);

        ValidateMetaBinding(sink.Meta, expectedId, expectedOriginal, expectedIsDir);
        if (expectedHash.Length > 0 && !CryptographicOperations.FixedTimeEquals(hash, expectedHash))
            throw new CryptographicException("数据校验失败，文件可能已损坏。");
    }

    private ContainerMeta? DecryptToFile(string container, string dest, byte[] expectedHash,
        string? expectedId = null, string? expectedOriginal = null, bool? expectedIsDir = null,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default)
    {
        long total = SafeFileLength(container);
        try
        {
            using (var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920))
            using (var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 81920,
                       FileOptions.WriteThrough))
            using (var counting = new CountingWriteStream(output, total,
                       done => progress?.Report(new ProgressInfo(Math.Min(done, total), total,
                           "解密", Path.GetFileName(dest)))))
            using (var strip = new FrameStripStream(counting))
            {
                Crypto.DecryptStream(input, strip, EncKey, MacKey, out var hash, ct);
                strip.Flush();
                output.Flush(true);

                ValidateMetaBinding(strip.Meta, expectedId, expectedOriginal, expectedIsDir);
                if (expectedHash.Length > 0 && !CryptographicOperations.FixedTimeEquals(hash, expectedHash))
                    throw new CryptographicException("数据校验失败，文件可能已损坏。");
                return strip.Meta;
            }
        }
        catch
        {
            // 流式解密会在 HMAC 校验通过前写出明文字节：失败时这里必须删掉半截明文。
            // 句柄已在 using 块退出时关闭，所以此时删得掉；调用方还会删除整个工作目录，这是第二道保险。
            TryDeleteFile(dest);
            throw;
        }
    }

    /// <summary>
    /// Q-14：目录不再先落 data.tar 再解压。解密流经有界管道直接喂给 TarReader，
    /// 峰值空间从 2 倍降到约 1 倍；同时拒绝路径越界与符号链接/硬链接条目。
    /// </summary>
    private ContainerMeta? ExtractContainerToDirectory(string container, string destDir, byte[] expectedHash,
        string? expectedId = null, string? expectedOriginal = null, IProgress<ProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        long total = SafeFileLength(container);
        using var pipe = new BlockingPipeStream();
        using var input = new FileStream(container, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        var strip = new FrameStripStream(new CountingWriteStream(pipe, total,
            done => progress?.Report(new ProgressInfo(Math.Min(done, total), total, "解密", "目录"))));

        Exception? producerError = null;
        byte[] plainHash = Array.Empty<byte>();
        var producer = Task.Run(() =>
        {
            try
            {
                Crypto.DecryptStream(input, strip, EncKey, MacKey, out plainHash, ct);
                pipe.CompleteWriting();
            }
            catch (Exception ex)
            {
                producerError = ex;
                pipe.Fail(ex);
            }
        }, CancellationToken.None);

        try
        {
            int count = 0;
            using (var tar = new TarReader(pipe, leaveOpen: true))
            {
                while (tar.GetNextEntry() is { } entry)
                {
                    ct.ThrowIfCancellationRequested();
                    if (++count > 200_000)
                        throw new InvalidOperationException("容器内条目超过 200000 个，已中止解压。");

                    string rel = SafeTarRelativePath(entry.Name);
                    if (rel.Length == 0) continue;
                    string full = Path.Combine(destDir, rel);

                    if (entry.EntryType == TarEntryType.Directory)
                    {
                        Directory.CreateDirectory(full);
                        continue;
                    }
                    if (entry.EntryType != TarEntryType.RegularFile)
                        throw new InvalidDataException("容器内含不支持的条目类型（符号链接/硬链接/设备）：" + entry.Name);
                    if (entry.DataStream == null)
                        throw new InvalidDataException("容器内文件条目缺少内容：" + entry.Name);

                    Directory.CreateDirectory(Path.GetDirectoryName(full) ?? destDir);
                    using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
                        entry.DataStream.CopyTo(fs);
                    try { File.SetLastWriteTimeUtc(full, entry.ModificationTime.UtcDateTime); }
                    catch (Exception) { }
                }
            }

            producer.GetAwaiter().GetResult();
            if (producerError != null) throw producerError;

            ValidateMetaBinding(strip.Meta, expectedId, expectedOriginal, true);
            if (expectedHash.Length > 0 && !CryptographicOperations.FixedTimeEquals(plainHash, expectedHash))
                throw new CryptographicException("数据校验失败，文件可能已损坏。");
            return strip.Meta;
        }
        catch
        {
            TryDeleteDirectory(destDir);
            throw;
        }
    }

    /// <summary>tar 条目名 → 安全的相对路径；拒绝绝对路径、盘符、ADS 与 .. 越界。</summary>
    private static string SafeTarRelativePath(string name)
    {
        string normalized = name.Replace('\\', '/').TrimStart('/');
        if (normalized.Length == 0) return "";
        if (normalized.Contains(':', StringComparison.Ordinal))
            throw new InvalidDataException("容器内路径含非法字符：" + name);

        var parts = new List<string>();
        foreach (string part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
                throw new InvalidDataException("容器内路径越界（含 ..）：" + name);
            parts.Add(part);
        }
        return string.Join(Path.DirectorySeparatorChar, parts);
    }

    private static void ValidateMetaBinding(ContainerMeta? meta, string? expectedId,
        string? expectedOriginal, bool? expectedIsDir)
    {
        if (meta == null) throw new CryptographicException("容器元数据缺失或损坏。");
        if (expectedId != null && !string.Equals(meta.Id, expectedId, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("容器与索引记录不匹配。");
        if (expectedOriginal != null &&
            !string.Equals(Path.GetFullPath(meta.OriginalPath), Path.GetFullPath(expectedOriginal),
                StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("容器与原路径记录不匹配。");
        if (expectedIsDir.HasValue && meta.IsDirectory != expectedIsDir.Value)
            throw new CryptographicException("容器类型与索引记录不匹配。");
    }

    private static bool IsVolumeReady(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return false;
            if (root.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            return new DriveInfo(root).IsReady;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static byte[] ExpectedHash(VaultItem item)
    {
        if (string.IsNullOrEmpty(item.Sha256)) return Array.Empty<byte>();
        byte[] hash;
        try { hash = Convert.FromBase64String(item.Sha256); }
        catch (FormatException) { throw new InvalidDataException("索引中的哈希字段损坏，请从容器重建索引。"); }
        if (hash.Length != 32) throw new InvalidDataException("索引中的哈希长度非法，请从容器重建索引。");
        return hash;
    }

    // ---------- 源快照 ----------

    private sealed record EntryState(bool IsDirectory, long Length, DateTime LastWriteUtc);

    private sealed class SourceSnapshot
    {
        public bool IsDirectory;
        public long Length;
        public DateTime LastWriteUtc;
        public long TotalSize;
        public int Attributes;
        public DateTime CreationTimeUtc;
        public DateTime RootLastWriteTimeUtc;
        public DateTime LastAccessTimeUtc;
        public string ManifestHash = "";
        public Dictionary<string, EntryState> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, EntryMeta> EntryMeta { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SecuritySnapshot Security { get; } = new();
    }

    private static SourceSnapshot CaptureSource(string root, bool isDir, bool captureSecurity,
        List<string> warnings, CancellationToken ct = default)
    {
        var snap = new SourceSnapshot { IsDirectory = isDir };

        FileAttributes rootAttrs = File.GetAttributes(root);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("不支持符号链接或目录联接，请先处理成真实文件/目录。" +
                                                PathSafety.ReparseAdvice);
        if ((rootAttrs & FileAttributes.Encrypted) != 0)
            throw new NotSupportedException("不支持 EFS 加密项目，请先解密后再隐藏。");

        var rootInfo = isDir ? (FileSystemInfo)new DirectoryInfo(root) : new FileInfo(root);
        snap.Attributes = (int)rootAttrs;
        snap.CreationTimeUtc = rootInfo.CreationTimeUtc;
        snap.RootLastWriteTimeUtc = rootInfo.LastWriteTimeUtc;
        snap.LastAccessTimeUtc = rootInfo.LastAccessTimeUtc;

        PathSafety.EnsureNoUnsupportedAds(root);
        if (!isDir) PathSafety.EnsureSingleHardLink(root);

        if (captureSecurity)
        {
            snap.Security.RootSddl = SecurityUtil.GetSddl(root, isDir);
            if (string.IsNullOrEmpty(snap.Security.RootSddl))
                warnings.Add("未能读取原项目的安全描述符，还原后将按目标目录继承权限。");
        }

        if (!isDir)
        {
            var fi = new FileInfo(root);
            snap.Length = fi.Length;
            snap.LastWriteUtc = fi.LastWriteTimeUtc;
            snap.TotalSize = fi.Length;
            return snap;
        }

        int guard = 0;
        int securityMissing = 0;
        var stack = new Stack<(string Full, string Rel)>();
        foreach (var entry in EnumerateDirectory(root))
            stack.Push((entry, Path.GetFileName(entry)));

        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (full, rel) = stack.Pop();
            if (++guard > 200_000)
                throw new InvalidOperationException("目录条目超过 200000 个，已中止隐藏。");

            FileAttributes attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("目录内含符号链接/联接点，无法安全打包：" + full +
                                                    PathSafety.ReparseAdvice);
            if ((attrs & FileAttributes.Encrypted) != 0)
                throw new NotSupportedException("不支持 EFS 加密项目，请先解密：" + full);

            bool d = (attrs & FileAttributes.Directory) != 0;
            FileSystemInfo info = d ? new DirectoryInfo(full) : new FileInfo(full);
            snap.EntryMeta[rel] = new EntryMeta
            {
                Attributes = (int)attrs,
                CreationTimeUtc = info.CreationTimeUtc,
                LastWriteTimeUtc = info.LastWriteTimeUtc,
                LastAccessTimeUtc = info.LastAccessTimeUtc
            };

            PathSafety.EnsureNoUnsupportedAds(full);
            if (d)
            {
                snap.Entries[rel] = new EntryState(true, 0, info.LastWriteTimeUtc);
                foreach (var child in EnumerateDirectory(full))
                    stack.Push((child, rel + "/" + Path.GetFileName(child)));
            }
            else
            {
                PathSafety.EnsureSingleHardLink(full);
                var fi = (FileInfo)info;
                snap.Entries[rel] = new EntryState(false, fi.Length, fi.LastWriteTimeUtc);
                snap.TotalSize += fi.Length;
            }

            if (captureSecurity)
            {
                string sddl = SecurityUtil.GetSddl(full, d);
                if (string.IsNullOrEmpty(sddl)) securityMissing++;
                else snap.Security.Entries[rel] = sddl;
            }
        }

        if (captureSecurity && securityMissing > 0)
            warnings.Add(securityMissing + " 个子项未能读取安全描述符，还原后这些子项将按父目录继承权限。");

        snap.ManifestHash = ComputeManifestHash(snap.Entries);
        return snap;
    }

    /// <summary>
    /// 目录清单哈希：相对路径 + 类型 + 文件长度/修改时间；目录时间不参与，
    /// 因为解压时写入子项会改变父目录时间。
    /// </summary>
    private static string ComputeManifestHash(Dictionary<string, EntryState> entries)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var kv in entries.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string line = kv.Value.IsDirectory
                ? "D\t" + kv.Key + "\n"
                : "F\t" + kv.Key + "\t" + kv.Value.Length + "\t" + kv.Value.LastWriteUtc.Ticks + "\n";
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            sha.AppendData(bytes);
        }
        return Convert.ToBase64String(sha.GetHashAndReset());
    }

    private static List<string> EnumerateDirectory(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).ToList();
        }
        catch (Exception ex)
        {
            throw new IOException("无法读取目录（可能权限不足或设备未就绪）：" + dir, ex);
        }
    }

    private static void VerifySourceUnchanged(SourceSnapshot before, string pending, bool isDir,
        CancellationToken ct = default)
    {
        var dummy = new List<string>();
        SourceSnapshot after = CaptureSource(pending, isDir, false, dummy, ct);

        if (!isDir)
        {
            if (after.Length != before.Length || after.LastWriteUtc != before.LastWriteUtc)
                throw new IOException("源文件在隐藏过程中被修改，已取消本次隐藏并保留原文件。");
            return;
        }

        if (after.Entries.Count != before.Entries.Count)
            throw new IOException("源目录在隐藏过程中有文件新增或删除，已取消本次隐藏并保留原目录。");

        foreach (var kv in before.Entries)
        {
            if (!after.Entries.TryGetValue(kv.Key, out var now))
                throw new IOException("源目录在隐藏过程中有文件被删除，已取消本次隐藏并保留原目录。");
            if (now.IsDirectory != kv.Value.IsDirectory ||
                now.Length != kv.Value.Length ||
                now.LastWriteUtc != kv.Value.LastWriteUtc)
                throw new IOException("源目录在隐藏过程中被修改（" + kv.Key + "），已取消本次隐藏并保留原目录。");
        }
    }

}
