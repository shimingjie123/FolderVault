using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

/// <summary>容器格式：Magic(8) + IV(16) + AES-256-CBC 密文 + HMAC-SHA256(32)。</summary>
internal static class Crypto
{
    /// <summary>v3 配置使用的历史迭代次数，仅用于解锁旧数据。</summary>
    public const int LegacyIterations = 150_000;
    /// <summary>新配置的 PBKDF2-SHA256 迭代次数。</summary>
    public const int DefaultIterations = 600_000;
    /// <summary>v2：明文流前部带 [4 字节长度 + JSON 元数据]，用于索引丢失后自恢复。</summary>
    internal static readonly byte[] Magic = { (byte)'F', (byte)'V', (byte)'L', (byte)'T', 2, 0, 0, 0 };
    private const int IvLen = 16;
    private const int MacLen = 32;

    public static (byte[] EncKey, byte[] MacKey) DeriveKeys(string password, byte[] salt) =>
        DeriveKeys(password, salt, DefaultIterations);

    /// <summary>
    /// Q-04：先做 NFC 规范化再派生。同一个密码用不同输入法/不同系统输入时，
    /// Unicode 组合方式可能不同（é 可能是 U+00E9 或 e+U+0301），规范化后才稳定。
    /// </summary>
    public static (byte[] EncKey, byte[] MacKey) DeriveKeys(string password, byte[] salt, int iterations) =>
        DeriveKeysCore(Normalize(password), salt, iterations);

    /// <summary>旧版（未规范化）派生；只用于兼容历史配置，新配置一律用规范化版本。</summary>
    public static (byte[] EncKey, byte[] MacKey) DeriveKeysLegacy(string password, byte[] salt, int iterations) =>
        DeriveKeysCore(password, salt, iterations);

    /// <summary>密码规范化：NFC；空白原样保留（首尾空白由表单拒绝）。</summary>
    public static string Normalize(string password)
    {
        if (string.IsNullOrEmpty(password)) return password ?? "";
        try { return password.Normalize(NormalizationForm.FormC); }
        catch (Exception) { return password; }
    }

    private static (byte[] EncKey, byte[] MacKey) DeriveKeysCore(string password, byte[] salt, int iterations)
    {
        byte[] pwd = Encoding.UTF8.GetBytes(password);
        byte[] okm = Array.Empty<byte>();
        try
        {
            okm = Rfc2898DeriveBytes.Pbkdf2(pwd, salt, iterations, HashAlgorithmName.SHA256, 64);
            return (okm[..32], okm[32..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pwd);
            CryptographicOperations.ZeroMemory(okm);
        }
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(16);

    /// <summary>把 input 加密写入 output，同时返回明文的 SHA256 与长度。</summary>
    public static void EncryptStream(Stream input, Stream output, byte[] encKey, byte[] macKey,
        out byte[] plainHash, out long plainLength)
    {
        using var writer = new CryptoContainerWriter(output, encKey, macKey);

        byte[] buf = new byte[81920];
        int n;
        long total = 0;
        while ((n = input.Read(buf, 0, buf.Length)) > 0)
        {
            writer.Write(buf, 0, n);
            total += n;
        }

        writer.Finish();
        plainHash = writer.PlainHash;
        plainLength = total;
    }

    /// <summary>
    /// 解密并校验，返回明文 SHA256。所有失败统一归为一句提示，避免泄露失败原因。
    /// v2 是流式解密，明文会在 HMAC 通过之前写进 output（Encrypt-then-MAC 的单遍实现）；
    /// v3 每个分块先验 GCM 再写出，不存在这个窗口，但元数据帧仍会在整份校验前写出。
    /// 调用方必须保证 output 落在"仅当前用户可访问"的临时位置，并在异常时删除它，
    /// 绝不能直接解到用户可见的最终路径——DecryptToFile / Open / Restore 都遵守这个约定。
    /// </summary>
    public static void DecryptStream(Stream input, Stream output, byte[] encKey, byte[] macKey,
        out byte[] plainHash, CancellationToken ct = default)
    {
        try
        {
            DecryptStreamCore(input, output, encKey, macKey, out plainHash, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (CryptographicException)
        {
            // 吞掉 padding 异常等细节：区分"密钥错"与"数据坏"会构成 padding oracle
            throw new CryptographicException("密码不正确，或文件已损坏。");
        }
        catch (EndOfStreamException)
        {
            throw new CryptographicException("密码不正确，或文件已损坏。");
        }
    }

    private static void DecryptStreamCore(Stream input, Stream output, byte[] encKey, byte[] macKey,
        out byte[] plainHash, CancellationToken ct)
    {
        byte[] head = new byte[Magic.Length];
        ReadExactly(input, head);

        // A-01：v3 的元数据在尾部、内容分块 AEAD；解密后仍按 v2 的形状输出"帧+内容"，
        // 这样所有调用方（FrameStripStream、哈希核对、恢复收尾）不需要区分格式。
        if (ContainerV3.IsV3(head))
        {
            byte[] header = new byte[ContainerV3.HeaderSize];
            head.CopyTo(header, 0);
            ReadExactly(input, header.AsSpan(head.Length));
            ContainerV3.Decrypt(input, header, output, encKey, macKey, out plainHash, ct);
            return;
        }

        if (!head.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("不是有效的保险箱容器文件。");

        byte[] iv = new byte[IvLen];
        ReadExactly(input, iv);
        long total = input.Length;
        long cipherLen = total - head.Length - iv.Length - MacLen;
        if (cipherLen < 0) throw new CryptographicException("容器文件已损坏（长度不足）。");

        byte[] hashResult;
        using (var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey))
        {
            hmac.AppendData(head);
            hmac.AppendData(iv);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var aes = Aes.Create();
            aes.Key = encKey;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            using (var tee = new HmacReadStream(input, hmac, cipherLen))
            {
                using (var cs = new CryptoStream(tee, aes.CreateDecryptor(), CryptoStreamMode.Read, true))
                {
                    byte[] buf = new byte[81920];
                    int n;
                    while ((n = cs.Read(buf, 0, buf.Length)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        sha.AppendData(buf, 0, n);
                        output.Write(buf, 0, n);
                    }
                }
            }
            hashResult = sha.GetHashAndReset();

            byte[] tag = new byte[MacLen];
            ReadExactly(input, tag);
            if (!CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), tag))
                throw new CryptographicException("校验失败：密码不正确，或文件已损坏。");
        }

        output.Flush();
        plainHash = hashResult;
    }

    /// <summary>
    /// A-01：新建容器一律写 v3（元数据独立认证、内容分块 AEAD）。
    /// 旧容器仍由 DecryptStream 按魔数自动识别，改密轮换时会顺带升级成 v3。
    /// </summary>
    public static ContainerWriter CreateContainerWriter(Stream output, byte[] encKey, byte[] macKey,
        byte[] metaFrame, CancellationToken ct = default) =>
        new ContainerV3.Writer(output, encKey, macKey, metaFrame, ct);

    public static byte[] EncryptBytes(byte[] plain, byte[] encKey, byte[] macKey)
    {
        using var ms = new MemoryStream();
        using var src = new MemoryStream(plain);
        EncryptStream(src, ms, encKey, macKey, out _, out _);
        return ms.ToArray();
    }

    public static byte[] DecryptBytes(byte[] container, byte[] encKey, byte[] macKey)
    {
        using var src = new MemoryStream(container);
        using var ms = new MemoryStream();
        DecryptStream(src, ms, encKey, macKey, out _);
        return ms.ToArray();
    }

    private static void ReadExactly(Stream s, Span<byte> buffer)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            int n = s.Read(buffer[off..]);
            if (n <= 0) throw new CryptographicException("容器文件已损坏（意外结束）。");
            off += n;
        }
    }
}

internal sealed class HmacWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly IncrementalHash _hmac;

