using System.Text;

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
