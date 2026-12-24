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

        // Q-10：全局异常兜底。以前 UI 线程异常会直接"程序停止工作"，既没有崩溃报告也没有下一步指引。
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => HandleCrash(e.Exception, "ui-thread");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            HandleCrash(e.ExceptionObject as Exception, "unhandled");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            HandleCrash(e.Exception, "unobserved-task");
            e.SetObserved();
        };

        try
        {
            Audit.Log("startup", Application.ProductVersion);

            // A-11：先把自定义数据位置读进来（不校验、不抛异常）。
            // 解锁、CLI 与启动加固都要看它，否则自定义位置上的容器会被当成"不存在"。
            try { AppPaths.ReloadCustomRoot(); } catch (Exception) { }

            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            string first = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";

            switch (first)
            {
                case "--uninstall-cleanup":
                    if (args.Length < 2) return 2;
                    return Uninstall.RunExternalCleaner(args[1]);

                case "--register":
                    ShellMenu.Register(exe);
                    return 0;

                case "--unregister":
                    // 安装器卸载时会带上自己的 exe 路径：只清掉指向本安装的注册项，
                    // 免得把同一台机器上便携版（另一处安装）还在用的右键菜单一起删掉。
                    ShellMenu.Unregister(args.Length > 1 ? args[1] : null);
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
                    // 单实例确认后再清理，避免第二个实例误删第一实例正在使用的明文副本。
                    // P-E：启动清理移到主窗口后台执行并显示进度，不再在首屏前同步读取整批临时文件。
                    HardenVaults();
                    return UiCommand();
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    /// <summary>Q-10：写崩溃日志并给出"数据安全 + 下一步"的明确说明。</summary>
    private static void HandleCrash(Exception? ex, string source)
    {
        if (ex == null) return;
        string path = CrashReporter.WriteLog(ex, source);
        try
        {
            MessageBox.Show(
                "程序遇到了意外错误，已停止当前操作。\n\n" +
                "你的加密文件没有被改动；下次启动时程序会自动检查并收尾未完成的操作。\n\n" +
                (path.Length > 0 ? "诊断信息已保存到：\n" + path + "\n\n" : "") +
                "如果反复出现，请把这个文件发给开发者，或用「工具 → 导出诊断信息」补充上下文。",
                "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception) { }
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

    /// <summary>Q-01：启动时把保险箱目录与容器收紧为仅当前账户可访问（只需提示一次，收紧后不再弹）。</summary>
    private static void HardenVaults()
    {
        HardenReport report;
        try { report = VaultService.HardenVaultDirectories(); }
        catch (Exception) { return; }
        if (!report.HasWork) return;

        foreach (var n in report.Hardened) Audit.Log("harden", "ok|" + n);
        foreach (var n in report.Failed) Audit.Log("harden", "failed|" + n);

        var lines = new List<string>();
        lines.AddRange(report.Hardened);
        lines.AddRange(report.Failed);
        MessageBox.Show(string.Join("\n\n", lines) +
                        "\n\n保险箱目录现在只允许当前账户访问（本机管理员与 SYSTEM 除外）。" +
                        "如果某个备份软件需要读取容器，请把它加入排除列表，或改用「导出配置恢复副本」。",
            "FolderVault · 保险箱权限", MessageBoxButtons.OK,
            report.Failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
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
                    var r = svc.Hide(p, ct: ct);
                    if (r.Cancelled) throw new OperationCanceledException(ct); // 已安全回滚：让进度框按“已取消”收尾，而不是记成失败
                    if (r.Ok) okList.Add(Path.GetFileName(r.Path.TrimEnd('\\')));
                    else failList.Add(Path.GetFileName(p.TrimEnd('\\')) + " —— " + r.Message);
                    warningList.AddRange(r.Warnings);
                }
                ct.ThrowIfCancellationRequested();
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
                    var r = svc.ProtectInPlace(p, ct: ct);
                    if (r.Cancelled) throw new OperationCanceledException(ct);
                    if (r.Ok) okList.Add(Path.GetFileName(r.Path.TrimEnd('\\')));
                    else failList.Add(Path.GetFileName(p.TrimEnd('\\')) + " —— " + r.Message);
                    warningList.AddRange(r.Warnings);
                }
                ct.ThrowIfCancellationRequested();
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
            else if (!r.InheritedOnly)
                LockLedger.QueuePending(path, !unlock); // Q-19：无密钥进程先排队，主程序解锁后并入台账
            // 由上级文件夹继承来的锁没有写进这个项目自己的 ACL，登记进台账只会在解除时永远失败，故不入账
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
            VaultService.Launch(opened, isDir);
        }
        catch (Exception ex)
        {
            ErrorCardForm.Show(null, ex, "打开");
            return 1;
        }

        string work = Path.GetDirectoryName(opened) ?? opened;
        var keep = MessageBox.Show(
            "已打开，临时明文位于：\n" + opened + "\n\n" +
            "这是临时副本，修改不会写回 .fvlock。\n\n" +
            "是：保留这份临时副本（不再自动清理，需手动删除）\n" +
            "否：交给下次启动清理（若仍被其他程序占用，会保留）",
            "FolderVault", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
            MessageBoxDefaultButton.Button2);
        if (keep == DialogResult.Yes)
        {
            var kept = VaultService.KeepOpenDirsDetailed(new[] { work });
            if (!kept.AllKept)
                MessageBox.Show("未能写入保留标记，这份临时副本仍可能在下次启动时被清理。\n\n" +
                                "请先把修改另存到其它位置，或修复目录权限后重试。\n位置：" + work + "\n" + opened,
                    "FolderVault", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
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
            ErrorCardForm.Show(null, ex, "恢复");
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

    /// <summary>
    /// Q-11：把启动阶段的所有异常汇总成一页报告。
    /// 以前最多会连弹 8+ 个 MessageBox，用户只能一路点确定；无异常时完全不弹窗。
    /// </summary>
    private sealed class StartupReport
    {
        private readonly List<(string Title, string Detail, bool Warning)> _items = new();

        public int Warnings { get; private set; }
        public bool HasItems => _items.Count > 0;

        public void Add(string title, string detail, bool warning)
        {
            _items.Add((title, detail, warning));
            if (warning) Warnings++;
        }

        public void Show(string caption)
        {
            if (_items.Count == 0) return;

            var lines = new List<string>();
            if (Warnings > 0) lines.Add($"有 {Warnings} 项需要你留意：");
            lines.Add("");

            int i = 0;
            foreach (var (title, detail, warning) in _items)
            {
                i++;
                lines.Add((warning ? "⚠ " : "• ") + title);
                if (!string.IsNullOrWhiteSpace(detail)) lines.Add(detail.TrimEnd());
                if (i < _items.Count) lines.Add("");
            }

            MessageBox.Show(string.Join("\n", lines), caption, MessageBoxButtons.OK,
                Warnings > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
    }

    /// <summary>解锁后先做崩溃恢复，再清历史暂存残留。</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1859:Use concrete types when possible for improved performance",
        Justification = "A-06：UI 与命令行层只依赖 IVaultService，反向指定实现类型会让接口失去意义。")]
    private static void RunRecovery(IVaultService svc, int cleanupFailed = 0)
    {
        var report = new StartupReport();
        try
        {
            var rec = svc.RecoverAll();
            svc.SweepPending(out int sweepFailed);

            if (rec.AnyActivity)
            {
                string msg = string.Join("\n", rec.Messages.Take(12));
                if (rec.Messages.Count > 12) msg += $"\n…共 {rec.Messages.Count} 条";
                if (rec.Corrupt.Count > 0)
                    msg += "\n\n另有 " + rec.Corrupt.Count + " 个恢复日志无法解析，已原样保留。";
                if (rec.Uncleaned.Count > 0)
                    msg += "\n\n有 " + rec.Uncleaned.Count + " 个恢复日志已处理完却删不掉（文件被占用或权限不足）：\n" +
                           string.Join("\n", rec.Uncleaned.Take(5)) +
                           "\n这些日志会一直挡住改密与恢复。关闭占用程序后，用「工具 → 健康检查」重试清理。";
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    report.Add(
                        rec.Conflicts > 0 ? "检测到需要人工处理的恢复记录" : "已完成崩溃恢复",
                        msg,
                        rec.Conflicts > 0 || rec.Uncleaned.Count > 0);
                }
            }

            if (cleanupFailed > 0)
            {
                report.Add("有临时明文目录未能自动清理",
                    $"有 {cleanupFailed} 个临时明文目录未能自动清理（可能仍被其他程序占用，或含有打开后被编辑过的内容）。\n" +
                    "程序已保留现场并写入审计日志。确认不再需要这些明文后，可手动删除 " +
                    Path.Combine(Path.GetTempPath(), "FolderVault") + " 下的对应目录。",
                    true);
            }

            if (sweepFailed > 0)
            {
                report.Add("部分暂存副本未能自动清理",
                    $"有 {sweepFailed} 项暂存副本或已失效的索引记录未能自动清理，已保留现场。\n" +
                    "请确认相关文件未被其他程序占用后重试。",
                    true);
            }

            if (svc.ConfigRestoredFromBackup)
                report.Add("主配置文件损坏，已从同内容备份恢复", "", true);

            if (svc.RotationManifestCleanupFailed)
            {
                report.Add("轮换清单 rotate.json 未能删除",
                    "主密码轮换已完成，但轮换清单未能删除。\n请手动删除：" + RotationManifest.FilePath +
                    "\n否则旧密码仍可能从该文件恢复新数据密钥。",
                    true);
            }

            if (svc.KdfUpgradeFailed)
            {
                report.Add("密钥派生参数升级失败",
                    "配置文件的密钥派生参数升级失败（可能权限不足或磁盘空间不足）。\n" +
                    "本次仍可正常使用；下次解锁会自动重试。如果反复出现，请检查数据目录权限和磁盘空间。",
                    true);
            }

            if (svc.IndexUnreadable)
            {
                report.Add("索引文件当前无法读取",
                    "索引文件当前无法读取（权限不足或被其他程序占用）。\n" +
                    "为防止新操作覆盖既有记录，隐藏/恢复/删除/改密已暂停。\n" +
                    "请检查 %LOCALAPPDATA%\\FolderVault 的权限、关闭占用程序后重新启动。",
                    true);
            }

            // 损坏优先于“已从备份恢复”：两者同时出现时不能误报为恢复成功
            if (svc.IndexDamaged)
            {
                report.Add("索引已损坏且没有可用备份",
                    "容器文件仍完整保存在" + AppPaths.VaultLocationHint() + "中，" +
                    "请用「工具 → 从容器重建索引」恢复列表。",
                    true);
            }
            else if (svc.IndexRestoredFromBackup)
            {
                report.Add("主索引文件损坏，已自动从同代备份恢复",
                    svc.IndexRepairFailed
                        ? "但修复持久化失败，下次启动可能再次提示；请检查磁盘空间/权限。"
                        : "",
                    true);
            }

            if (svc.IndexMissing)
            {
                report.Add("主索引和备份文件都不存在",
                    "容器仍完整保存在保险箱目录中，但为防止新操作覆盖旧记录，隐藏/恢复/删除/改密已暂停。\n" +
                    "请用「工具 → 从容器重建索引」恢复列表。",
                    true);
            }

            if (svc.IndexRepairFailed && !svc.IndexRestoredFromBackup)
            {
                report.Add("索引备份修复失败",
                    "主索引当前仍可用。请检查磁盘空间和权限，避免主索引日后损坏时无备份可回退。",
                    true);
            }

            if (svc.IndexReconciled > 0)
            {
                report.Add("已自动剔除失效记录",
                    $"从备份恢复时发现 {svc.IndexReconciled} 条记录的容器已不存在（可能已恢复或删除），已自动剔除。",
                    false);
            }

            if (Audit.LastWriteFailed)
            {
                report.Add("审计日志写入失败",
                    "安全事件可能无法记录。请检查数据目录权限和磁盘空间。",
                    true);
            }

            if (svc.LedgerDamaged)
            {
                report.Add("加密的文件登记表无法解开",
                    "配置文件里的 .fvlock 登记表无法解密（配置可能被替换，或与其他数据不配套）。\n" +
                    "为避免改密时漏掉 .fvlock，相关操作已暂停。建议先用「工具 → 从容器重建索引」确认数据，" +
                    "再考虑导入正确的配置恢复副本。",
                    true);
            }
            else if (svc.LedgerMigrated)
            {
                report.Add("已把旧版明文登记表升级为加密存储",
                    "配置文件里不再保存 .fvlock 的明文路径。",
                    false);
            }
        }
        catch (Exception ex)
        {
            report.Add("启动恢复未能完成",
                ex.Message + "\n\n在确认恢复记录前，请勿隐藏、恢复或删除数据。",
                true);
            Audit.Log("recover", "startup-fail|" + ex.GetType().Name);
        }

        report.Show("FolderVault · 启动报告");
    }

    private static int UiCommand()
    {
        // Q-24：首次启动先讲清楚怎么用、密码要注意什么、怎么留后路（只弹一次）
        WizardForm.TryShowOnce();

        var svc = EnsureUnlocked();
        if (svc == null) return 3;

        RunRecovery(svc); // 启动临时副本清理改由 MainForm 在后台执行并显示进度（P-E）

        // 程序被移动过或注册项缺失/指向错误时，按真实命令行解析结果纠正
        try
        {
            string exe = Environment.ProcessPath ?? Application.ExecutablePath;
            if (ShellMenu.NeedsRepair(exe)) ShellMenu.Register(exe);
            // Q-24：右键菜单与快捷方式联动——程序挪位置后，已存在的快捷方式一起纠正
            Shortcuts.RepairIfMoved(exe);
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
                "加密容器保存在各固定磁盘的保险箱目录（每个 Windows 账户各一份）。\n\n" +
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
                VaultService? created = null;
                // 600k PBKDF2 + 配置/索引落盘，放后台进度框，避免首启窗口假死
                BusyForm.Run(null, "正在创建保险箱…", () => created = VaultService.Create(pwd));
                TryRegisterMenu();
                OfferRecoveryKey(created!);
                return created;
            }

            string? error = null;
            int attempt = 0;
            int recoveryCancels = 0;
            // 没设置找回方式时不显示对应按钮：点进去只会被告知“未设置”，等于把用户引到死路
            bool hasSecurityQuestions = VaultService.TryGetSecurityQuestionIds(out _);
            bool hasRecoveryKey = VaultService.TryGetRecoveryKeyConfigured();
            while (attempt < 3)
            {
                string? pwd = PasswordForm.AskUnlock(error, hasSecurityQuestions, hasRecoveryKey,
                    out UnlockRecovery recovery);
                if (recovery != UnlockRecovery.None)
                {
                    var recovered = recovery == UnlockRecovery.RecoveryKey
                        ? RecoveryKeyForm.TryRecoverPassword()
                        : SecurityQuestionsForm.TryRecoverPassword();
                    if (recovered != null)
                    {
                        Audit.Log("unlock", "recovered");
                        return recovered;
                    }
                    if (++recoveryCancels >= 3) return null;
                    error = "密码找回未完成，请输入主密码。";
                    continue;
                }
                if (pwd == null) { Audit.Log("unlock", "cancel"); return null; }

                // 解锁本身也包含 600k 次 PBKDF2 和索引读写；统一放后台进度框。
                // 有未完成的改密轮换时，这里还可能重加密大量容器。
                VaultService? svc = null;
                string unlockText = File.Exists(RotationManifest.FilePath)
                    ? "正在完成上次未结束的主密码轮换…"
                    : "正在解锁保险箱…";
                BusyForm.Run(null, unlockText, () => svc = VaultService.TryUnlock(pwd));

                if (svc != null) { Audit.Log("unlock", "ok"); return svc; }

                Audit.Log("unlock", "fail");
                attempt++;

                // 增加交互式重试成本（离线破解成本仍由 KDF 和口令强度决定）
                Thread.Sleep(300 + (attempt - 1) * 500);
                if (attempt >= 3)
                {
                    MessageBox.Show("密码错误次数过多，已退出。\n\n" +
                                    "如果确实记不清了，重新启动后可以点「用恢复密钥找回」或「使用密保问题找回」" +
                                    "（前提是设置过其中一种）。",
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

    private static void OfferRecoveryKey(IVaultService svc)
    {
        var choice = MessageBox.Show(
            "是否为保险箱准备一条后路？\n\n" +
            "推荐现在生成一张「恢复密钥」：12 位、抄在一张纸上即可。忘记主密码时，用它可以把保险箱重新打开。\n" +
            "• 它比密保问题更难猜，也不会因为“答案记错写法”而失效；\n" +
            "• 程序只显示一次，请当场抄好，不要截图发给别人。\n\n" +
            "也可以稍后在主界面底部点「未设置恢复密钥，点击设置」，或在「工具 → 设置恢复密钥」中生成。\n" +
            "密保问题仍在「工具 → 设置/更新密保问题」中，可与恢复密钥同时使用。",
            "设置恢复密钥", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button1);
        if (choice == DialogResult.Yes) RecoveryKeyForm.ShowSetup(null, svc);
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
