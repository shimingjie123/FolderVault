using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace FolderVault;

/// <summary>
/// 极简审计日志：只记录事件类型、对象名和结果，不写完整路径，避免日志本身泄露内容。
/// 写入与轮转都在跨进程文件锁内完成；超过 1 MB 时轮转为 audit.log.1（只保留一份）。
/// </summary>
internal static class Audit
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();

    /// <summary>日志写入失败时置位，UI 可在启动时提示审计不可用。</summary>
    public static bool LastWriteFailed { get; private set; }

    /// <summary>
    /// Q-03：把对象名换成不可逆短标签。同一名称每次得到相同标签（可关联），
    /// 但日志里不再出现“加密了哪个文件”这一信息。
    /// </summary>
    public static string Mask(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return "n=?";
        string name;
        try
        {
            string trimmed = nameOrPath.TrimEnd('\\', '/');
            name = Path.GetFileName(trimmed);
            if (string.IsNullOrEmpty(name)) name = trimmed;
        }
        catch (Exception)
        {
            name = nameOrPath;
        }
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant()));
        return "n=" + Convert.ToHexString(hash, 0, 4).ToLowerInvariant();
    }

    public static void Log(string evt, string detail = "")
    {
        try
        {
            AppPaths.EnsureRoot();
            lock (Gate)
            {
                using var lockFile = AcquireLock();
                string path = Path.Combine(AppPaths.Root, "audit.log");
                Rotate(path);

                string line = string.IsNullOrEmpty(detail)
                    ? $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{evt}{Environment.NewLine}"
                    : $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{evt}\t{detail}{Environment.NewLine}";

                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096);
                byte[] bytes = new UTF8Encoding(false).GetBytes(line);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            LastWriteFailed = false;
        }
        catch (Exception)
        {
            // 日志失败不能影响主流程，但要让调用方知道审计不可用
            LastWriteFailed = true;
        }
    }

    private static FileStream AcquireLock()
    {
        string lockPath = Path.Combine(AppPaths.Root, "audit.lock");
        var deadline = DateTime.UtcNow.AddMilliseconds(2000);
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
                    FileOptions.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow >= deadline) throw;
                Thread.Sleep(25);
            }
        }
    }

    private static void Rotate(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= MaxBytes) return;

            string bak = path + ".1";
            if (File.Exists(bak)) File.Delete(bak);
            File.Move(path, bak);
        }
        catch (Exception) { }
    }
}

/// <summary>
/// Q-10：崩溃日志。只记录异常类型、消息、堆栈与运行环境；
/// 不写完整路径、明文内容或任何密钥材料。
/// </summary>
internal static class CrashReporter
{
    // 驱动盘绝对路径与 UNC 路径：异常消息里几乎总会带上完整路径（文件名、目录结构），
    // 崩溃日志必须把它抹掉，否则日志本身就成了一份"文件名清单"。
    private static readonly Regex AbsolutePath =
        new(@"(?i)(?:[a-z]:\\|\\\\)[^\s""'<>|，。；：、）】」]*", RegexOptions.Compiled);

    /// <summary>把文本里的绝对路径替换成占位符。</summary>
    internal static string Redact(string text) =>
        string.IsNullOrEmpty(text) ? text : AbsolutePath.Replace(text, "<路径>");

