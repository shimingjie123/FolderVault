using System.Security.Cryptography;

namespace FolderVault;

/// <summary>Q-23：一张错误卡的三段式内容——发生了什么 / 数据安全吗 / 下一步。</summary>
internal sealed record ErrorCard(
    string Title,
    string Safety,
    IReadOnlyList<string> Steps,
    string Detail,
    string? Extra = null)
{
    /// <summary>纯文本版，用于复制、日志与测试。</summary>
    public string ToText()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(Title);
        sb.AppendLine();
        sb.AppendLine("【你的数据安全吗】");
        sb.AppendLine(Safety);
        if (Steps.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("【下一步】");
            for (int i = 0; i < Steps.Count; i++) sb.AppendLine((i + 1) + ". " + Steps[i]);
        }
        if (!string.IsNullOrEmpty(Extra))
        {
            sb.AppendLine();
            sb.AppendLine(Extra);
        }
        sb.AppendLine();
        sb.AppendLine("【技术细节】");
        sb.AppendLine(Detail);
        return sb.ToString();
    }
}

/// <summary>
/// 把异常翻译成"发生了什么 + 你的数据安全吗 + 怎么办"。主界面弹错误卡，右键命令行走一句话版，
/// 避免把 Win32 的英文原文直接甩给用户；同一类错误只有一套话术。
/// </summary>
internal static class ErrorGuide
{
    /// <summary>术语白话对照（UI 与 README 共用）。</summary>
    public static readonly (string Term, string Plain)[] Glossary =
    {
        ("容器", "加密数据包（.fv 文件）"),
        ("索引", "保险箱清单"),
        ("台账", "已加密文件登记表"),
        ("轮换", "用新密码把所有数据重新加密一遍"),
        ("暂存副本", "临时文件"),
        ("恢复日志", "上次操作的进度记录"),
        ("HMAC / 校验", "完整性校验：确认文件没被改动"),
        ("KDF", "把密码变成密钥的慢速计算"),
        ("schema", "配置文件版本"),
        ("代际", "这份清单是第几代（每次保存 +1）")
    };

    private static readonly string[] CancelSteps =
    {
        "需要时重新点一次即可。",
        "反复卡在同一处时，打开「工具 → 导出诊断信息」发给我们。"
    };

    private static readonly string[] FileGoneSteps =
    {
        "如果只是被移动/改名：把它放回原处，然后点「刷新」。",
        "如果确实删掉了：选中这条记录，用「移除失效记录」清掉登记（不会删除任何现有文件）。",
        "不确定时先别清理：用「工具 → 导出诊断信息」留个底。"
    };

    private static readonly string[] AccessSteps =
    {
        "右键该项目 →「解除防误删锁定（FolderVault）」。",
        "查看文件属性里是否勾了「只读」，取消后重试。",
        "安全软件弹过拦截时，选择允许后再试一次。",
        "仍不行时，确认文件不是属于另一个 Windows 账户。"
    };

    private static readonly string[] CryptoSteps =
    {
        "确认输入的是当前主密码（改过密码就要用新密码）。",
        "如果这份容器是从别处拷贝/同步来的，改用完整的那一份。",
        "确认容器没有被网盘「按需下载」截断：先让它完整下载到本地。",
        "以上都不行时，保留容器并导出诊断信息，不要重建、不要覆盖。"
    };

    private static readonly string[] IoSteps =
    {
        "确认磁盘/移动硬盘已接好，没有被拔出。",
        "稍等几秒重试；机械盘刚唤醒时第一次常失败。",
        "反复失败要怀疑坏道：先复制 .fv 容器到别的盘，再导出诊断信息。"
    };

    private static readonly string[] InvalidSteps =
    {
        "按下面提示处理后再试。",
        "看不懂提示时，点「复制诊断信息」发给我们。"
    };

    private static readonly string[] GenericSteps =
    {
        "稍后重试一次。",
        "反复出现时打开「文件 → 打开数据目录」看 audit.log。",
        "保留所有 .fv 容器，用「工具 → 导出诊断信息」发给我们。"
    };

