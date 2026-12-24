using System.Globalization;
using Microsoft.Win32;

namespace FolderVault;

internal enum EnvLevel
{
    Ok = 0,
    Advice = 1,
    Warning = 2,
    Blocking = 3
}

internal sealed class EnvFinding
{
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string NextStep { get; init; } = "";
    public EnvLevel Level { get; init; }

    public string LevelText => Level switch
    {
        EnvLevel.Ok => "正常",
        EnvLevel.Advice => "建议",
        EnvLevel.Warning => "提醒",
        _ => "需处理"
    };
}

/// <summary>
/// Q-25：环境体检。只读检查"这台机器能不能好好用保险箱"，不修改任何系统设置。
/// 结论都带"下一步"，避免只报问题不给办法。
/// </summary>
internal sealed class EnvironmentReport
{
    public List<EnvFinding> Findings { get; } = new();

    public bool HasProblems => Findings.Exists(f => f.Level >= EnvLevel.Warning);
    public EnvLevel Worst => Findings.Count == 0 ? EnvLevel.Ok : Findings.Max(f => f.Level);

    public string Summary
    {
        get
        {
            if (Findings.Count == 0) return "没有发现环境问题。";
            int bad = Findings.Count(f => f.Level == EnvLevel.Blocking);
            int warn = Findings.Count(f => f.Level == EnvLevel.Warning);
            if (bad > 0) return $"有 {bad} 项必须先处理，{warn} 项需要注意。";
            if (warn > 0) return $"有 {warn} 项需要注意；其余正常。";
            return "没有阻塞问题，只有一些可选建议。";
        }
    }

    public string ToText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("FolderVault 环境体检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.AppendLine(Summary);
        sb.AppendLine();
        foreach (var f in Findings)
        {
            sb.AppendLine("[" + f.LevelText + "] " + f.Title);
            if (f.Detail.Length > 0) sb.AppendLine("  说明：" + f.Detail.Replace("\n", "\n        ", StringComparison.Ordinal));
            if (f.NextStep.Length > 0) sb.AppendLine("  下一步：" + f.NextStep.Replace("\n", "\n          ", StringComparison.Ordinal));
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

internal static class EnvironmentCheck
{
    /// <summary>扫描本机各卷、用户库与数据目录，返回体检结论。不抛异常。</summary>
    public static EnvironmentReport Scan()
    {
        var report = new EnvironmentReport();
        try { CheckVolumes(report); }
        catch (Exception) { }
        try { CheckOneDrive(report); }
        catch (Exception) { }
        try { CheckExclusions(report); }
        catch (Exception) { }
        return report;
    }

    /// <summary>给首次向导用的一行摘要（不弹窗、不涉及隐私路径）。</summary>
    public static string SummaryLine()
    {
        try
        {
            var report = Scan();
            string volumes = DescribeVolumeFormats();
            return report.HasProblems
                ? volumes + "；环境体检发现 " + report.Findings.Count(f => f.Level >= EnvLevel.Warning) +
                  " 项需要注意（工具 → 环境体检）"
                : volumes + "；环境检查通过";
        }
        catch (Exception)
        {
            return "环境检查未能完成（不影响使用）";
        }
    }

    private static string DescribeVolumeFormats()
    {
        var parts = new List<string>();
        foreach (string root in SafeVolumeRoots())
        {
            try
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                parts.Add(drive.Name.TrimEnd('\\') + " " + drive.DriveFormat);
            }
            catch (Exception) { }
        }
        return parts.Count == 0 ? "未发现固定磁盘" : "磁盘：" + string.Join("、", parts.Take(6));
    }

    /// <summary>
    /// V02：卷枚举入口。正式构建枚举真实驱动器；测试构建只返回已批准的合成隔离根（未配置即抛异常停止），
    /// 绝不枚举真实驱动器或真实卷根。
    /// </summary>
    private static IEnumerable<string> SafeVolumeRoots()
    {
#if FOLDERVAULT_TESTHOOK
        foreach (string r in TestIsolation.ApprovedVolumeRoots()) yield return r;
        yield break;
#else
        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); }
        catch (Exception) { yield break; }
        foreach (var d in drives)
        {
            string? root = null;
            try { root = d.RootDirectory.FullName; } catch (Exception) { }
            if (!string.IsNullOrEmpty(root)) yield return root!;
        }
#endif
    }