    public HmacWriteStream(Stream inner, IncrementalHash hmac)
    {
        _inner = inner;
        _hmac = hmac;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _hmac.AppendData(buffer, offset, count);
        _inner.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _hmac.AppendData(buffer);
        _inner.Write(buffer);
    }

    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class HmacReadStream : Stream
{
    private readonly Stream _inner;
    private readonly IncrementalHash _hmac;
    private long _remaining;

    public HmacReadStream(Stream inner, IncrementalHash hmac, long length)
    {
        _inner = inner;
        _hmac = hmac;
        _remaining = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_remaining <= 0) return 0;
        int want = (int)Math.Min(count, _remaining);
        int n = _inner.Read(buffer, offset, want);
        if (n <= 0) throw new EndOfStreamException("容器文件被截断。");
        _hmac.AppendData(buffer, offset, n);
        _remaining -= n;
        return n;
    }

    public override int Read(Span<byte> buffer)
    {
        if (_remaining <= 0) return 0;
        int want = (int)Math.Min(buffer.Length, _remaining);
        int n = _inner.Read(buffer[..want]);
        if (n <= 0) throw new EndOfStreamException("容器文件被截断。");
        _hmac.AppendData(buffer[..n]);
        _remaining -= n;
        return n;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>
/// 推送式加密写入器：写进来的字节直接变成容器字节流。
/// 用途：文件夹用 TarWriter 直接写进来，不再产生明文 tar 中间文件。
/// </summary>
internal sealed class CryptoContainerWriter : ContainerWriter
{
    private readonly Stream _output;
    private readonly IncrementalHash _hmac;
    private readonly IncrementalHash _sha;
    private readonly Aes _aes;
    private readonly CryptoStream _cs;
    private readonly CancellationToken _ct;
    private bool _finished;

    public override byte[] PlainHash { get; protected set; } = Array.Empty<byte>();

    public CryptoContainerWriter(Stream output, byte[] encKey, byte[] macKey, CancellationToken ct = default)
    {
        _output = output;
        _ct = ct;

        byte[] iv = RandomNumberGenerator.GetBytes(16);
        _output.Write(Crypto.Magic, 0, Crypto.Magic.Length);
        _output.Write(iv, 0, iv.Length);

        _hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        _hmac.AppendData(Crypto.Magic);
        _hmac.AppendData(iv);
        _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        _aes = Aes.Create();
        _aes.Key = encKey;
        _aes.IV = iv;
        _aes.Mode = CipherMode.CBC;
        _aes.Padding = PaddingMode.PKCS7;

        _cs = new CryptoStream(new HmacWriteStream(_output, _hmac), _aes.CreateEncryptor(),
            CryptoStreamMode.Write, true);
    }

    public override void Finish()
    {
        if (_finished) return;
        _finished = true;

        _cs.FlushFinalBlock();
        byte[] tag = _hmac.GetHashAndReset();
        _output.Write(tag, 0, tag.Length);
        _output.Flush();
        PlainHash = _sha.GetHashAndReset();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        _ct.ThrowIfCancellationRequested();
        _sha.AppendData(buffer, offset, count);
        _cs.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _ct.ThrowIfCancellationRequested();
        _sha.AppendData(buffer);
        _cs.Write(buffer);
    }

    public override void Flush() => _cs.Flush();

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cs.Dispose();
            _aes.Dispose();
            _hmac.Dispose();
            _sha.Dispose();
        }
        base.Dispose(disposing);
    }
}
