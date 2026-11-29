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
    /// <summary>根项目的安全描述符（SDDL，含 owner/group/DACL）。</summary>
    public string SecurityRoot { get; set; } = "";
    /// <summary>目录内各条目相对路径 → SDDL；用于还原显式 ACL。</summary>
    public Dictionary<string, string> SecurityEntries { get; set; } = new(StringComparer.OrdinalIgnoreCase);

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

    /// <summary>只读容器头部元数据（仍会完整校验 HMAC，代价是一次全量读取）。</summary>
    public static ContainerMeta? Read(string containerPath, byte[] encKey, byte[] macKey)
    {
        try
        {
            using var input = new FileStream(containerPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
            using var sink = new FrameStripStream(Stream.Null);
            Crypto.DecryptStream(input, sink, encKey, macKey, out _);
            return sink.Meta;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>只读：先吐前缀字节，再转发内层流。</summary>
internal sealed class ConcatReadStream : Stream
{
    private readonly byte[] _prefix;
    private readonly Stream _inner;
    private int _pos;

    public ConcatReadStream(byte[] prefix, Stream inner)
    {
        _prefix = prefix;
        _inner = inner;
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
        if (_pos < _prefix.Length)
        {
            int n = Math.Min(count, _prefix.Length - _pos);
            Buffer.BlockCopy(_prefix, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        return _inner.Read(buffer, offset, count);
    }

    public override int Read(Span<byte> buffer)
    {
        if (_pos < _prefix.Length)
        {
            int n = Math.Min(buffer.Length, _prefix.Length - _pos);
            _prefix.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }
        return _inner.Read(buffer);
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
