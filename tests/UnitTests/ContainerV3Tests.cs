using System.Security.Cryptography;
using System.Text;
using FolderVault;
using Xunit;

namespace FolderVault.Tests;

/// <summary>A-01：v3 容器格式的纯逻辑测试（不碰磁盘，除头部读取那一条）。</summary>
public class ContainerV3Tests
{
    private static readonly byte[] Salt = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

    private static ContainerMeta NewMeta(int size) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Name = "sample.bin",
        OriginalPath = @"C:\tmp\sample.bin",
        IsDirectory = false,
        Size = size,
        HiddenAt = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Local)
    };

    private static (byte[] Enc, byte[] Mac) Keys(string password = "v3-test-password") =>
        Crypto.DeriveKeys(password, Salt, 10_000);

    private static byte[] Build(byte[] payload, out ContainerMeta meta, out byte[] frame,
        out (byte[] Enc, byte[] Mac) keys)
    {
        keys = Keys();
        meta = NewMeta(payload.Length);
        frame = ContainerMeta.BuildFrame(meta);
        using var ms = new MemoryStream();
        using (var writer = new ContainerV3.Writer(ms, keys.Enc, keys.Mac, frame))
        {
            writer.Write(payload, 0, payload.Length);
            writer.Finish();
        }
        return ms.ToArray();
    }

    private static byte[] DecryptAll(byte[] container, (byte[] Enc, byte[] Mac) keys)
    {
        using var input = new MemoryStream(container, writable: false);
        byte[] header = container.AsSpan(0, ContainerV3.HeaderSize).ToArray();
        using var output = new MemoryStream();
        ContainerV3.Decrypt(input, header, output, keys.Enc, keys.Mac, out _);
        return output.ToArray();
    }

    [Fact(DisplayName = "v3：2.5 MB 多分块往返，输出为帧 + 内容")]
    public void RoundTrip_MultiChunk()
    {
        byte[] payload = new byte[2_500_000 + 17];
        new Random(42).NextBytes(payload);
        byte[] container = Build(payload, out _, out byte[] frame, out var keys);

        byte[] plain = DecryptAll(container, keys);
        Assert.Equal(frame.Length + payload.Length, plain.Length);
        Assert.True(plain.AsSpan(0, frame.Length).SequenceEqual(frame));
        Assert.True(plain.AsSpan(frame.Length).SequenceEqual(payload));
    }

    [Fact(DisplayName = "v3：篡改任一分块必须失败")]
    public void TamperedChunk_Fails()
    {
        byte[] payload = Encoding.UTF8.GetBytes("chunk-tamper-" + new string('x', 3000));
        byte[] container = Build(payload, out _, out _, out var keys);
        container[ContainerV3.HeaderSize + 100] ^= 0x5A;

        var input = new MemoryStream(container, writable: false);
        var header = container.AsSpan(0, ContainerV3.HeaderSize).ToArray();
        var output = new MemoryStream();
        Assert.ThrowsAny<CryptographicException>(() =>
            ContainerV3.Decrypt(input, header, output, keys.Enc, keys.Mac, out _));
    }

    [Fact(DisplayName = "v3：篡改尾部（元数据 AAD）必须失败")]
    public void TamperedFooter_Fails()
    {
        byte[] payload = Encoding.UTF8.GetBytes("footer-tamper");
        byte[] container = Build(payload, out _, out _, out var keys);
        container[^1] ^= 0x01;

        var input = new MemoryStream(container, writable: false);
        var header = container.AsSpan(0, ContainerV3.HeaderSize).ToArray();
        var output = new MemoryStream();
        Assert.ThrowsAny<CryptographicException>(() =>
            ContainerV3.Decrypt(input, header, output, keys.Enc, keys.Mac, out _));
    }

    [Fact(DisplayName = "v3：错误密钥必须失败，且不把明文留在输出里")]
    public void WrongKey_Fails()
    {
        byte[] payload = new byte[64 * 1024];
        new Random(7).NextBytes(payload);
        byte[] container = Build(payload, out _, out _, out _);
        var wrong = Keys("another-password");

        var input = new MemoryStream(container, writable: false);
        var header = container.AsSpan(0, ContainerV3.HeaderSize).ToArray();
        var output = new MemoryStream();
        Assert.ThrowsAny<CryptographicException>(() =>
            ContainerV3.Decrypt(input, header, output, wrong.Enc, wrong.Mac, out _));
        Assert.Equal(0, output.Length);
    }

    [Fact(DisplayName = "v3：只读头部即可拿到元数据与两个哈希")]
    public void HeaderOnly_ReadsMetaWithoutPayload()
    {
        byte[] payload = new byte[200_000];
        new Random(9).NextBytes(payload);
        byte[] container = Build(payload, out var meta, out byte[] frame, out var keys);

        string path = Path.Combine(Path.GetTempPath(), "fv-v3-" + Guid.NewGuid().ToString("N") + ".fv");
        try
        {
            File.WriteAllBytes(path, container);
            Assert.True(ContainerV3.TryReadHeader(path, keys.Enc, keys.Mac, out var read));
            Assert.Equal(meta.Id, read.Meta?.Id);
            Assert.True(read.PayloadHash.SequenceEqual(SHA256.HashData(payload)));
            Assert.True(read.FullHash.SequenceEqual(SHA256.HashData(frame.Concat(payload).ToArray())));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }
}