    /// <summary>把一句话里的术语补上白话解释；已经带括号的不重复加。</summary>
    public static string Humanize(string text)
    {
        foreach (var (term, plain) in Glossary)
        {
            if (!text.Contains(term, StringComparison.Ordinal)) continue;
            if (text.Contains(term + "（" + plain, StringComparison.Ordinal)) continue;
            text = text.Replace(term, term + "（" + plain + "）", StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>一句话版：原因 + 下一步。用于右键菜单的批量结果，会拼在已有说明后面。</summary>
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
            var (reason, next) = IoReason(io.HResult & 0xFFFF);
            if (reason != null) return reason + next;
        }

        return ex.Message;
    }

    /// <summary>兼容旧调用：把错误卡压成一段文本。</summary>
    public static string Explain(Exception ex, string action) => Card(ex, action).ToText();

    /// <summary>生成错误卡。action 是用户刚才动作的中文名（打开 / 恢复 / 修改主密码…）。</summary>
    public static ErrorCard Card(Exception ex, string action, string? extra = null)
    {
        if (ex is OperationCanceledException)
            return new ErrorCard(action + "已取消", "没有任何数据被改动：原件、容器和清单都保持原样。",
                CancelSteps,
                ex.GetType().Name, extra);

        if (ex is FileNotFoundException || ex is DirectoryNotFoundException)
            return new ErrorCard(action + "失败：要找的文件或文件夹不在了",
                "数据没有丢：保险箱里的加密数据包（.fv）仍在原处，只是这条记录指向的位置空了。",
                FileGoneSteps,
                ex.Message, extra);

        if (ex is UnauthorizedAccessException)
            return new ErrorCard(action + "失败：系统不让你访问",
                "数据仍在，只是当前账户没有权限，或文件被锁住/只读。",
                AccessSteps,
                ex.Message, extra);

        if (ex is CryptographicException)
            return new ErrorCard(action + "失败：解密校验没有通过",
                "不要删除 .fv 容器：它很可能仍然完好，只是这把钥匙不对。",
                CryptoSteps,
                ex.Message, extra);

        if (ex is IOException io)
        {
            int code = io.HResult & 0xFFFF;
            var (reason, next) = IoReason(code);
            if (reason != null)
                return new ErrorCard(action + "失败：" + reason, SafetyFor(code), StepsFor(code), io.Message, extra);

            return new ErrorCard(action + "失败：读写磁盘时出错",
                "已经写入的部分都在临时文件里，没有覆盖任何现有数据。",
                IoSteps,
                io.Message, extra);
        }

        if (ex is InvalidOperationException || ex is InvalidDataException || ex is ArgumentException)
            return new ErrorCard(action + "没有执行",
                "这是保护性中止：校验没过就不会动数据，现有文件保持原样。",
                InvalidSteps,
                ex.Message, extra);

        return new ErrorCard(action + "失败",
            "没有完成写入；原件与已有容器不会被删除。",
            GenericSteps,
            ex.Message, extra);
    }

    private static (string? Reason, string Next) IoReason(int code) => code switch
    {
        2 or 3 => ("找不到文件或路径", "确认文件还在原处；移动过就放回去再试。"),
        5 => ("系统拒绝访问", "检查只读属性、防误删锁定和安全软件拦截记录。"),
        32 or 33 => ("文件正被其他程序占用",
            "关闭正在使用它的程序（Office、播放器、网盘同步、杀软扫描）后重试。"),
        39 or 112 => ("磁盘空间不足", "清理目标磁盘，或恢复到另一个盘后重试。"),
        206 => ("路径太长，超过 Windows 限制", "把文件移到更短的路径（例如 D:\\Temp）后再试。"),
        267 => ("目标文件夹无效", "确认目标盘符存在、没有被拔出。"),
        1223 => ("操作被取消", "重新操作即可，没有留下半截数据。"),
        64 => ("网络连接已断开", "确认网络盘/共享目录仍可访问后重试。"),
        1455 => ("页面文件太小，内存不足", "关闭一些程序，或增大系统虚拟内存后重试。"),
        1004 => ("文件系统标志无效", "换一个目标文件夹（优先本机 NTFS 盘）再试。"),
        _ => (null, "")
    };

    private static string SafetyFor(int code) => code switch
    {
        39 or 112 => "不会写坏数据：空间不足会在写入前被拒绝，容器和原件都还在。",
        32 or 33 => "没有写入任何东西：文件被占用时操作在打开阶段就停了。",
        1223 => "操作在完成前被取消，临时文件会被清理，原数据不受影响。",
        _ => "数据仍在原处，本次操作没有覆盖任何现有文件。"
    };

    private static string[] StepsFor(int code) => code switch
    {
        2 or 3 => new[]
        {
            "确认文件/文件夹还在原处（可能被移动、改名或删掉）。",
            "移动过就放回原来的路径，再点「刷新」。",
            "确实没了就选中记录用「移除失效记录」清理登记。"
        },
        5 => new[]
        {
            "右键 →「解除防误删锁定（FolderVault）」。",
            "检查文件属性里的「只读」是否被勾上。",
            "在安全软件里允许本次操作后重试。"
        },
        32 or 33 => new[]
        {
            "关闭可能占用它的程序：Word/Excel/播放器/网盘同步/杀软扫描。",
            "等几秒再重试，或重启电脑后立刻操作。",
            "仍被占用时，用「资源监视器」搜索该文件名，结束占用进程。"
        },
        39 or 112 => new[]
        {
            "看目标盘剩余空间，至少留出源大小的 1.1 倍。",
            "清理回收站与临时文件，或恢复到另一个盘。",
            "清理后重试，源文件与容器都还在。"
        },
        206 => new[]
        {
            "把源文件移到更短的路径（例如 D:\\Temp）再操作。",
            "目标文件夹也换短一点的名字。",
            "避免超过 240 个字符的深层目录。"
        },
        _ => new[]
        {
            "稍后重试一次。",
            "确认目标盘符存在、磁盘已接好。",
            "反复失败时导出诊断信息，并保留 .fv 容器。"
        }
    };
}
