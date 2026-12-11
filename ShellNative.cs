using Microsoft.VisualBasic.FileIO;

namespace FolderVault;

internal static class ShellNative
{
    /// <summary>
    /// 送入回收站。使用 SendToRecycleBin 语义：无法回收时抛异常/返回失败，
    /// 不会像 SHFileOperation + NOCONFIRMATION 那样在回收站不可用时静默永久删除。
    /// </summary>
    public static bool Recycle(string path)
    {
        try
        {
            FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs,
                RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            return !File.Exists(path);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
