namespace FolderVault;

/// <summary>
/// Q-04：口令策略集中在一处（不依赖 WinForms），表单校验、测试与文档共用同一套规则。
/// </summary>
internal static class PasswordPolicy
{
    /// <summary>新口令的最小长度。历史口令仍按原长度解锁，不强制改密。</summary>
    public const int MinLength = 12;

    private static readonly string[] WeakWords =
    {
        "12345678", "123456789", "1234567890", "123456789012", "password", "passw0rd", "p@ssword",
        "admin123", "administrator", "qwerty", "qwertyui", "11111111", "88888888", "00000000",
        "abcd1234", "abc12345", "iloveyou", "letmein", "welcome", "monkey",
        "dragon", "football", "baseball", "sunshine", "princess", "login123",
        "folder", "vault123", "secret123", "changeme", "test1234", "654321",
        "woaini", "5201314", "a123456", "qazwsx", "1qaz2wsx"
    };

    private static readonly string[] Sequences =
    {
        "qwertyuiop", "asdfghjkl", "zxcvbnm", "1234567890", "0987654321",
        "abcdefghij", "9876543210"
    };

    /// <summary>常见弱口令 / 键盘序列 / 单字符重复。</summary>
    public static bool IsWeak(string p)
    {
        if (string.IsNullOrEmpty(p)) return true;
        if (p.Distinct().Count() == 1) return true;

        string lower = p.ToLowerInvariant();
        foreach (var w in WeakWords)
            if (lower.Contains(w, StringComparison.Ordinal)) return true;

        foreach (var s in Sequences)
            if (lower.Contains(s, StringComparison.Ordinal)) return true;

        return false;
    }

    /// <summary>0–4 分：长度、字符类别、是否命中弱口令。</summary>
    public static int Score(string p)
    {
        if (string.IsNullOrEmpty(p)) return 0;

        int score = 0;
        if (p.Length >= MinLength) score++;
        if (p.Length >= 16) score++;
        int classes = 0;
        if (p.Any(char.IsLower)) classes++;
        if (p.Any(char.IsUpper)) classes++;
        if (p.Any(char.IsDigit)) classes++;
        if (p.Any(c => !char.IsLetterOrDigit(c))) classes++;
        if (classes >= 2) score++;
        if (classes >= 3) score++;
        if (IsWeak(p)) score = Math.Min(score, 1);
        return Math.Clamp(score, 0, 4);
    }

    public static string Describe(int score) => score switch
    {
        0 => "太短：至少 " + MinLength + " 位",
        1 => "弱：容易被猜到，建议加长并混合字符",
        2 => "一般：够用，但再长一些更安全",
        3 => "较强",
        _ => "很强"
    };

    /// <summary>设置新口令时的统一校验；confirm 为 null 时不检查两次输入。</summary>
    public static bool Validate(string p, string? confirm, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(p) || p.Length < MinLength)
        {
            error = "密码至少 " + MinLength + " 位（纯数字也可以，但位数不能少）。";
            return false;
        }
        // 首尾空白肉眼看不出来，是"明明确认过密码却解不开"的头号原因
        if (char.IsWhiteSpace(p[0]) || char.IsWhiteSpace(p[^1]))
        {
            error = "密码首尾不要有空格或换行：下次输入时看不出来，很容易对不上。";
            return false;
        }
        if (IsWeak(p))
        {
            error = "这个密码太弱：别用重复字符、常见弱口令或键盘连续串。";
            return false;
        }
        if (confirm != null && p != confirm)
        {
            error = "两次输入的密码不一致。";
            return false;
        }
        return true;
    }
}