    private static void CheckVolumes(EnvironmentReport report)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();

        try { roots.Add(Path.GetPathRoot(AppPaths.Root) ?? "C:\\"); }
        catch (Exception) { }

        foreach (string root in SafeVolumeRoots())
        {
            try
            {
                var d = new DriveInfo(root);
                if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
                roots.Add(d.RootDirectory.FullName);
            }
            catch (Exception) { }
        }

        var ntfs = new List<string>();
        foreach (var root in roots)
        {
            if (!seen.Add(root)) continue;

            string format;
            long free;
            try
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    report.Findings.Add(new EnvFinding
                    {
                        Level = EnvLevel.Warning,
                        Title = root + " 当前不可用",
                        Detail = "这个磁盘现在读不到（可能已拔出或被占用）。放在它上面的加密文件暂时无法恢复。",
                        NextStep = "需要时接回该磁盘，然后在主界面点「刷新」。"
                    });
                    continue;
                }
                format = drive.DriveFormat ?? "";
                free = drive.AvailableFreeSpace;
            }
            catch (Exception) { continue; }

            if (string.Equals(format, "NTFS", StringComparison.OrdinalIgnoreCase))
            {
                ntfs.Add(root.TrimEnd('\\'));
            }
            else if (string.Equals(format, "ReFS", StringComparison.OrdinalIgnoreCase))
            {
                report.Findings.Add(new EnvFinding
                {
                    Level = EnvLevel.Warning,
                    Title = root + " 是 ReFS 文件系统",
                    Detail = "ReFS 有权限控制，但 FolderVault 依赖 NTFS 的原子改名与备用数据流来保证" +
                             "「断电也不丢数据」；在 ReFS 上可能被拒绝，或无法还原原来的权限与锁定标记。",
                    NextStep = "把要加密的项目放在 NTFS 分区；或先复制到 NTFS 磁盘再加密。"
                });
            }
            else
            {
                report.Findings.Add(new EnvFinding
                {
                    Level = EnvLevel.Blocking,
                    Title = root + " 的文件系统是 " + (format.Length == 0 ? "未知" : format) + "，不受支持",
                    Detail = "这种文件系统没有 Windows 访问控制（ACL），也没有可靠的原子改名，" +
                             "加密包可能被其他账户读取，断电时还可能留下半截文件。",
                    NextStep = "改用 NTFS 分区的目录；U 盘/移动硬盘请先格式化为 NTFS（会清空数据）。"
                });
            }

            if (free > 0 && free < 2L * 1024 * 1024 * 1024)
            {
                report.Findings.Add(new EnvFinding
                {
                    Level = EnvLevel.Warning,
                    Title = root + " 剩余空间不足 2 GB",
                    Detail = "加密时会先写一份等大的加密包，再删除原文件，所以峰值需要约 2 倍空间。",
                    NextStep = "清理空间，或把项目移到空间充足的磁盘后再加密。"
                });
            }
        }

        if (ntfs.Count > 0)
        {
            report.Findings.Add(new EnvFinding
            {
                Level = EnvLevel.Ok,
                Title = "文件系统检查通过：" + string.Join("、", ntfs) + " 均为 NTFS",
                Detail = "NTFS 支持本程序依赖的权限控制与原子改名。",
                NextStep = ""
            });
        }
    }

    private static void CheckOneDrive(EnvironmentReport report)
    {
        string? oneDrive = null;
        try { oneDrive = Environment.GetEnvironmentVariable("OneDrive"); }
        catch (Exception) { }

        bool dataOnCloud = false;
        try
        {
            string? cloudRoot = oneDrive?.TrimEnd('\\');
            if (!string.IsNullOrEmpty(cloudRoot))
            {
                // 按目录边界判断：C:\Users\me\OneDrive2 不属于 C:\Users\me\OneDrive
                dataOnCloud = string.Equals(AppPaths.Root.TrimEnd('\\'), cloudRoot,
                                   StringComparison.OrdinalIgnoreCase) ||
                              AppPaths.Root.StartsWith(cloudRoot + "\\", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (Exception) { }

        if (dataOnCloud)
        {
            report.Findings.Add(new EnvFinding
            {
                Level = EnvLevel.Warning,
                Title = "程序的数据目录位于 OneDrive 同步范围内",
                Detail = "配置与索引会被同步到云端；多台电脑同时使用还可能互相覆盖，导致记录错乱。",
                NextStep = "把程序复制到本机固定磁盘（如 D:\\Tools\\FolderVault）后再运行。"
            });
            return;
        }

        string? redirected = RedirectedLibraryOnCloud(oneDrive);
        if (redirected != null)
        {
            report.Findings.Add(new EnvFinding
            {
                Level = EnvLevel.Advice,
                Title = "你的「" + redirected + "」文件夹在 OneDrive 里",
                Detail = "加密 OneDrive 里的文件后，本机会把它移进保险箱，但云端或其他设备仍以为文件在，" +
                         "同步端会报「文件丢失/被删除」，并可能把旧副本同步回来。",
                NextStep = "优先加密本机固定磁盘上的目录；确实要加密 OneDrive 目录时，先暂停同步并在完成后手动核对。"
            });
        }
    }

    /// <summary>读注册表判断桌面/文档/图片是否被重定向到 OneDrive；只是提示，不做任何修改。</summary>
    private static string? RedirectedLibraryOnCloud(string? oneDrive)
    {
        if (string.IsNullOrWhiteSpace(oneDrive)) return null;
        string cloudRoot = oneDrive.TrimEnd('\\');
        if (cloudRoot.Length == 0) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            if (key == null) return null;

            foreach (var (name, label) in new[] { ("Desktop", "桌面"), ("Personal", "文档"), ("My Pictures", "图片") })
            {
                if (key.GetValue(name) is not string raw || raw.Length == 0) continue;
                string path = Environment.ExpandEnvironmentVariables(raw).TrimEnd('\\');
                if (string.Equals(path, cloudRoot, StringComparison.OrdinalIgnoreCase) ||
                    path.StartsWith(cloudRoot + "\\", StringComparison.OrdinalIgnoreCase))
                    return label;
            }
        }
        catch (Exception) { }
        return null;
    }

    private static void CheckExclusions(EnvironmentReport report)
    {
        string dataDir;
        string vaultDirs;
        try
        {
            dataDir = AppPaths.Root;
            vaultDirs = AppPaths.CustomRoot.Length > 0
                ? Path.Combine(AppPaths.CustomRoot, AppPaths.UserVaultDirName)
                : "各磁盘根目录下的 " + AppPaths.UserVaultDirName;
        }
        catch (Exception) { return; }

        report.Findings.Add(new EnvFinding
        {
            Level = EnvLevel.Advice,
            Title = "建议把数据目录加入杀毒/备份软件的排除列表",
            Detail = "大文件加密时程序会频繁写入并立即落盘，实时扫描与云备份会明显拖慢速度，" +
                     "个别安全软件还会锁住临时文件导致操作失败。\n" +
                     "数据目录：" + dataDir + "\n保险箱目录：" + vaultDirs,
            NextStep = "在安全软件里加入排除（可选）。不想改也没关系，只是加密大文件时会慢一些；" +
                       "备份软件读不到保险箱目录时，请改用「工具 → 导出配置恢复副本」。"
        });
    }
}
