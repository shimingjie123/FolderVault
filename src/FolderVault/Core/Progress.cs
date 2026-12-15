using System.Globalization;

namespace FolderVault;

/// <summary>Q-12：真实字节进度。Stage 是"校验/解密/加密/解压"，ItemName 只用于显示。</summary>
/// <param name="Index">当前处理的是第几个对象（1 起，0 表示不区分批次）。</param>
/// <param name="Total">本次一共要处理多少个对象（0 表示不区分批次）。</param>
internal readonly record struct ProgressInfo(long BytesDone, long BytesTotal, string Stage, string ItemName = "",
    int Index = 0, int Total = 0)
{
    public double Fraction => BytesTotal > 0 ? Math.Clamp((double)BytesDone / BytesTotal, 0d, 1d) : 0d;

    public int Percent => (int)Math.Round(Fraction * 100, MidpointRounding.AwayFromZero);

    public static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return v.ToString(i == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[i];
    }

    /// <summary>把秒数写成"约 8 秒 / 约 2 分 10 秒"；未知或过长时给一句人话。</summary>
    public static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return "剩余时间未知";
        if (seconds < 1) return "即将完成";
        if (seconds > 3600) return "剩余超过 1 小时";
        if (seconds < 60) return "剩余约 " + (int)Math.Ceiling(seconds) + " 秒";
        int total = (int)Math.Ceiling(seconds);
        return "剩余约 " + (total / 60) + " 分 " + (total % 60) + " 秒";
    }

    public string Describe(double bytesPerSecond = 0)
    {
        string head = (string.IsNullOrEmpty(Stage) ? "处理中" : Stage);
        if (BytesTotal <= 0) return head + "…";
        string text = head + " " + Percent + "%（" + FormatBytes(BytesDone) + " / " + FormatBytes(BytesTotal) + "）";
        if (bytesPerSecond > 1)
        {
            text += " · " + FormatBytes((long)bytesPerSecond) + "/s";
            double remaining = (BytesTotal - BytesDone) / bytesPerSecond;
            text += " · " + FormatEta(remaining);
        }
        return text;
    }
}

/// <summary>
/// 只写包装：把每次写入的字节数累加并回调（默认 200ms 节流）。
/// 用在加密/解密的输出端，就能在不改 Crypto 签名的前提下拿到真实进度。
/// </summary>
internal sealed class CountingWriteStream : Stream
{
    private readonly Stream _inner;
    private readonly long _total;
    private readonly Action<long> _report;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private long _done;
    private long _lastReportMs;

    public CountingWriteStream(Stream inner, long total, Action<long> report)
    {
        _inner = inner;
        _total = total;
        _report = report;
    }

    public long BytesWritten => _done;

    public override void Write(byte[] buffer, int offset, int count)
    {
        _inner.Write(buffer, offset, count);
        Advance(count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _inner.Write(buffer);
        Advance(buffer.Length);
    }

    public override void WriteByte(byte value)
    {
        _inner.WriteByte(value);
        Advance(1);
    }

    private void Advance(int count)
    {
        _done += count;
        long now = _clock.ElapsedMilliseconds;
        if (now - _lastReportMs < 200 && _done < _total) return;
        _lastReportMs = now;
        _report(_done);
    }

    public override void Flush() => _inner.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _total;
    public override long Position
    {
        get => _done;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // 收尾时补报一次 100%，避免进度条停在 97%
            if (_done > 0) _report(_done);
            _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}
