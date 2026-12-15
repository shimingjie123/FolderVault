using FolderVault;
using Xunit;

namespace FolderVault.Tests;

/// <summary>
/// A-11：自定义保险箱根目录的校验规则。
/// 这些规则决定"整库能不能读到自己的容器"，所以每条拒绝分支都要有用例兜住；
/// 只测纯路径判断，不实际搬文件（搬移由 tests/Program.cs 的端到端用例覆盖）。
/// <para>沙箱放在仓库根的 .screenshots 下：临时目录在 AppData 里，会被"系统目录"规则先拒掉，
/// 测不到后面那些分支。</para>
/// </summary>
public class VaultRootPolicyTests
{
    private static string RepoRoot()
    {
        // tests\bin\UnitTests\Release\net10.0 → 仓库根
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
    }

    private static string Sandbox()
    {
        string dir = Path.Combine(RepoRoot(), ".screenshots", "_unit-rootpolicy",
            Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Drop(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { }
    }

    [Fact(DisplayName = "空串/空白不是合法根目录")]
    public void Validate_RejectsEmpty()
    {
        Assert.False(VaultRootPolicy.Validate("", true).Ok);
        Assert.False(VaultRootPolicy.Validate("   ", true).Ok);
    }

    [Fact(DisplayName = "拒绝网络路径")]
    public void Validate_RejectsUncPath()
    {
        var (ok, _) = VaultRootPolicy.Validate(@"\\server\share\vault", true);
        Assert.False(ok);
    }

    [Fact(DisplayName = "拒绝直接用整个磁盘根目录")]
    public void Validate_RejectsVolumeRoot()
    {
        string root = (Path.GetPathRoot(RepoRoot()) ?? "C:\\").TrimEnd('\\');
        var (ok, _) = VaultRootPolicy.Validate(root, true);
        Assert.False(ok);
    }

    [Fact(DisplayName = "拒绝系统目录（Windows / Program Files）")]
    public void Validate_RejectsSystemTrees()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (windows.Length > 0)
        {
            var (ok, error) = VaultRootPolicy.Validate(Path.Combine(windows, "fv-test-root"), true);
            Assert.False(ok);
            Assert.Contains("系统目录", error);
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles.Length > 0)
            Assert.False(VaultRootPolicy.Validate(Path.Combine(programFiles, "FVTest", "vault"), true).Ok);
    }

    [Fact(DisplayName = "拒绝与数据目录重叠（含子目录）")]
    public void Validate_RejectsDataDirectoryOverlap()
    {
        string data = AppPaths.Root;
        Assert.False(VaultRootPolicy.Validate(data, true).Ok);
        Assert.False(VaultRootPolicy.Validate(Path.Combine(data, "vaultroot"), true).Ok);
    }

    [Fact(DisplayName = "拒绝程序自己所在的目录")]
    public void Validate_RejectsExeDirectory()
    {
        string exeDir = (AppContext.BaseDirectory ?? "").TrimEnd('\\');
        if (exeDir.Length == 0) return;
        var (ok, error) = VaultRootPolicy.Validate(Path.Combine(exeDir, "vaultroot"), true);
        Assert.False(ok);
        Assert.Contains("程序", error);
    }

    [Fact(DisplayName = "已有其它内容的文件夹被拒绝（避免和用户文件混在一起）")]
    public void Validate_RejectsNonEmptyFolder()
    {
        string dir = Sandbox();
        try
        {
            File.WriteAllText(Path.Combine(dir, "note.txt"), "x");
            var (ok, error) = VaultRootPolicy.Validate(dir, true);
            Assert.False(ok);
            Assert.Contains("其它内容", error);
        }
        finally { Drop(dir); }
    }

    [Fact(DisplayName = "已经是保险箱根目录的文件夹不允许再设一次")]
    public void Validate_RejectsExistingRootWithoutMigration()
    {
        string dir = Sandbox();
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, AppPaths.UserVaultDirName));
            Assert.False(VaultRootPolicy.Validate(dir, forMigration: false).Ok);
            // 迁移场景（换位置/修复位置）则要允许
            Assert.True(VaultRootPolicy.Validate(dir, forMigration: true).Ok);
        }
        finally { Drop(dir); }
    }

    [Fact(DisplayName = "路径太长被拒绝（给容器名与 .part 后缀留余量）")]
    public void Validate_RejectsTooLongPath()
    {
        string dir = Sandbox();
        try
        {
            string deep = dir;
            while (deep.Length < 230)
                deep = Path.Combine(deep, "0123456789abcdef");
            var (ok, error) = VaultRootPolicy.Validate(deep, true);
            Assert.False(ok);
            Assert.Contains("路径太长", error);
        }
        finally { Drop(dir); }
    }

    [Fact(DisplayName = "未创建的浅层目录通过校验（首次指定时目录还不存在）")]
    public void Validate_AcceptsMissingShallowFolder()
    {
        string parent = Sandbox();
        try
        {
            string target = Path.Combine(parent, "vaultdata");
            var (ok, error) = VaultRootPolicy.Validate(target, true);
            Assert.True(ok, error);
        }
        finally { Drop(parent); }
    }

    [Fact(DisplayName = "Normalize 去掉引号与尾部斜杠，空值归一为空串")]
    public void Normalize_TrimsQuotesAndTrailingSeparator()
    {
        string path = Path.Combine(RepoRoot(), "vaultnorm");
        Assert.Equal(Path.GetFullPath(path), VaultRootPolicy.Normalize("\"" + path + "\\\\\""));
        Assert.Equal("", VaultRootPolicy.Normalize("  "));
    }

    [Fact(DisplayName = "IsUsable 只认已存在的目录")]
    public void IsUsable_RequiresExistingDirectory()
    {
        string dir = Sandbox();
        try
        {
            Assert.True(VaultRootPolicy.IsUsable(dir));
            Assert.False(VaultRootPolicy.IsUsable(Path.Combine(dir, "missing")));
            Assert.False(VaultRootPolicy.IsUsable(""));
        }
        finally { Drop(dir); }
    }
}