using FolderVault;
using Xunit;

namespace FolderVault.Tests;

public sealed class EmptyVaultLocationTests : IDisposable
{
    private readonly string _oldData;
    private readonly string? _oldVault;
    private readonly string _dataDir;
    private readonly string _customRoot;

    public EmptyVaultLocationTests()
    {
        _oldData = Environment.GetEnvironmentVariable("FOLDERVAULT_DATA") ?? "";
        _oldVault = Environment.GetEnvironmentVariable("FOLDERVAULT_VAULTROOT");

        string dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "src", "FolderVault", "FolderVault.csproj")))
            dir = Path.GetDirectoryName(dir)!;
        Assert.False(string.IsNullOrEmpty(dir), "应能找到仓库根目录以放置隔离自定义根");

        _dataDir = Path.Combine(Path.GetTempPath(), "fv-empty-data-" + Guid.NewGuid().ToString("N")[..8]);
        _customRoot = Path.Combine(dir, ".screenshots", "_xunit-empty-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_customRoot);
        Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", _dataDir);
        Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", Path.Combine(_dataDir, "vault-root"));
        AppPaths.SetCustomRoot("", null);
    }

    [Fact(DisplayName = "R01/M04 空保险箱切到自定义根后改密：根配置、历史与运行时根全部保留")]
    public void EmptyVault_CustomRoot_ThenChangePassword_KeepsRoot()
    {
        var svc = VaultService.Create("Empty-R01-Pass1");
        Assert.Empty(svc.Items);

        var moved = svc.MoveVaultRoot(_customRoot);
        Assert.True(moved.Ok, moved.Message);
        Assert.Empty(svc.Items);

        var warnings = svc.ChangePassword("Empty-R01-Pass2");
        Assert.NotNull(warnings);

        var cfg = Store.LoadConfig(out _)!;
        Assert.Equal(Path.GetFullPath(_customRoot), cfg.VaultRoot, ignoreCase: true);
        Assert.Equal(Path.GetFullPath(_customRoot), AppPaths.CustomRoot, ignoreCase: true);

        var unlocked = VaultService.TryUnlock("Empty-R01-Pass2");
        Assert.NotNull(unlocked);
        Assert.Equal(Path.GetFullPath(_customRoot), Store.LoadConfig(out _)!.VaultRoot, ignoreCase: true);
    }

    public void Dispose()
    {
        try
        {
            Environment.SetEnvironmentVariable("FOLDERVAULT_DATA", _oldData);
            Environment.SetEnvironmentVariable("FOLDERVAULT_VAULTROOT", _oldVault);
            AppPaths.ReloadCustomRoot();
        }
        catch { }
        try { if (Directory.Exists(_dataDir)) Directory.Delete(_dataDir, true); } catch { }
        try { if (Directory.Exists(_customRoot)) Directory.Delete(_customRoot, true); } catch { }
    }
}
