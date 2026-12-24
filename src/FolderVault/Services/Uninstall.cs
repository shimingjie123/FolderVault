using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FolderVault;

internal sealed class UninstallState
{
    public List<RecoveryRecord> Journals { get; } = new();
    public List<string> CorruptJournals { get; } = new();
    /// <summary>Q20：统一未收尾/未核实清单，任何一项存在都不允许进入数据清除阶段。</summary>
    public List<string> BlockingIssues { get; } = new();
    public bool InspectionFailed { get; set; }
    public bool HasBlockingIssues => BlockingIssues.Count > 0 || InspectionFailed;
    public int Locks { get; set; }
    public bool MenuRegistered { get; set; }
    public bool DesktopShortcut { get; set; }
    public bool StartShortcut { get; set; }
    public int TempOpenDirs { get; set; }
    public long DataBytes { get; set; }
}

internal sealed class PendingOpsInfo
{
    public bool MovePending { get; set; }
    public string MovePhase { get; set; } = "";
    public int MoveItems { get; set; }
    public bool RotationPending { get; set; }
    public bool CheckFailed { get; set; }
    public List<string> Issues { get; } = new();
}

internal sealed class UninstallRemovalPlan
{
    public int OwnerPid { get; set; }
    public long OwnerStartTicks { get; set; }
    public string DataRoot { get; set; } = "";
    public string ExpectedConfigSha256 { get; set; } = "";
    public List<string> ApprovedTempDirs { get; set; } = new();
    public List<string> ProtectedTempDirs { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>Q-20 / D04：卸载向导的检查与延迟清理。删除决定永远晚于主程序的真实退出决定。</summary>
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
            if (all.Count > 0)
                state.BlockingIssues.Add("未完成的恢复操作 " + all.Count + " 条（请先在主界面或本向导第 1 步收尾）");
            if (corrupt.Count > 0)
                state.BlockingIssues.Add("损坏/无法解析的恢复日志 " + corrupt.Count + " 个：" +
                                         string.Join("、", corrupt.Take(3).Select(Path.GetFileName)));
        }
        catch (Exception ex)
        {
            state.InspectionFailed = true;
            state.BlockingIssues.Add("恢复日志检查失败（状态未核实）：" + ex.Message);
            Audit.Log("uninstall", "journal-scan-fail|" + ex.GetType().Name);
        }

        try
        {
            var ops = svc.InspectPendingOperations();
            state.BlockingIssues.AddRange(ops.Issues);
            if (ops.CheckFailed) state.InspectionFailed = true;
        }
        catch (Exception ex)
        {
            state.InspectionFailed = true;
            state.BlockingIssues.Add("未收尾操作检查失败（状态未核实）：" + ex.Message);
        }
        if (svc.IndexUnreadable || svc.IndexMissing || svc.IndexDamaged)
            state.BlockingIssues.Add(svc.IndexUnreadable ? "索引当前无法读取（状态未核实）" :
                svc.IndexMissing ? "索引缺失，记录状态未核实（请先重建索引或确认）" : "索引损坏且无可用备份（状态未核实）");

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

    public static UninstallRemovalPlan CreateRemovalPlan(int ownerPid, long ownerStartTicks, string dataRoot,
        IEnumerable<string> approvedTempDirs, IEnumerable<string> protectedTempDirs)
    {
        string fullData = Path.GetFullPath(dataRoot);
        if (!IsSafeDataRoot(fullData))
            throw new ArgumentException("拒绝为非 FolderVault 数据目录生成清理计划。", nameof(dataRoot));

        var protectedSet = new HashSet<string>(protectedTempDirs.Where(IsValidTempChild), StringComparer.OrdinalIgnoreCase);
        var approved = new List<string>();
        foreach (var dir in approvedTempDirs)
        {
            if (!IsValidTempChild(dir)) continue;
            string full = Path.GetFullPath(dir);
            if (protectedSet.Contains(full) || IsKeptMarkerPresent(full)) continue; // 保留副本绝不进入删除清单
            if (!approved.Contains(full, StringComparer.OrdinalIgnoreCase)) approved.Add(full);
        }

        string configSha = File.Exists(AppPaths.ConfigFile) ? ComputeFileSha256(AppPaths.ConfigFile) : "";
        return new UninstallRemovalPlan
        {
            OwnerPid = ownerPid,
            OwnerStartTicks = ownerStartTicks,
            DataRoot = fullData,
            ExpectedConfigSha256 = configSha,
            ApprovedTempDirs = approved,
            ProtectedTempDirs = protectedSet.ToList(),
            CreatedAt = DateTime.Now
        };
    }

