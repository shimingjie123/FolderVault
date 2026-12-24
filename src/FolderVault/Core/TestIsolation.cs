#if FOLDERVAULT_TESTHOOK
using System.Text;

namespace FolderVault;

/// <summary>
/// V02：测试构建专用的目录隔离闸门（正式构建不定义 FOLDERVAULT_TESTHOOK，整个文件为空）。
/// 测试进程必须显式登记允许访问的合成根目录（FOLDERVAULT_TEST_ROOTS 或 Configure/AllowRoot）；
/// 所有目录发现/枚举入口在测试构建下都只能产生这些已批准根目录下的合成位置：
///   1) 绝不枚举真实驱动器（DriveInfo.GetDrives）或真实卷根；
///   2) 未配置隔离根、或数据目录/测试保险箱根/临时目录不在批准集合内时立即抛异常停止；
///   3) 通过 <see cref="AccessObserver"/> 记录每一个候选路径，供回归测试断言"从未越界"。
/// </summary>
internal static class TestIsolation
{
    public const string RootsEnv = "FOLDERVAULT_TEST_ROOTS";
    public const string DataEnv = "FOLDERVAULT_DATA";
    public const string VaultRootEnv = "FOLDERVAULT_VAULTROOT";

    private static readonly object Gate = new();
    private static readonly List<string> _roots = new();
    private static readonly List<string> _observed = new();

    private static Action<string>? _accessObserver;

    /// <summary>文件/目录访问记录器：每产生一个候选路径都会以 "kind|fullPath" 通知。</summary>
    public static Action<string>? AccessObserver
    {
        get => _accessObserver;
        set => _accessObserver = value;
    }

    public static IReadOnlyList<string> ObservedPaths
    {
        get { lock (Gate) return _observed.ToList(); }
    }

    public static void ClearObserved()
    {
        lock (Gate) _observed.Clear();
    }

    private static void Observe(string kind, string path)
    {
        string line = kind + "|" + path;
        lock (Gate) _observed.Add(line);
        var observer = _accessObserver;
        if (observer != null) { try { observer(line); } catch (Exception) { } }
    }

    public static string Normalize(string path)
    {
        string full = Path.GetFullPath(path.Trim().Trim('"'));
        if (full.Length > 3) full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full;
    }

