using System.Runtime.CompilerServices;
using FolderVault;

namespace FolderVault.Tests;

/// <summary>
/// V02：xUnit 进程入口。在任何测试运行前把临时目录 / 数据目录 / 测试保险箱根重定向到专属隔离目录，
/// 并启用测试隔离闸门；未完成此配置时业务代码会直接抛异常停止，而不是回退到真实用户数据。
/// </summary>
internal static class TestIsolationBootstrap
{
    private static string _work = "";

    [ModuleInitializer]
    internal static void Init()
    {
        string id = Guid.NewGuid().ToString("N")[..8];
        _work = Path.Combine(AppContext.BaseDirectory, "_testtmp", "xunit-" + id);
        string temp = Path.Combine(_work, "tmp");
        string data = Path.Combine(_work, "appdata");
        string vaultRoot = Path.Combine(_work, "vaultroot");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(vaultRoot);

        // 自定义根目录需要放在仓库 .screenshots 下（VaultRootPolicy 拒绝程序目录、临时目录与数据目录）
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\.."));
        string repoScratch = Path.Combine(repoRoot, ".screenshots");

        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", data);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", vaultRoot);
        Environment.SetEnvironmentVariable("FOLDERVAULT_TEST_ROOTS", _work + ";" + repoScratch);
        TestIsolation.Configure(_work, repoScratch);

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { if (Directory.Exists(_work)) Directory.Delete(_work, true); } catch { }
        };
    }
}