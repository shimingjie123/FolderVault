using System.Drawing;
using System.Windows.Forms;

namespace FolderVault;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            Audit.Log("startup", Application.ProductVersion);

            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            string first = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";

            switch (first)
            {
                case "--register":
                    ShellMenu.Register(exe);
                    return 0;

                case "--unregister":
                    ShellMenu.Unregister();
                    return 0;

                case "--hide":
                    WarnCleanup(VaultService.CleanupLeftovers());
                    return HideCommand(args.Skip(1).ToArray());

                case "--protect":
                    WarnCleanup(VaultService.CleanupLeftovers());
                    return ProtectCommand(args.Skip(1).ToArray());

                case "--lock":
                    return LockCommand(args.Skip(1).ToArray(), false);

                case "--unlock":
                    return LockCommand(args.Skip(1).ToArray(), true);

                case "--open-locked":
                    WarnCleanup(VaultService.CleanupLeftovers());
                    return OpenLockedCommand(args.Skip(1).ToArray());

                case "--restore-locked":
                    WarnCleanup(VaultService.CleanupLeftovers());
                    return RestoreLockedCommand(args.Skip(1).ToArray());

                default:
                    if (!AcquireUiInstance()) return 0;
                    // 单实例确认后再清理，避免第二个实例误删第一实例正在使用的明文副本
                    WarnCleanup(VaultService.CleanupLeftovers());
                    return UiCommand();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void WarnCleanup(int failed)
    {
        if (failed <= 0) return;
        Audit.Log("cleanup", "startup-failed=" + failed);
        MessageBox.Show($"有 {failed} 个临时明文目录未能自动清理（可能仍被其他程序占用，或含有打开后被编辑过的内容）。\n\n" +
                        "程序已保留现场并写入审计日志。确认不再需要这些明文后，可手动删除 " +
                        Path.Combine(Path.GetTempPath(), "FolderVault") + " 下的对应目录。",
            "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private static int HideCommand(string[] paths)
    {
        var targets = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (targets.Length == 0)
        {
            MessageBox.Show("没有收到要隐藏的项目。请从资源管理器右键文件或文件夹后再试。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc);

        var okList = new List<string>();
        var failList = new List<string>();
        var warningList = new List<string>();

        bool completed = BusyForm.RunCancellable(null,
            targets.Length > 1 ? $"正在加密并隐藏 {targets.Length} 个项目…" : "正在加密并隐藏…",
            (ct, progress) =>
            {
                int done = 0;
                foreach (var p in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report($"正在处理 {++done}/{targets.Length}：{Path.GetFileName(p.TrimEnd('\\'))}");
                    var r = svc.Hide(p, ct);
                    if (r.Ok) okList.Add(Path.GetFileName(r.Path.TrimEnd('\\')));
                    else failList.Add(Path.GetFileName(p.TrimEnd('\\')) + " —— " + r.Message);
                    warningList.AddRange(r.Warnings);
                }
            });

        if (!completed)
        {
            string cancelled = $"操作已取消。\n\n已完成 {okList.Count} 项";
            if (okList.Count > 0) cancelled += "：\n" + string.Join("\n", okList.Take(10));
            if (failList.Count > 0) cancelled += $"\n\n失败 {failList.Count} 项：\n" + string.Join("\n", failList.Take(10));
            MessageBox.Show(cancelled, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        if (failList.Count == 0)
        {
            string msg = $"已隐藏 {okList.Count} 项：\n\n" + string.Join("\n", okList.Take(12)) +
                         "\n\n打开 FolderVault 主程序即可查看和取回。";
            if (warningList.Count > 0)
                msg += "\n\n注意：\n" + string.Join("\n", warningList.Distinct().Take(5));
            MessageBox.Show(msg, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        string result = "";
        if (okList.Count > 0) result += $"成功 {okList.Count} 项：\n" + string.Join("\n", okList.Take(10)) + "\n\n";
        result += $"失败 {failList.Count} 项：\n" + string.Join("\n", failList.Take(10));
        if (warningList.Count > 0) result += "\n\n注意：\n" + string.Join("\n", warningList.Distinct().Take(5));
        MessageBox.Show(result, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return failList.Count > 0 && okList.Count == 0 ? 1 : 0;
    }

    private static int ProtectCommand(string[] paths)
    {
        var targets = CleanTargets(paths);
        if (targets.Length == 0)
        {
            MessageBox.Show("没有收到要加密的项目。请从资源管理器右键文件或文件夹后再试。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        // 文件夹加密后不再是文件夹（变成一个 .fvlock 文件），第一次用很容易意外，先说清楚
        var folders = targets.Where(Directory.Exists)
            .Select(p => Path.GetFileName(p.TrimEnd('\\')))
            .ToArray();
        if (folders.Length > 0 &&
            MessageBox.Show(
                "下面这些是文件夹：\n\n" + string.Join("\n", folders.Take(8)) +
                (folders.Length > 8 ? $"\n…共 {folders.Length} 个" : "") +
                "\n\n加密后它们会变成同名的 .fvlock 文件（不再是文件夹）。\n" +
                "以后双击 .fvlock 输入主密码即可查看；右键它选「取消加密（恢复原文件）」可以还原，同样需要主密码。\n\n继续吗？",
                "加密文件夹", MessageBoxButtons.OKCancel, MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1) != DialogResult.OK)
            return 0;

        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc);

        var okList = new List<string>();
        var failList = new List<string>();
        var warningList = new List<string>();

        bool completed = BusyForm.RunCancellable(null,
            targets.Length > 1 ? $"正在加密 {targets.Length} 个项目…" : "正在加密…",
            (ct, progress) =>
            {
                int done = 0;
                foreach (string p in targets)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report($"正在处理 {++done}/{targets.Length}：{Path.GetFileName(p.TrimEnd('\\'))}");
                    var r = svc.ProtectInPlace(p, ct);
                    if (r.Ok) okList.Add(Path.GetFileName(r.Path.TrimEnd('\\')));
                    else failList.Add(Path.GetFileName(p.TrimEnd('\\')) + " —— " + r.Message);
                    warningList.AddRange(r.Warnings);
                }
            });

        if (!completed)
        {
            string cancelled = $"操作已取消。\n\n已完成 {okList.Count} 项";
            if (okList.Count > 0) cancelled += "：\n" + string.Join("\n", okList.Take(10));
            if (failList.Count > 0) cancelled += $"\n\n失败 {failList.Count} 项：\n" + string.Join("\n", failList.Take(10));
            MessageBox.Show(cancelled, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        if (failList.Count == 0)
        {
            string msg = $"已加密 {okList.Count} 项：\n\n" + string.Join("\n", okList.Take(12)) +
                         "\n\n原文件/文件夹已替换为同目录下的 .fvlock。双击它并输入主密码即可查看；" +
                         "右键 .fvlock 选「取消加密（恢复原文件）」可以还原，同样需要主密码。" +
                         "\n也可以在 FolderVault 主界面中打开、恢复或彻底删除。";
            if (warningList.Count > 0)
                msg += "\n\n注意：\n" + string.Join("\n", warningList.Distinct().Take(5));
            MessageBox.Show(msg, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        string result = "";
        if (okList.Count > 0) result += $"成功 {okList.Count} 项：\n" + string.Join("\n", okList.Take(10)) + "\n\n";
        result += $"失败 {failList.Count} 项：\n" + string.Join("\n", failList.Take(10));
        if (warningList.Count > 0) result += "\n\n注意：\n" + string.Join("\n", warningList.Distinct().Take(5));
        MessageBox.Show(result, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        return failList.Count > 0 && okList.Count == 0 ? 1 : 0;
    }

    private static int LockCommand(string[] paths, bool unlock)
    {
        var targets = CleanTargets(paths);
        if (targets.Length == 0)
        {
            MessageBox.Show("没有收到要" + (unlock ? "解除锁定" : "锁定") + "的项目。请从资源管理器右键后再试。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        var messages = new List<string>();
        int failed = 0;
        foreach (string path in targets)
        {
            var r = unlock ? FileLock.Unlock(path) : FileLock.Lock(path);
            if (!r.Ok) failed++;
            messages.Add((r.Ok ? "完成" : "失败") + "：" + Path.GetFileName(path.TrimEnd('\\')) +
                         "\n" + r.Message);
        }

        MessageBox.Show(string.Join("\n\n", messages.Take(6)),
            unlock ? "解除防误删锁定" : "锁定防误删",
            MessageBoxButtons.OK, failed > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        return failed > 0 ? 1 : 0;
    }

    private static int OpenLockedCommand(string[] paths)
    {
        var targets = CleanTargets(paths);
        if (targets.Length == 0)
        {
            MessageBox.Show("没有收到要打开的 .fvlock 文件。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        string path = targets[0];
        if (!File.Exists(path) || !path.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("请选择一个 FolderVault 的 .fvlock 密码保护文件。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        if (!VaultService.IsInitialized)
        {
            MessageBox.Show("未找到 FolderVault 配置，无法解密 .fvlock。\n\n" +
                            "请先恢复 %LOCALAPPDATA%\\FolderVault 下的 config.json 或其备份。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc);

        string opened = "";
        bool isDir = false;
        try
        {
            BusyForm.Run(null, "正在解密并打开…",
                () => opened = svc.OpenProtectedContainer(path, out isDir));
            svc.Launch(opened, isDir);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ErrorGuide.Explain(ex, "打开"), "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        MessageBox.Show(
            "已打开，临时明文位于：\n" + opened + "\n\n" +
            "这是临时副本，修改不会写回 .fvlock。下次启动 FolderVault 时会尝试清理。",
            "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    private static int RestoreLockedCommand(string[] paths)
    {
        var targets = CleanTargets(paths);
        if (targets.Length == 0)
        {
            MessageBox.Show("没有收到要恢复的 .fvlock 文件。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        string path = targets[0];
        if (!File.Exists(path) || !path.EndsWith(".fvlock", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show("请选择一个 FolderVault 的 .fvlock 密码保护文件。", "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        if (!VaultService.IsInitialized)
        {
            MessageBox.Show("未找到 FolderVault 配置，无法恢复 .fvlock。\n\n" +
                            "请先恢复 %LOCALAPPDATA%\\FolderVault 下的 config.json 或其备份。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 3;
        }

        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc);

        RestoreResult? result = null;
        try
        {
            bool completed = BusyForm.RunCancellable(null, "正在解密并恢复原文件…",
                (ct, _) => result = svc.RestoreProtectedContainer(path, ct));
            if (!completed)
            {
                MessageBox.Show("已取消恢复。.fvlock 保持原样，没有写入半截明文。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }

            string msg = "已恢复到：\n" + result!.Path;
            if (result.Warnings.Count > 0)
                msg += "\n\n注意：\n" + string.Join("\n", result.Warnings.Distinct().Take(5));
            MessageBox.Show(msg, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ErrorGuide.Explain(ex, "恢复"), "FolderVault",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static string[] CleanTargets(string[] paths) =>
        paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim().Trim('"'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static Mutex? _uiInstance;

    /// <summary>UI 模式单实例：优先跨会话全局名，失败时退回当前会话；无法建立互斥时拒绝启动。</summary>
    private static bool AcquireUiInstance()
    {
        // 全局命名空间创建失败（权限/会话隔离）时才退回 Local；名字已存在说明确有另一个实例
        foreach (var name in new[] { @"Global\FolderVault.UI.v2", @"Local\FolderVault.UI.v2" })
        {
            try
            {
                // CurrentUserOnly 等价于给命名对象加"仅当前用户"ACL，缩小被同机其他账户抢占的窗口；
                // Global 前缀必须显式关闭 CurrentSessionOnly
                bool global = name.StartsWith(@"Global\", StringComparison.OrdinalIgnoreCase);
                var options = new NamedWaitHandleOptions
                {
                    CurrentUserOnly = true,
                    CurrentSessionOnly = !global
                };
                bool created;
                try
                {
                    _uiInstance = new Mutex(true, name, options, out created);
                }
                catch (ArgumentException)
                {
                    // 某些运行时/平台不支持命名对象选项：退回普通命名互斥体
                    _uiInstance = new Mutex(true, name, out created);
                }

                if (created)
                {
                    Audit.Log("startup", "ui-mutex|" + name);
                    return true;
                }

                _uiInstance.Dispose();
                _uiInstance = null;
                MessageBox.Show("FolderVault 已经打开，请在任务栏切换到已有窗口。", "FolderVault",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                _uiInstance?.Dispose();
                _uiInstance = null;
                continue;
            }
            catch (Exception)
            {
                _uiInstance?.Dispose();
                _uiInstance = null;
                continue;
            }
        }

        // fail-closed：无法确认单实例就拒绝启动，避免两个实例并发写数据目录
        Audit.Log("startup", "ui-mutex-fail");
        MessageBox.Show("无法创建单实例互斥体。为避免两个实例并发写入数据目录，程序将退出。\n\n" +
                        "请关闭其他 FolderVault 进程或重启系统后再试。",
            "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return false;
    }

    /// <summary>解锁后先做崩溃恢复，再清历史暂存残留。</summary>
    private static void RunRecovery(VaultService svc)
    {
        try
        {
            var report = svc.RecoverAll();
            svc.SweepPending(out int sweepFailed);

            if (report.AnyActivity)
            {
                string msg = string.Join("\n", report.Messages.Take(12));
                if (report.Messages.Count > 12) msg += $"\n…共 {report.Messages.Count} 条";
                if (report.Corrupt.Count > 0)
                    msg += "\n\n另有 " + report.Corrupt.Count + " 个恢复日志无法解析，已原样保留。";
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    MessageBox.Show((report.Conflicts > 0 ? "检测到需要人工处理的恢复记录：\n\n" : "已完成崩溃恢复：\n\n") + msg,
                        "FolderVault", MessageBoxButtons.OK,
                        report.Conflicts > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
                }
            }

            if (sweepFailed > 0)
            {
                MessageBox.Show($"有 {sweepFailed} 项暂存副本或已失效的索引记录未能自动清理，已保留现场。\n" +
                                "请确认相关文件未被其他程序占用后重试。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.ConfigRestoredFromBackup)
            {
                MessageBox.Show("主配置文件损坏，已从同内容备份恢复。", "FolderVault",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.RotationManifestCleanupFailed)
            {
                MessageBox.Show("主密码轮换已完成，但轮换清单 rotate.json 未能删除。\n\n" +
                                "请手动删除：" + RotationManifest.FilePath + "\n" +
                                "否则旧密码仍可能从该文件恢复新数据密钥。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.KdfUpgradeFailed)
            {
                MessageBox.Show("配置文件的密钥派生参数升级失败（可能权限不足或磁盘空间不足）。\n\n" +
                                "本次仍可正常使用；下次解锁会自动重试。如果反复出现，请检查数据目录权限和磁盘空间。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.IndexUnreadable)
            {
                MessageBox.Show("索引文件当前无法读取（权限不足或被其他程序占用）。\n\n" +
                                "为防止新操作覆盖既有记录，隐藏/恢复/删除/改密已暂停。\n" +
                                "请检查 %LOCALAPPDATA%\\FolderVault 的权限、关闭占用程序后重新启动。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            // 损坏优先于“已从备份恢复”：两者同时出现时不能误报为恢复成功
            if (svc.IndexDamaged)
            {
                MessageBox.Show("索引已损坏且没有可用备份。\n\n容器文件仍完整保存在各磁盘的 .fvaulthide 目录中，" +
                                "请用「工具 → 从容器重建索引」恢复列表。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (svc.IndexRestoredFromBackup)
            {
                string extra = svc.IndexRepairFailed
                    ? "\n\n但修复持久化失败，下次启动可能再次提示；请检查磁盘空间/权限。"
                    : "";
                MessageBox.Show("主索引文件损坏，已自动从同代备份恢复。" + extra,
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.IndexMissing)
            {
                MessageBox.Show("主索引和备份文件都不存在。\n\n" +
                                "容器仍完整保存在保险箱目录中，但为防止新操作覆盖旧记录，隐藏/恢复/删除/改密已暂停。\n" +
                                "请用「工具 → 从容器重建索引」恢复列表。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.IndexRepairFailed && !svc.IndexRestoredFromBackup)
            {
                MessageBox.Show("索引备份修复失败，主索引当前仍可用。请检查磁盘空间和权限，避免主索引日后损坏时无备份可回退。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }

            if (svc.IndexReconciled > 0)
            {
                MessageBox.Show($"从备份恢复时发现 {svc.IndexReconciled} 条记录的容器已不存在（可能已恢复或删除），已自动剔除。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            if (Audit.LastWriteFailed)
            {
                MessageBox.Show("审计日志写入失败，安全事件可能无法记录。请检查数据目录权限和磁盘空间。",
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动恢复未能完成：" + ex.Message +
                            "\n\n在确认恢复记录前，请勿隐藏、恢复或删除数据。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Audit.Log("recover", "startup-fail|" + ex.GetType().Name);
        }
    }

    private static int UiCommand()
    {
        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc);

        // 程序被移动过或注册项缺失/指向错误时，按真实命令行解析结果纠正
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            if (ShellMenu.NeedsRepair(exe)) ShellMenu.Register(exe);
        }
        catch (Exception) { }

        WarnIfPortable();
        Application.Run(new MainForm(svc));
        return 0;
    }

    /// <summary>
    /// 从 U 盘/网络位置运行时提醒：程序可以带走，但数据目录和 .fv 容器留在本机，换机后打不开。
    /// 这是"以为 U 盘就是整个保险箱"的常见误解。
    /// </summary>
    private static void WarnIfPortable()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            string? root = Path.GetPathRoot(exe);
            if (string.IsNullOrEmpty(root)) return;

            var drive = new DriveInfo(root);
            if (drive.DriveType is not (DriveType.Removable or DriveType.Network)) return;

            string where = drive.DriveType == DriveType.Removable ? "可移动盘" : "网络位置";
            MessageBox.Show(
                $"检测到程序正从{where}运行。\n\n" +
                "保险箱数据不在程序旁边：配置与索引保存在本机 %LOCALAPPDATA%\\FolderVault，" +
                "加密容器保存在各固定磁盘的 .fvaulthide 目录。\n\n" +
                "换一台电脑后，同一个 U 盘上的程序无法解密原来的数据，" +
                "除非你同时带走了 config.json 和对应的 .fv 容器。\n\n" +
                "建议：把 FolderVault 复制到本机固定磁盘运行，U 盘只用来携带 .fvlock 和配置备份。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception)
        {
            // 判断失败不影响启动
        }
    }

    /// <summary>确保已初始化并解锁；用户取消返回 null。</summary>
    private static VaultService? EnsureUnlocked()
    {
        try
        {
            if (!VaultService.IsInitialized)
            {
                if (!VaultService.CanInitialize(out string reason))
                {
                    MessageBox.Show(reason, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return null;
                }

                string? pwd = PasswordForm.AskSetPassword();
                if (pwd == null) return null;
                var created = VaultService.Create(pwd);
                TryRegisterMenu();
                OfferSecurityQuestions(created);
                return created;
            }

            string? error = null;
            int attempt = 0;
            int recoveryCancels = 0;
            // 没设置密保时不显示“找回”按钮：点进去只会被告知“未设置”，等于把用户引到死路
            bool hasSecurityQuestions = VaultService.TryGetSecurityQuestionIds(out _);
            while (attempt < 3)
            {
                string? pwd = PasswordForm.AskUnlock(error, hasSecurityQuestions, out bool recoveryRequested);
                if (recoveryRequested)
                {
                    var recovered = SecurityQuestionsForm.TryRecoverPassword();
                    if (recovered != null)
                    {
                        Audit.Log("unlock", "recovered");
                        return recovered;
                    }
                    if (++recoveryCancels >= 3) return null;
                    error = "密保找回未完成，请输入主密码。";
                    continue;
                }
                if (pwd == null) { Audit.Log("unlock", "cancel"); return null; }

                VaultService? svc = null;
                if (File.Exists(RotationManifest.FilePath))
                {
                    // 未完成的改密轮换可能重加密大量容器，显示进度而不是让窗口假死
                    BusyForm.Run(null, "正在完成上次未结束的主密码轮换…",
                        () => svc = VaultService.TryUnlock(pwd));
                }
                else
                {
                    svc = VaultService.TryUnlock(pwd);
                }

                if (svc != null) { Audit.Log("unlock", "ok"); return svc; }

                Audit.Log("unlock", "fail");
                attempt++;

                // 增加交互式重试成本（离线破解成本仍由 KDF 和口令强度决定）
                Thread.Sleep(300 + (attempt - 1) * 500);
                if (attempt >= 3)
                {
                    MessageBox.Show("密码错误次数过多，已退出。\n\n" +
                                    "如果确实记不清了，重新启动后可以点「使用密保问题找回」（前提是设置过密保）。",
                        "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return null;
                }

                int left = 3 - attempt;
                error = "密码不正确。";
                if (pwd.Length > 0 && (char.IsWhiteSpace(pwd[0]) || char.IsWhiteSpace(pwd[^1])))
                    error += "\n注意：输入的开头/结尾带空格或换行，复制时很容易多带。";
                error += $"\n还可以再试 {left} 次，用完程序会退出。";
            }
            return null;
        }
        catch (Exception ex)
        {
            Audit.Log("unlock", "error|" + ex.GetType().Name);
            MessageBox.Show(ex.Message, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
    }

    private static void OfferSecurityQuestions(VaultService svc)
    {
        var choice = MessageBox.Show(
            "是否为保险箱设置密保问题？\n\n" +
            "设置后，忘记主密码时可以凭答案重置密码。\n" +
            "密保问题是父亲、母亲、自己的名字，答案支持中文。\n" +
            "但密保答案可能被离线猜测，安全性低于主密码；请使用准确、稳定的内容，并牢记填写方式。\n\n" +
            "也可以稍后在主界面底部状态栏点击「未设置密保问题，点击设置」，或在「工具 → 设置/更新密保问题」中设置。",
            "设置密保问题", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (choice == DialogResult.Yes) SecurityQuestionsForm.ShowSetup(null, svc);
    }

    private static void TryRegisterMenu()
    {
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            if (!ShellMenu.IsRegistered()) ShellMenu.Register(exe);
        }
        catch (Exception)
        {
            // 注册失败不阻塞主流程，用户可在「工具」菜单里手动注册
        }
    }
}
