using System.Security.Cryptography;

namespace FolderVault;

/// <summary>
/// 把异常翻译成"发生了什么 + 怎么办"。主界面与右键命令行走同一套话术，
/// 避免把 Win32 的英文原文直接甩给用户。
/// </summary>
internal static class ErrorGuide
{
    /// <summary>一句话版：原因 + 下一步。用于右键菜单弹出的批量结果，会拼在已有说明后面。</summary>
    public static string Short(Exception ex)
    {
        if (ex is OperationCanceledException) return "操作已取消，原件与容器都保持原样。";

        if (ex is UnauthorizedAccessException)
            return "没有访问权限：项目可能被设为只读、被「防误删锁定」，或被安全软件拦截。" +
                   "先解除锁定/只读后重试。";

        if (ex is CryptographicException)
            return "解密校验未通过：密码不正确，或容器已损坏。" +
                   "请确认密码；不要删除 .fv 容器，它仍可能用正确的密钥解开。";

        if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            return "需要的文件已经不在了。若是移动/改名，请放回原处；确认丢失可用「移除失效记录」清理。";

        if (ex is IOException io)
        {
            switch (io.HResult & 0xFFFF)
            {
                case 32:
                case 33:
                    return "文件正被其他程序占用。关闭正在使用它的程序（Office、播放器、网盘同步）后重试。";
                case 39:
                case 112:
                    return "磁盘空间不足。清理目标磁盘后重试；容器与原件都还在。";
                case 206:
                    return "路径太长（超过 Windows 限制）。把文件移到更短的路径后重试。";
                case 5:
                    return "系统拒绝访问。检查文件权限与安全软件的拦截记录。";
            }
        }

        return ex.Message;
    }

    /// <summary>完整提示：标题式结论 + 可执行的下一步。用于主界面弹窗。</summary>
    public static string Explain(Exception ex, string action)
    {
        if (ex is OperationCanceledException)
            return action + "已取消。\n\n没有写入半截数据，原件、容器和索引都保持原样。";

        if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            return action + "失败：需要的文件已经不在了。\n\n" + ex.Message +
                   "\n\n怎么办：\n" +
                   "· 如果只是被移动或改名，把它放回原处后点「刷新」；\n" +
                   "· 确认丢失时，可选中该条目用「移除失效记录」清掉记录（不会删除任何现有文件）。";

        if (ex is UnauthorizedAccessException)
            return action + "失败：没有访问权限。\n\n" + ex.Message +
                   "\n\n怎么办：\n" +
                   "· 右键该项目 →「解除防误删锁定（FolderVault）」；\n" +
                   "· 检查文件属性是否被设为只读；\n" +
                   "· 安全软件弹过拦截时，允许后再试。";

        if (ex is CryptographicException)
            return action + "失败：解密校验没有通过。\n\n" + ex.Message +
                   "\n\n怎么办：\n" +
                   "· 确认输入的是当前主密码（改过密码请用新密码）；\n" +
                   "· 容器是拷贝/同步来的，改用完整的那一份；\n" +
                   "· 不要删除 .fv 容器——它仍可能用正确的密钥解开。";

        if (ex is IOException io)
        {
            switch (io.HResult & 0xFFFF)
            {
                case 32:
                case 33:
                    return action + "失败：文件正被其他程序占用。\n\n" +
                           "怎么办：关闭正在使用它的程序（Word/Excel/播放器/网盘同步/杀软扫描）后重试。\n" +
                           "原件没有被改动，重试即可。";
                case 39:
                case 112:
                    return action + "失败：磁盘空间不足。\n\n" +
                           "怎么办：清理目标磁盘（或恢复到别的盘）后重试。容器与原件都还在，不会丢数据。";
                case 206:
                    return action + "失败：路径太长（超过 Windows 限制）。\n\n" +
                           "怎么办：把文件移到更短的路径（例如 D:\\Temp）后再试。";
                case 5:
                    return action + "失败：系统拒绝访问。\n\n" +
                           "怎么办：检查文件是否只读/被锁定，以及安全软件的拦截记录。";
            }
            return action + "失败：" + io.Message +
                   "\n\n怎么办：确认磁盘已接好、没有坏道，稍后重试。" +
                   "反复失败请保留 .fv 容器和 audit.log 以便排查。";
        }

        if (ex is InvalidOperationException || ex is InvalidDataException || ex is ArgumentException)
            return action + "未执行：" + ex.Message;

        return action + "失败：" + ex.Message +
               "\n\n如果反复出现，请打开「文件 → 打开数据目录」查看 audit.log，并保留所有 .fv 容器不要删除。";
    }
}