    public static string WriteLog(Exception ex, string source)
    {
        try
        {
            AppPaths.EnsureRoot();
            string path = Path.Combine(AppPaths.Root,
                "crash-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".log");
            var lines = new List<string>
            {
                "时间: " + DateTime.Now.ToString("o"),
                "来源: " + source,
                "版本: " + (typeof(Audit).Assembly.GetName().Version?.ToString() ?? "unknown"),
                "系统: " + Environment.OSVersion.VersionString +
                (Environment.Is64BitOperatingSystem ? " (64-bit)" : " (32-bit)"),
                "进程位数: " + (Environment.Is64BitProcess ? "64" : "32"),
                "异常类型: " + ex.GetType().FullName,
                "消息: " + Redact(ex.Message),
                "堆栈:",
                Redact(ex.ToString())
            };
            File.WriteAllLines(path, lines);
            Audit.Log("crash", source + "|" + ex.GetType().Name);
            return path;
        }
        catch (Exception)
        {
            return "";
        }
    }
}

/// <summary>
/// Q-10：诊断信息导出。用于远程排查问题；
/// 刻意不包含完整路径、文件名、明文内容与任何密钥材料。
/// </summary>
internal static class Diagnostics
{
    public static string Build(IVaultService? svc = null)
    {
        var sb = new StringBuilder();
        void Line(string key, string value) => sb.AppendLine(key + ": " + value);

        Line("导出时间", DateTime.Now.ToString("o"));
        Line("程序版本", typeof(Audit).Assembly.GetName().Version?.ToString() ?? "unknown");
        Line("系统", Environment.OSVersion.VersionString +
                      (Environment.Is64BitOperatingSystem ? " (64-bit)" : " (32-bit)"));
        Line("进程位数", Environment.Is64BitProcess ? "64" : "32");
        Line("数据目录所在卷", VolumeOf(AppPaths.Root));
        Line("临时目录所在卷", VolumeOf(AppPaths.TempRoot));

        try
        {
            var cfg = Store.LoadConfig(out _);
            if (cfg == null)
            {
                Line("配置", "不存在或无法读取");
            }
            else
            {
                Line("配置 schema", cfg.Version.ToString(CultureInfo.InvariantCulture));
                Line("KDF 迭代", cfg.KdfIterations.ToString(CultureInfo.InvariantCulture));
                Line("配置代际", Short(cfg.ConfigId));
                Line("密保问题", string.IsNullOrEmpty(cfg.QaWrappedSecret) ? "未设置" : "已设置");
                Line("已登记 .fvlock",
                    (svc?.LedgerCount ?? -1) switch
                    {
                        < 0 => "（加密台账，当前不可读）",
                        var n => n.ToString(CultureInfo.InvariantCulture) + "（加密存储）"
                    });
                Line("曾用卷", string.Join(", ",
                    (cfg.KnownVolumes ?? new List<string>()).Select(VolumeOf)));
            }
        }
        catch (Exception ex)
        {
            Line("配置", "读取失败：" + ex.GetType().Name);
        }

        if (svc != null)
        {
            try
            {
                int dirs = 0, files = 0, missing = 0;
                long total = 0;
                foreach (var it in svc.Items)
                {
                    if (it.IsDirectory) dirs++;
                    else files++;
                    total += Math.Max(0, it.Size);
                    if (!File.Exists(it.ContainerPath)) missing++;
                }
                Line("索引条目", $"共 {svc.Items.Count}（文件夹 {dirs}，文件 {files}）");
                Line("容器缺失", missing.ToString(CultureInfo.InvariantCulture));
                Line("明文总大小", SpaceGuard.HumanSize(total));
            }
            catch (Exception ex)
            {
                Line("索引", "读取失败：" + ex.GetType().Name);
            }
        }

        TryLine(sb, "撤销清单", () => File.Exists(AppPaths.DiscardUndoFile) ? "存在" : "无");
        TryLine(sb, "轮换清单", () => File.Exists(RotationManifest.FilePath) ? "存在（轮换未完成）" : "无");
        TryLine(sb, "恢复日志数", () =>
            Directory.Exists(AppPaths.JournalDir)
                ? Directory.GetFiles(AppPaths.JournalDir).Length.ToString(CultureInfo.InvariantCulture)
                : "0");
        TryLine(sb, "临时明文目录数", () =>
            Directory.Exists(AppPaths.TempRoot)
                ? Directory.GetDirectories(AppPaths.TempRoot, "open_*").Length.ToString(CultureInfo.InvariantCulture)
                : "0");
        TryLine(sb, "崩溃日志", () =>
        {
            var logs = Directory.GetFiles(AppPaths.Root, "crash-*.log").Select(Path.GetFileName);
            return string.Join(", ", logs);
        });

        sb.AppendLine();
        sb.AppendLine("审计事件（最近 200 条，仅时间与事件类型；已省略对象名与路径）:");
        try
        {
            string log = Path.Combine(AppPaths.Root, "audit.log");
            if (File.Exists(log))
            {
                foreach (var line in File.ReadAllLines(log).TakeLast(200))
                {
                    var parts = line.Split('\t');
                    sb.AppendLine(parts.Length >= 2 ? parts[0] + "\t" + parts[1] : line);
                }
            }
        }
        catch (Exception) { }

        return sb.ToString();
    }

    public static bool Export(string file, IVaultService? svc, out string message)
    {
        try
        {
            File.WriteAllText(file, Build(svc), new UTF8Encoding(false));
            message = "诊断信息已导出。\n\n文件里只有版本、配置状态、条目统计和事件类型，" +
                      "不包含完整路径、文件名、明文内容或任何密钥，可以放心发给开发者。";
            return true;
        }
        catch (Exception ex)
        {
            message = "导出失败：" + ex.Message;
            return false;
        }
    }

    private static void TryLine(StringBuilder sb, string key, Func<string> value)
    {
        try { sb.AppendLine(key + ": " + value()); }
        catch (Exception) { sb.AppendLine(key + ": (读取失败)"); }
    }

    private static string VolumeOf(string path)
    {
        try { return Path.GetPathRoot(path) ?? "(未知)"; }
        catch (Exception) { return "(未知)"; }
    }

    private static string Short(string id) =>
        string.IsNullOrEmpty(id) ? "(空)" : (id.Length <= 8 ? id : id[..8]);
}
