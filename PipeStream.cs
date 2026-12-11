using System.Collections.Concurrent;

namespace FolderVault;

/// <summary>
/// Q-14：把"推送式解密"接到"拉取式 TarReader"上的有界管道。
/// 写端在解密线程，读端在解压线程；容量有限，避免大目录把内存吃满。
/// </summary>
internal sealed class BlockingPipeStream : Stream
{
    private readonly BlockingCollection<byte[]> _chunks = new(boundedCapacity: 8);
    private byte[]? _current;
    private int _offset;
    private Exception? _error;

    public override int Read(byte[] buffer, int offset, int count)
    {
        while (true)
        {
            if (_current != null && _offset < _current.Length)
            {
                int n = Math.Min(count, _current.Length - _offset);
                Buffer.BlockCopy(_current, _offset, buffer, offset, n);
                _offset += n;
                return n;
            }

            _current = null;
            _offset = 0;
            try
            {
                if (_chunks.TryTake(out byte[]? chunk, Timeout.Infinite))
                {
                    _current = chunk;
                    continue;
                }
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }

            if (_error != null) throw new IOException("解密流读取失败。", _error);
            return 0; // 写端已完成
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count <= 0) return;
        var copy = new byte[count];
        Buffer.BlockCopy(buffer, offset, copy, 0, count);
        try
        {
            _chunks.Add(copy);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 读端已放弃（用户取消或解压失败），让解密线程尽快退出
            throw new IOException("解压已中止。");
        }
    }

    public void CompleteWriting()
    {
        try { _chunks.CompleteAdding(); }
        catch (ObjectDisposedException) { }
    }

    public void Fail(Exception ex)
    {
        _error = ex;
        CompleteWriting();
    }

    public override void Flush() { }
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(Span<byte> buffer)
    {
        var tmp = new byte[buffer.Length];
        int n = Read(tmp, 0, tmp.Length);
        tmp.AsSpan(0, n).CopyTo(buffer);
        return n;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var tmp = buffer.ToArray();
        Write(tmp, 0, tmp.Length);
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CompleteWriting();
            _chunks.Dispose();
        }
        base.Dispose(disposing);
    }
}
