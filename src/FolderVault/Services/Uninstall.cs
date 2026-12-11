using System.Globalization;
using System.Text;

namespace FolderVault;

internal sealed class UninstallState
{
    public List<RecoveryRecord> Journals { get; } = new();
    public List<string> CorruptJournals { get; } = new();
    public int Locks { get; set; }
    public bool MenuRegistered { get; set; }
    public bool DesktopShortcut { get; set; }
    public bool StartShortcut { get; set; }
    public int TempOpenDirs { get; set; }
    public long DataBytes { get; set; }
}

/// <summary>Q-20：卸载向导的检查与清理动作（UI 之外的部分，便于测试）。</summary>
internal static class Uninstall
{
    public static UninstallState Inspect(IVaultService svc)
    {
        var state = new UninstallState();
        try
        {
            var (all, corrupt) = svc.InspectJournals();
            state.Journals.AddRange(all);
            state.CorruptJournals.AddRange(corrupt);
        }
        catch (Exception ex) { Audit.Log("uninstall", "journal-scan-fail|" + ex.GetType().Name); }

        state.Locks = svc.LockedPaths.Count;
        state.MenuRegistered = ShellMenu.IsRegistered();
        state.DesktopShortcut = Shortcuts.Exists(Shortcuts.DesktopLink);
        state.StartShortcut = Shortcuts.Exists(Shortcuts.StartMenuLink);
        state.DataBytes = DirectorySize(AppPaths.Root);

        try
        {
            if (Directory.Exists(AppPaths.TempRoot))
                state.TempOpenDirs = Directory.GetDirectories(AppPaths.TempRoot, "open_*").Length;
        }
        catch (Exception) { state.TempOpenDirs = 0; }
        return state;
    }

    public static string SizeText(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return v.ToString(u == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[u];
    }

    /// <summary>生成"等本进程退出后再删除数据目录"的脚本（不会立即执行）。</summary>
    public static string WriteRemovalScript(string dataRoot, string tempRoot, int waitPid)
    {
        string dir = Path.Combine(Path.GetTempPath(), "FolderVault");
        Directory.CreateDirectory(dir);
        string script = Path.Combine(dir, "uninstall-" + Guid.NewGuid().ToString("N")[..6] + ".ps1");
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$p = Get-Process -Id " + waitPid.ToString(CultureInfo.InvariantCulture) +
                      " -ErrorAction SilentlyContinue");
        sb.AppendLine("if ($p) { $p.WaitForExit(60000) | Out-Null }");
        sb.AppendLine("Start-Sleep -Seconds 1");
        sb.AppendLine("Remove-Item -LiteralPath " + PsQuote(dataRoot) + " -Recurse -Force");
        sb.AppendLine("Remove-Item -LiteralPath " + PsQuote(tempRoot) + " -Recurse -Force");
        sb.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force");
        File.WriteAllText(script, sb.ToString(), new UTF8Encoding(true));
        return script;
    }

    public static bool LaunchScript(string scriptPath)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            System.Diagnostics.Process.Start(psi);
            Audit.Log("uninstall", "data-removal-scheduled");
            return true;
        }
        catch (Exception ex)
        {
            Audit.Log("uninstall", "schedule-fail|" + ex.GetType().Name);
            return false;
        }
    }

    private static string PsQuote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static long DirectorySize(string dir)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch (Exception) { }
            }
        }
        catch (Exception) { }
        return total;
    }
}
