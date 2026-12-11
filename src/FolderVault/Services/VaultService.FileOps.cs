namespace FolderVault;

internal sealed partial class VaultService
{
    // 职责：无覆盖移动、唯一命名、删除与只读清理
    // ---------- 文件操作 ----------

    private static void MoveTo(string from, string to, bool isDir)
    {
        if (isDir) Directory.Move(from, to);
        else File.Move(from, to, false);
    }

    private static string MoveFileNoClobber(string source, string plannedTarget)
    {
        string target = plannedTarget;
        string original = plannedTarget;
        for (int i = 0; i < 1000; i++)
        {
            try
            {
                File.Move(source, target, false);
                return target;
            }
            catch (IOException)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    target = MakeUniquePath(original, false);
                    continue;
                }

                if (i < 10)
                {
                    Thread.Sleep(50 * (i + 1));
                    continue;
                }
                throw;
            }
        }
        throw new IOException("目标位置不断出现同名文件，恢复已中止；容器仍完整保留。");
    }

    private static string MoveDirectoryNoClobber(string source, string plannedTarget)
    {
        string target = plannedTarget;
        string original = plannedTarget;
        for (int i = 0; i < 1000; i++)
        {
            try
            {
                Directory.Move(source, target);
                return target;
            }
            catch (IOException)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    target = MakeUniquePath(original, true);
                    continue;
                }

                // 杀软/索引器可能短暂持有新解出的目录句柄；有限重试后仍失败才放弃
                if (i < 10)
                {
                    Thread.Sleep(50 * (i + 1));
                    continue;
                }
                throw;
            }
        }
        throw new IOException("目标位置不断出现同名目录，恢复已中止；容器仍完整保留。");
    }

    private static string MakeUniquePath(string target, bool isDir)
    {
        if (!File.Exists(target) && !Directory.Exists(target)) return target;

        string dir = Path.GetDirectoryName(target) ?? "";
        string name = isDir ? Path.GetFileName(target) : Path.GetFileNameWithoutExtension(target);
        string ext = isDir ? "" : Path.GetExtension(target);

        for (int i = 2; i < 1000; i++)
        {
            string cand = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(cand) && !Directory.Exists(cand)) return cand;
        }

        string fallback = Path.Combine(dir, name + " (" + Guid.NewGuid().ToString("N")[..8] + ")" + ext);
        return fallback;
    }

    private static bool TryDeletePath(string path, bool isDir)
    {
        try
        {
            if (isDir)
            {
                if (Directory.Exists(path)) { ClearReadOnly(path); Directory.Delete(path, true); }
            }
            else if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            return isDir ? !Directory.Exists(path) : !File.Exists(path);
        }
        catch (Exception)
        {
            return isDir ? !Directory.Exists(path) : !File.Exists(path);
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
            return !File.Exists(path);
        }
        catch (Exception)
        {
            return !File.Exists(path);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                ClearReadOnly(path);
                Directory.Delete(path, true);
            }
        }
        catch (Exception) { }
    }

    private static void ClearReadOnly(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var a = File.GetAttributes(f);
                    if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }
    }
}