    private static bool IsInside(string full, string root)
    {
        string p = Normalize(full);
        string r = Normalize(root);
        return p.Equals(r, StringComparison.OrdinalIgnoreCase) ||
               p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> BlockedTrees()
    {
        yield return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    private static void ValidateRoot(string full)
    {
        if (full.Length == 0) throw new InvalidOperationException("测试隔离根目录不能为空。");
        string? volume = Path.GetPathRoot(full);
        if (volume != null && string.Equals(Normalize(volume), full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("测试隔离根目录不能是真实磁盘根：" + full);
        foreach (string blocked in BlockedTrees())
        {
            if (string.IsNullOrWhiteSpace(blocked)) continue;
            if (IsInside(full, blocked))
                throw new InvalidOperationException("测试隔离根目录不能位于真实用户/系统目录内：" + full);
        }
        // 测试根不能是某个真实保险箱目录（.fvaulthide…）本身或它的上级
        if (AppPaths.IsVaultDirectoryPath(full))
            throw new InvalidOperationException("测试隔离根目录不能指向真实保险箱目录：" + full);
    }

    /// <summary>登记一个允许访问的合成根目录（该目录及其全部子目录）。</summary>
    public static void AllowRoot(string root)
    {
        string full = Normalize(root);
        ValidateRoot(full);
        lock (Gate)
        {
            if (!_roots.Any(r => string.Equals(r, full, StringComparison.OrdinalIgnoreCase))) _roots.Add(full);
        }
    }

    public static void DisallowRoot(string root)
    {
        string full = Normalize(root);
        lock (Gate) _roots.RemoveAll(r => string.Equals(r, full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>仅供隔离机制自身的回归测试：清空批准集合并暂时移除环境变量。</summary>
    public static void ResetForTest()
    {
        lock (Gate) _roots.Clear();
    }

    /// <summary>重新设置批准集合（测试进程入口调用）。随后必须通过 <see cref="EnsureEnvironment"/> 的完整校验。</summary>
    public static void Configure(params string[] roots)
    {
        lock (Gate) _roots.Clear();
        foreach (string r in roots)
            if (!string.IsNullOrWhiteSpace(r)) AllowRoot(r);
        EnsureEnvironment();
    }

    private static void EnsureRoots()
    {
        lock (Gate)
        {
            if (_roots.Count > 0) return;
        }
        string? env = Environment.GetEnvironmentVariable(RootsEnv);
        if (string.IsNullOrWhiteSpace(env))
            throw new InvalidOperationException(
                "测试环境隔离未配置：请设置 " + RootsEnv + "（分号分隔的专属临时根目录）或调用 TestIsolation.Configure。" +
                "测试构建拒绝回退到真实用户数据目录、真实保险箱根或真实磁盘。");
        foreach (string part in env.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            AllowRoot(part);
        lock (Gate)
        {
            if (_roots.Count == 0)
                throw new InvalidOperationException("测试环境隔离未配置：环境变量 " + RootsEnv + " 中没有有效目录。");
        }
    }

    public static IReadOnlyList<string> Roots
    {
        get
        {
            EnsureRoots();
            lock (Gate) return _roots.ToList();
        }
    }

    /// <summary>校验某个路径位于已批准的隔离根内；否则立即抛异常停止（绝不把真实位置当成测试位置）。</summary>
    public static string RequireAllowedPath(string path, string what)
    {
        EnsureRoots();
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("测试环境隔离未配置：" + what + " 为空，已停止（禁止回退到真实默认位置）。");
        string full = Normalize(path);
        bool ok;
        lock (Gate) ok = _roots.Any(r => IsInside(full, r));
        Observe(what, full);
        if (!ok)
            throw new InvalidOperationException(
                "测试环境隔离校验失败：" + what + " = " + full + " 不在已批准的隔离根目录内，已停止。" +
                "已批准：" + string.Join("；", Roots));
        return full;
    }

    /// <summary>测试构建下核对数据目录、测试保险箱根与 TEMP/TMP 临时目录都已显式隔离。</summary>
    public static void EnsureEnvironment()
    {
        RequireAllowedPath(Path.Combine(Path.GetTempPath(), "FolderVault"), "临时目录(TEMP/TMP)");
        RequireAllowedPath(Environment.GetEnvironmentVariable(DataEnv) ?? "", "数据目录(" + DataEnv + ")");
        RequireAllowedPath(Environment.GetEnvironmentVariable(VaultRootEnv) ?? "", "测试保险箱根(" + VaultRootEnv + ")");
    }

    /// <summary>测试构建里代替真实驱动器枚举的只读合成根集合：批准根 + 测试保险箱根。</summary>
    public static List<string> ApprovedVolumeRoots()
    {
        var list = new List<string>();
        foreach (string r in Roots)
        {
            Observe("synthetic-root", r);
            list.Add(r);
        }
        string? vault = Environment.GetEnvironmentVariable(VaultRootEnv);
        if (!string.IsNullOrWhiteSpace(vault))
        {
            string full = RequireAllowedPath(vault!, "测试保险箱根(" + VaultRootEnv + ")");
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
        }
        return list;
    }

    /// <summary>测试构建里代替真实卷扫描的保险箱目录：只来自 FOLDERVAULT_VAULTROOT 的合成布局。</summary>
    public static IEnumerable<(string Path, bool Legacy)> VaultDirScopes()
    {
        string? vault = Environment.GetEnvironmentVariable(VaultRootEnv);
        if (string.IsNullOrWhiteSpace(vault)) yield break;
        string full = RequireAllowedPath(vault!, "测试保险箱根(" + VaultRootEnv + ")");
        string baseDir = Path.Combine(full, "vault");
        string userDir = Path.Combine(baseDir, AppPaths.UserVaultDirName);
        Observe("vault-dir", userDir);
        Observe("vault-dir", baseDir);
        yield return (userDir, false);
        yield return (baseDir, true);
    }

    public static string Describe()
    {
        var sb = new StringBuilder();
        sb.Append("roots=").Append(string.Join(";", Roots));
        return sb.ToString();
    }
}
#endif