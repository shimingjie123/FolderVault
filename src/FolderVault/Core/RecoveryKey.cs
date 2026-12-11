using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

/// <summary>
/// A-03：恢复密钥（Recovery Key）。
///
/// 一张 12 位、60 bit 的离线口令（形如 <c>K7QM-3XZP-9TWD</c>），用来在忘记主密码时取回数据密钥。
/// 与密保问题相比：熵高得多（不可离线猜）、更适合抄在纸上；两者可以同时存在，共用一个恢复秘密。
///
/// 字母表用 Crockford Base32：去掉 I / L / O / U，避免手抄与口述时混淆；
/// 输入时 O→0、I/L→1、U→V 自动纠正。
/// </summary>
internal static class RecoveryKey
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int Length = 12;
    public const int Group = 4;
    /// <summary>熵：12 × 5 = 60 bit。</summary>
    public const int EntropyBits = Length * 5;

    /// <summary>生成一张新的恢复密钥（带分隔符的展示形式）。</summary>
    public static string Generate()
    {
        Span<byte> random = stackalloc byte[Length];
        RandomNumberGenerator.Fill(random);
        var chars = new char[Length];
        for (int i = 0; i < Length; i++) chars[i] = Alphabet[random[i] & 31];
        return Format(new string(chars));
    }

    /// <summary>把 12 位紧凑格式排成 4-4-4 的展示形式。</summary>
    public static string Format(string compact)
    {
        if (compact.Length != Length) return compact;
        return string.Join("-",
            compact[..Group], compact[Group..(Group * 2)], compact[(Group * 2)..]);
    }

    /// <summary>
    /// 规范化用户输入：忽略空白、连字符、下划线、点号；统一大写；
    /// O→0、I/L→1、U→V。出现字母表外的字符时返回空串（调用方据此提示"格式不正确"）。
    /// </summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";

        var sb = new StringBuilder(Length);
        foreach (char raw in input)
        {
            if (char.IsWhiteSpace(raw) || raw is '-' or '_' or '.' or '\u2014' or '\u2013') continue;
            char c = char.ToUpperInvariant(raw);
            c = c switch
            {
                'O' => '0',
                'I' => '1',
                'L' => '1',
                'U' => 'V',
                _ => c
            };
            if (Alphabet.IndexOf(c) < 0) return "";
            sb.Append(c);
            if (sb.Length > Length) return "";
        }
        return sb.ToString();
    }

    public static bool IsValid(string? input) => Normalize(input).Length == Length;

    /// <summary>把恢复密钥派生为 64 字节密钥（32 加密 + 32 MAC）。调用方负责清零。</summary>
    public static byte[] DeriveKey(string code, byte[] salt, int iterations)
    {
        string normalized = Normalize(code);
        if (normalized.Length != Length)
            throw new ArgumentException("恢复密钥格式不正确。", nameof(code));
        if (iterations < 100_000 || iterations > 10_000_000)
            throw new ArgumentException("恢复密钥的 KDF 参数非法。", nameof(iterations));

        byte[] material = Encoding.UTF8.GetBytes("FolderVault-RK-v1\n" + normalized);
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
}
