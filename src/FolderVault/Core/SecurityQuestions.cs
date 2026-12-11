using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

/// <summary>
/// 密保问题：仅用于"忘记主密码"时的降级找回方式。
/// 答案不落盘明文，经 PBKDF2 派生密钥后再包裹随机恢复秘密；但答案本身熵低，
/// 可能被离线猜测，安全性明显低于主密码。未设置密保问题的保险箱仍然无法找回。
/// </summary>
internal static class SecurityQuestions
{
    public const int Count = 3;

    /// <summary>
    /// 题库。前 6 个是旧版本的问题，仅为兼容已设置的保险箱继续显示正确问题，
    /// 新设置时不再提供；当前固定使用 <see cref="CurrentIds"/> 指向的后 3 个问题。
    /// </summary>
    public static readonly string[] All =
    {
        "你的小学名称是什么？",
        "你母亲的名字是什么？",
        "你出生的城市是哪里？",
        "你第一只宠物的名字是什么？",
        "你最喜欢的书或电影是什么？",
        "你最好的朋友的名字是什么？",
        "父亲的名字？",
        "母亲的名字？",
        "自己的名字？"
    };

    /// <summary>当前设置密保时使用的固定问题：父亲、母亲、自己的名字。</summary>
    public static readonly int[] CurrentIds = { 6, 7, 8 };

    /// <summary>去掉首尾空白、统一小写，并把任意连续空白压成一个空格。</summary>
    public static string Normalize(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return "";
        string trimmed = answer.Trim().ToLowerInvariant();
        return string.Join(" ", trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool IsValidAnswer(string? answer) => Normalize(answer).Length >= 2;

    public static bool AreValidQuestionIds(IReadOnlyList<int>? ids)
    {
        if (ids == null || ids.Count != Count) return false;
        var seen = new HashSet<int>();
        foreach (int id in ids)
        {
            if (id < 0 || id >= All.Length) return false;
            if (!seen.Add(id)) return false;
        }
        return true;
    }

    /// <summary>
    /// 把问题 ID 与规范化答案绑定后派生 64 字节密钥（32 加密 + 32 MAC）。
    /// 密钥数组由调用方负责清零。
    /// </summary>
    public static byte[] DeriveAnswerKey(IReadOnlyList<int> ids, IReadOnlyList<string> answers,
        byte[] salt, int iterations)
    {
        if (!AreValidQuestionIds(ids))
            throw new ArgumentException("密保问题选择非法。", nameof(ids));
        if (answers == null || answers.Count != Count)
            throw new ArgumentException("密保答案数量非法。", nameof(answers));

        using var ms = new MemoryStream();
        byte[] domain = Encoding.UTF8.GetBytes("FolderVault-QA-v1\n");
        ms.Write(domain);
        byte[] lenBuf = new byte[4];
        for (int i = 0; i < Count; i++)
        {
            ms.WriteByte((byte)ids[i]);
            byte[] answer = Encoding.UTF8.GetBytes(Normalize(answers[i]));
            try
            {
                BitConverter.TryWriteBytes(lenBuf, answer.Length);
                ms.Write(lenBuf);
                ms.Write(answer);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(answer);
            }
        }

        byte[] material = ms.ToArray();
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(material, salt, iterations,
                HashAlgorithmName.SHA256, 64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    public static string QuestionText(int id) =>
        id >= 0 && id < All.Length ? All[id] : "（未知问题）";
}