    /// <summary>纯判定核心（可直接注入五类场景测试）：任何条件不满足或不确定都返回 false，绝不部分执行。</summary>
    public static bool CanExecuteRemoval(UninstallRemovalPlan plan,
        bool ownerExited, bool ownerIdentityMatches, bool otherVaultInstancesRunning,
        bool configMatchesExpected, out string reason)
    {
        if (!ownerExited) { reason = "主程序尚未退出，取消清理。"; return false; }
        if (!ownerIdentityMatches) { reason = "原进程 PID 已被复用（身份不一致），为避免误操作取消清理。"; return false; }
        if (otherVaultInstancesRunning) { reason = "检测到另一个 FolderVault 实例仍在运行，取消清理。"; return false; }
        if (!configMatchesExpected) { reason = "数据目录的配置在退出过程中发生变化（代际/内容不一致），取消清理。"; return false; }
        if (string.IsNullOrWhiteSpace(plan.DataRoot) || !IsSafeDataRoot(plan.DataRoot))
        {
            reason = "清理计划中的数据目录校验未通过，取消清理。";
            return false;
        }
        var protectedSet = new HashSet<string>(plan.ProtectedTempDirs ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (string dir in plan.ApprovedTempDirs ?? new List<string>())
        {
            if (!IsValidTempChild(dir) || protectedSet.Contains(Path.GetFullPath(dir)) || IsKeptMarkerPresent(dir))
            {
                reason = "某个临时目录在退出前被标记为保留或不再符合清理范围，为保护副本已取消本次清理：" + dir;
                return false;
            }
        }
        reason = "";
        return true;
    }

    /// <summary>满足门禁后才执行：删数据目录 + 仅逐个删明确批准的临时子目录（绝不递归删整个 TempRoot）。</summary>
    public static bool ExecuteRemovalIfSafe(UninstallRemovalPlan plan,
        Func<bool> ownerExited, Func<bool> ownerIdentityMatches, Func<bool> otherVaultInstancesRunning,
        Func<bool> configMatchesExpected, out string reason)
    {
        bool ownerOk, identityOk, otherRunning, configOk;
        try { ownerOk = ownerExited(); } catch { ownerOk = false; }
        try { identityOk = ownerIdentityMatches(); } catch { identityOk = false; }
        try { otherRunning = otherVaultInstancesRunning(); } catch { otherRunning = true; }
        try { configOk = configMatchesExpected(); } catch { configOk = false; }

        if (!CanExecuteRemoval(plan, ownerOk, identityOk, otherRunning, configOk, out reason)) return false;

        try
        {
            if (Directory.Exists(plan.DataRoot))
            {
                ClearReadOnlyRecursive(plan.DataRoot);
                Directory.Delete(plan.DataRoot, true);
            }
        }
        catch (Exception ex)
        {
            reason = "删除数据目录未完成（可能有文件被占用），临时目录已停止处理：" + ex.Message;
            return false;
        }

        int tempFailed = 0;
        foreach (string dir in plan.ApprovedTempDirs)
        {
            try
            {
                // 执行前再复核一次保留标记（用户或另一进程可能在最后一刻标记）
                if (IsKeptMarkerPresent(dir)) continue;
                if (Directory.Exists(dir))
                {
                    ClearReadOnlyRecursive(dir);
                    Directory.Delete(dir, true);
                }
            }
            catch (Exception) { tempFailed++; }
        }
        reason = tempFailed > 0
            ? "数据目录已删除；有 " + tempFailed + " 个已批准的临时目录因占用未删掉，可稍后手动清理。"
            : "已删除数据目录与批准的临时副本。";
        return tempFailed == 0;
    }

    public static bool LaunchExternalCleaner(UninstallRemovalPlan plan)
    {
        try
        {
            string planDir = Path.Combine(Path.GetTempPath(), "FolderVault-uninstall");
            Directory.CreateDirectory(planDir);
            string planPath = Path.Combine(planDir, "plan-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(planPath, JsonSerializer.Serialize(plan), new UTF8Encoding(false));

            string exe = Environment.ProcessPath ?? AppContext.BaseDirectory + "FolderVault.exe";
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--uninstall-cleanup \"" + planPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
            };
            var p = Process.Start(psi);
            if (p == null) return false;
            Audit.Log("uninstall", "data-removal-scheduled-after-exit");
            return true;
        }
        catch (Exception ex)
        {
            Audit.Log("uninstall", "schedule-fail|" + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>由独立子进程调用：最多等待 60 秒让原进程退出，超时/不确定立即终止且不删任何数据。</summary>
    public static int RunExternalCleaner(string planPath, TimeSpan? waitTimeout = null)
    {
        try
        {
            var plan = JsonSerializer.Deserialize<UninstallRemovalPlan>(File.ReadAllText(planPath));
            if (plan == null) return 2;
            TimeSpan timeout = waitTimeout ?? TimeSpan.FromSeconds(60);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (IsOwnerExited(plan, out _)) break;
                Thread.Sleep(250);
            }
            bool exited = IsOwnerExited(plan, out bool identityMatches);
            if (!exited)
            {
                TryWriteResult(planPath, "主程序未在等待时限内退出，已取消清理，未删除任何数据。");
                return 3;
            }

            bool ok = ExecuteRemovalIfSafe(plan,
                () => IsOwnerExited(plan, out _),
                () => identityMatches,
                () => HasOtherVaultProcess(plan.OwnerPid),
                () => ConfigMatches(plan),
                out string reason);
            TryWriteResult(planPath, reason);
            if (ok) { try { File.Delete(planPath); } catch { } }
            return ok ? 0 : 4;
        }
        catch (Exception ex)
        {
            TryWriteResult(planPath, "清理器异常终止（未继续删除）：" + ex.Message);
            return 5;
        }
    }

    public static string WriteRemovalScript(string dataRoot, string tempRoot, int waitPid)
    {
        string dir = Path.Combine(Path.GetTempPath(), "FolderVault");
        Directory.CreateDirectory(dir);
        string script = Path.Combine(dir, "uninstall-" + Guid.NewGuid().ToString("N")[..6] + ".ps1");
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");
        sb.AppendLine("$p = Get-Process -Id " + waitPid.ToString(CultureInfo.InvariantCulture) +
                      " -ErrorAction SilentlyContinue");
        sb.AppendLine("if ($p) { $exited = $p.WaitForExit(60000); if (-not $exited -or -not $p.HasExited) { exit 2 } }");
        sb.AppendLine("$others = Get-Process -Name 'FolderVault' -ErrorAction SilentlyContinue | Where-Object { $_.Id -ne " +
                      waitPid.ToString(CultureInfo.InvariantCulture) + " }");
        sb.AppendLine("if ($others) { exit 3 }");
        sb.AppendLine("# D04: 临时目录不在此递归清扫，仅由程序内门禁按明确清单处理，避免误删保留/活动副本");
        sb.AppendLine("Remove-Item -LiteralPath " + PsQuote(Path.GetFullPath(dataRoot)) + " -Recurse -Force");
        sb.AppendLine("Remove-Item -LiteralPath $PSCommandPath -Force");
        File.WriteAllText(script, sb.ToString(), new UTF8Encoding(true));
        return script;
    }

    public static bool LaunchScript(string scriptPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            Audit.Log("uninstall", "schedule-fail|" + ex.GetType().Name);
            return false;
        }
    }

    private static bool IsOwnerExited(UninstallRemovalPlan plan, out bool identityMatches)
    {
        identityMatches = true;
        try
        {
            var p = Process.GetProcessById(plan.OwnerPid);
            using (p)
            {
                if (p.HasExited) return true;
                if (plan.OwnerStartTicks > 0)
                {
                    long actualTicks;
                    try { actualTicks = p.StartTime.ToUniversalTime().Ticks; }
                    catch { actualTicks = 0; }
                    if (actualTicks > 0 && Math.Abs(actualTicks - plan.OwnerStartTicks) > TimeSpan.FromSeconds(2).Ticks)
                    {
                        identityMatches = false;
                        return false; // PID 被其它进程复用：绝不继续等待或删除
                    }
                }
                return false;
            }
        }
        catch (ArgumentException) { return true; } // 进程已不存在
        catch { return false; } // 查询失败按“未确认退出”处理
    }

    private static bool HasOtherVaultProcess(int excludePid)
    {
        foreach (var p in Process.GetProcessesByName("FolderVault"))
        {
            using (p)
            {
                if (p.Id != excludePid && p.Id != Environment.ProcessId) return true;
            }
        }
        return false;
    }

    private static bool ConfigMatches(UninstallRemovalPlan plan)
    {
        string currentConfig = Path.Combine(plan.DataRoot, "config.json");
        if (plan.ExpectedConfigSha256.Length == 0) return !File.Exists(currentConfig);
        return File.Exists(currentConfig) &&
               string.Equals(ComputeFileSha256(currentConfig), plan.ExpectedConfigSha256, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSafeDataRoot(string fullPath)
    {
        try
        {
            string root = Path.GetPathRoot(fullPath) ?? "";
            if (string.Equals(fullPath.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return false;
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (windows.Length > 0 && fullPath.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            // 必须等于当前 AppPaths.Root，或测试显式创建的数据目录（叶子含 FolderVault / 测试隔离目录名）
            if (string.Equals(fullPath, Path.GetFullPath(AppPaths.Root), StringComparison.OrdinalIgnoreCase)) return true;
            return Path.GetFileName(fullPath).StartsWith("appdata", StringComparison.OrdinalIgnoreCase) ||
                   Path.GetFileName(fullPath).StartsWith("FolderVault", StringComparison.OrdinalIgnoreCase) ||
                   Path.GetFileName(fullPath).StartsWith("fv-data", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool IsValidTempChild(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string tempRoot = Path.GetFullPath(AppPaths.TempRoot).TrimEnd('\\');
            string parent = Path.GetDirectoryName(full)?.TrimEnd('\\') ?? "";
            return string.Equals(parent, tempRoot, StringComparison.OrdinalIgnoreCase) &&
                   Path.GetFileName(full).StartsWith("open_", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool IsKeptMarkerPresent(string dir)
    {
        try
        {
            string marker = Path.Combine(AppPaths.KeepDir, Path.GetFileName(dir.TrimEnd('\\')) + ".keep");
            return File.Exists(marker) || File.Exists(Path.Combine(dir, "keep-open.txt"));
        }
        catch { return true; } // 查询失败按已保留处理
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static void ClearReadOnlyRecursive(string dir)
    {
        foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
        }
    }

    private static void TryWriteResult(string planPath, string text)
    {
        try { File.WriteAllText(planPath + ".result.txt", text, new UTF8Encoding(true)); } catch { }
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
