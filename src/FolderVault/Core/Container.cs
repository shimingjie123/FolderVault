using System.Security.Cryptography;
using System.Text.Json;

namespace FolderVault;

/// <summary>
/// 写进每个容器明文流开头的元数据（受同一把密钥加密、受 HMAC 保护）。
/// 作用：索引文件丢失后，仍能从容器本身重建"哪个文件是谁"。
/// </summary>
internal sealed class ContainerMeta
{
    public int V { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string OriginalPath { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public DateTime HiddenAt { get; set; } = DateTime.Now;
    /// <summary>
    /// A-04：容器所属 Windows 账户的短标识（SID 的哈希）。2.5.0 及更早的容器没有该字段，
    /// 只能靠文件 ACL 的所有者判断归属。
    /// </summary>
    public string OwnerKey { get; set; } = "";
    /// <summary>根项目的安全描述符（SDDL，含 owner/group/DACL）。</summary>
    public string SecurityRoot { get; set; } = "";
    /// <summary>目录内各条目相对路径 → SDDL；用于还原显式 ACL。</summary>
    public Dictionary<string, string> SecurityEntries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // ---------- 文件系统元数据（属性/时间戳/目录清单） ----------
    /// <summary>根项目的 Windows 属性（只恢复常见的只读/隐藏/系统/存档等位）。</summary>
    public int Attributes { get; set; }
    public DateTime CreationTimeUtc { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public DateTime LastAccessTimeUtc { get; set; }
    /// <summary>目录清单哈希（相对路径 + 类型 + 文件长度/修改时间）；用于恢复收尾核对。</summary>
    public string ManifestHash { get; set; } = "";
    /// <summary>目录内各条目的属性与时间戳。</summary>
    public Dictionary<string, EntryMeta> EntryMeta { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public const int MaxMetaBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = false };

    public static byte[] BuildFrame(ContainerMeta meta)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(meta, Opts);
        if (json.Length > MaxMetaBytes) throw new InvalidOperationException("元数据超出上限。");

        var frame = new byte[4 + json.Length];
        BitConverter.TryWriteBytes(frame.AsSpan(0, 4), json.Length);
        json.CopyTo(frame, 4);
        return frame;
    }

    /// <summary>解析"4 字节长度 + JSON"的元数据帧；长度或 JSON 非法时返回 null。</summary>
    public static ContainerMeta? ParseFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 4) return null;
        int len = BitConverter.ToInt32(frame[..4]);
        if (len <= 0 || len > MaxMetaBytes || len != frame.Length - 4) return null;
        try
        {
            return JsonSerializer.Deserialize<ContainerMeta>(frame[4..]);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A-01：优先只读头部（v3，KB 级），旧容器回退全量读取。
    /// 重建索引、扫描台账、改密预检都走这里，500 GB 不必再整盘解密。
    /// </summary>
    public static ContainerReadResult ReadBest(string containerPath, byte[] encKey, byte[] macKey,
        CancellationToken ct = default)
    {
        if (ContainerV3.TryReadHeader(containerPath, encKey, macKey, out var header, ct))
            return header;
        return ReadWithHashes(containerPath, encKey, macKey, ct);
    }

    /// <summary>
    /// 读取元数据，同时返回整个明文（含帧）的哈希和纯内容哈希。
    /// 恢复崩溃收尾需要纯内容哈希来核对落地的文件，不能再拿“帧+内容”去比。
    /// </summary>
    public static ContainerReadResult ReadWithHashes(string containerPath, byte[] encKey, byte[] macKey,
        CancellationToken ct = default)
    {
        // P-D：重建/核对逐容器调用，缓冲从 81920 降到 16384，避免数千小容器时固定缓冲区成为分配主体
        using var input = new FileStream(containerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16384);
        using var sink = new PayloadHashSink();
        using var strip = new FrameStripStream(sink);
        Crypto.DecryptStream(input, strip, encKey, macKey, out byte[] fullHash, ct);
        strip.Flush();
        return new ContainerReadResult
        {
            Meta = strip.Meta,
            FullHash = fullHash,
            PayloadHash = sink.GetHashAndReset()
        };
    }
}

internal sealed class EntryMeta
{
    public int Attributes { get; set; }
    public DateTime CreationTimeUtc { get; set; }
    public DateTime LastWriteTimeUtc { get; set; }
    public DateTime LastAccessTimeUtc { get; set; }
}

internal sealed class ContainerReadResult
{
    public ContainerMeta? Meta { get; init; }
    public byte[] FullHash { get; init; } = Array.Empty<byte>();
    public byte[] PayloadHash { get; init; } = Array.Empty<byte>();
}

/// <summary>只写：计算 SHA256 并丢弃内容（用于在不解出明文的前提下取内容哈希）。</summary>
internal sealed class PayloadHashSink : Stream
{
    private readonly IncrementalHash _sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public byte[] GetHashAndReset() => _sha.GetHashAndReset();

    public override void Write(byte[] buffer, int offset, int count) => _sha.AppendData(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _sha.AppendData(buffer);
    public override void Flush() { }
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
        if (disposing) _sha.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>只写：剥掉明文流开头的元数据帧，其余字节转发到内层流。</summary>
internal sealed class FrameStripStream : Stream
{
    private readonly Stream _inner;
    private readonly byte[] _lenBuf = new byte[4];
    private int _lenGot;
    private int _metaLen = -1;
    private byte[]? _metaBuf;
    private int _metaGot;

    public ContainerMeta? Meta { get; private set; }

    public FrameStripStream(Stream inner) => _inner = inner;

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
        int pos = offset, end = offset + count;

        while (pos < end)
        {
            if (_metaLen < 0)
            {
                int take = Math.Min(4 - _lenGot, end - pos);
                Buffer.BlockCopy(buffer, pos, _lenBuf, _lenGot, take);
                _lenGot += take;
                pos += take;

                if (_lenGot == 4)
                {
                    _metaLen = BitConverter.ToInt32(_lenBuf, 0);
                    if (_metaLen <= 0 || _metaLen > ContainerMeta.MaxMetaBytes)
                        throw new InvalidDataException("容器元数据头非法。");
                    _metaBuf = new byte[_metaLen];
                }
                continue;
            }

            if (_metaGot < _metaLen)
            {
                int take = Math.Min(_metaLen - _metaGot, end - pos);
                Buffer.BlockCopy(buffer, pos, _metaBuf!, _metaGot, take);
                _metaGot += take;
                pos += take;

                if (_metaGot == _metaLen)
                {
                    try { Meta = JsonSerializer.Deserialize<ContainerMeta>(_metaBuf!); }
                    catch (JsonException) { Meta = null; }
                }
                continue;
            }

            _inner.Write(buffer, pos, end - pos);
            pos = end;
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty) return;
        Write(buffer.ToArray(), 0, buffer.Length);
    }

    public override void WriteByte(byte value) => Write(new[] { value }, 0, 1);
    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
