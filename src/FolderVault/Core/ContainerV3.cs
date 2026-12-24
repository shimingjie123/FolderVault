using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FolderVault;

/// <summary>
/// A-01：容器格式 v3。
///
/// v2 把元数据放在明文流最前面，靠整文件 HMAC 保护：想拿"这是哪个文件"必须先解密整份容器。
/// 500 GB 的保险箱重建索引就要读 500 GB。v3 把元数据拆成独立 AEAD 块放到文件尾部，
/// 内容改成 1 MB 分块 AES-256-GCM：读元数据只要"头 48 字节 + 尾 100 字节 + 几 KB 元数据"。
///
/// 布局：
///   Header(48)  Magic "FVLT"+3 | Alg | Flags | ChunkSize | NoncePrefix | Reserved
///   Chunk[0..n] AES-256-GCM 密文 + 16 字节 tag（Nonce = Prefix||序号，AAD = Header||序号）
///   Meta        元数据帧（4 字节长度 + JSON）的 GCM 密文 + tag（Nonce = Prefix||0xFFFFFFFF，
///               AAD = Header||Footer||"FV3META"）
///   Footer(100) 尾部魔数 | MetaOffset | MetaLen | ChunkCount | PlainLength | PayloadHash | FullHash
///
/// Footer 里存了两种哈希，含义与 v2 完全一致（FullHash = SHA256(元数据帧 + 内容)），
/// 所以索引里已有的哈希、改密后的校验、灾难重建的记录都能继续用，不需要迁移索引。
/// 分块 AEAD 先认证后输出，解密不再有"HMAC 通过前先写明文"的窗口。
/// </summary>
internal static class ContainerV3
{
    public static readonly byte[] Magic = { (byte)'F', (byte)'V', (byte)'L', (byte)'T', 3, 0, 0, 0 };
    private static readonly byte[] FooterMagic = { (byte)'F', (byte)'V', (byte)'3', (byte)'F', 0, 0, 0, 0 };
    private static readonly byte[] MetaAadTail = Encoding.ASCII.GetBytes("FV3META");
    private static readonly byte[] KeyInfo = Encoding.ASCII.GetBytes("FolderVault/container/v3/aead");

    public const int HeaderSize = 48;
    public const int FooterSize = 100;
    public const int TagSize = 16;
    public const int ChunkSize = 1024 * 1024;
    public const int AlgAesGcm = 1;

    private const uint MetaCounter = uint.MaxValue;

    public static bool IsV3(ReadOnlySpan<byte> head) =>
        head.Length >= Magic.Length && head[..Magic.Length].SequenceEqual(Magic);

    // ---------- 写入 ----------

    internal sealed class Writer : ContainerWriter
    {
        private readonly Stream _output;
        private readonly byte[] _key;
        private readonly byte[] _prefix;
        private readonly byte[] _header;
        private readonly byte[] _metaFrame;
        private readonly byte[] _chunk = new byte[ChunkSize];
        private readonly byte[] _cipher = new byte[ChunkSize];
        private readonly IncrementalHash _shaFull = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IncrementalHash _shaPayload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly AesGcm _gcm;
        private readonly byte[] _nonce = new byte[12];
        private readonly byte[] _chunkAad = new byte[HeaderSize + 4];
        private readonly CancellationToken _ct;
        private int _chunkLen;
        private uint _chunkIndex;
        private long _plainLength;
        private long _written;
        private bool _finished;

        public override byte[] PlainHash { get; protected set; } = Array.Empty<byte>();

        public Writer(Stream output, byte[] encKey, byte[] macKey, byte[] metaFrame,
            CancellationToken ct = default)
        {
            if (metaFrame.Length < 4 || metaFrame.Length > ContainerMeta.MaxMetaBytes + 4)
                throw new InvalidOperationException("容器元数据帧非法。");

            _output = output;
            _ct = ct;
            _metaFrame = metaFrame;
            _key = DeriveKey(encKey, macKey);
            _prefix = RandomNumberGenerator.GetBytes(8);
            _header = new byte[HeaderSize];
            Magic.CopyTo(_header, 0);
            _header[8] = AlgAesGcm;
            _header[9] = 0;
            BinaryPrimitives.WriteUInt32LittleEndian(_header.AsSpan(12, 4), ChunkSize);
            _prefix.CopyTo(_header, 16);

            _output.Write(_header, 0, _header.Length);
            _written = _header.Length;
            // 与 v2 保持同一口径：FullHash 覆盖"元数据帧 + 内容"
            _shaFull.AppendData(metaFrame);

            _gcm = new AesGcm(_key, TagSize);
            _prefix.CopyTo(_nonce);
            _header.CopyTo(_chunkAad, 0);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _ct.ThrowIfCancellationRequested();
            while (!buffer.IsEmpty)
            {
                int take = Math.Min(ChunkSize - _chunkLen, buffer.Length);
                buffer[..take].CopyTo(_chunk.AsSpan(_chunkLen));
                _chunkLen += take;
                buffer = buffer[take..];
                if (_chunkLen == ChunkSize) FlushChunk();
            }
        }

        private void FlushChunk()
        {
            if (_chunkLen == 0) return;
            _ct.ThrowIfCancellationRequested();
            if (_chunkIndex == MetaCounter)
                throw new InvalidOperationException("容器超过单文件分块上限（约 4 PB）。");

            var plain = _chunk.AsSpan(0, _chunkLen);
            var cipher = _cipher.AsSpan(0, _chunkLen);
            Span<byte> tag = stackalloc byte[TagSize];
            BinaryPrimitives.WriteUInt32LittleEndian(_nonce.AsSpan(8, 4), _chunkIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(_chunkAad.AsSpan(HeaderSize, 4), _chunkIndex);
            _gcm.Encrypt(_nonce, plain, cipher, tag, _chunkAad);

            _shaPayload.AppendData(plain);
            _shaFull.AppendData(plain);
            _output.Write(cipher);
            _output.Write(tag);
            _plainLength += _chunkLen;
            _written += _chunkLen + TagSize;
            _chunkLen = 0;
            _chunkIndex++;
        }

        public override void Finish()
        {
            if (_finished) return;
            _finished = true;

            FlushChunk();
            byte[] payloadHash = _shaPayload.GetHashAndReset();
            byte[] fullHash = _shaFull.GetHashAndReset();

            long metaOffset = _written;
            int metaLen = _metaFrame.Length + TagSize;
            byte[] footer = BuildFooter(metaOffset, metaLen, _chunkIndex, _plainLength,
                payloadHash, fullHash);

            byte[] metaNonce = BuildNonce(_prefix, MetaCounter);
            byte[] metaAad = BuildMetaAad(_header, footer);
            byte[] metaCipher = new byte[_metaFrame.Length];
            byte[] metaTag = new byte[TagSize];
            _gcm.Encrypt(metaNonce, _metaFrame, metaCipher, metaTag, metaAad);

            _output.Write(metaCipher);
            _output.Write(metaTag);
            _output.Write(footer);
            _output.Flush();

            PlainHash = fullHash;
        }

        public override void Flush() => _output.Flush();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written + _chunkLen;
        public override long Position
        {
            get => _written + _chunkLen;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _gcm.Dispose();
                _shaFull.Dispose();
                _shaPayload.Dispose();
                CryptographicOperations.ZeroMemory(_key);
            }
            base.Dispose(disposing);
        }
    }

    // ---------- 读取 ----------

    /// <summary>
    /// 只读元数据与尾部（KB 级），不解密内容。用于重建索引、扫描 .fvlock、改密预检。
    /// 返回 false 表示这不是 v3 容器（调用方回退到 v2 全量读取）。
    /// </summary>
    public static bool TryReadHeader(string path, byte[] encKey, byte[] macKey,
        out ContainerReadResult result, CancellationToken ct = default)
    {
        result = new ContainerReadResult();
        // P-D：头部快读按“头部/页脚/元数据帧”分段直读，禁用额外 80KB 顺序缓冲；
        // 既避免每容器固定分配 81920 字节，也避免大缓冲在多次 Seek 下的回填开销。
        // bufferSize=1 表示 FileStream 不做内部缓冲，ReadExactly 直接写入各小数组。
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        byte[] head = new byte[Magic.Length];
        try
        {
            ReadExactly(input, head);
        }
        catch (CryptographicException)
        {
            return false; // 短文件交给 v2 路径给出同样的“已损坏”提示
        }
        if (!IsV3(head)) return false;

        byte[] header = new byte[HeaderSize];
        head.CopyTo(header, 0);
        ReadExactly(input, header.AsSpan(Magic.Length));
        ct.ThrowIfCancellationRequested();

        int chunkSize = ParseHeader(header);
        Footer footer = ReadFooter(input, chunkSize);
        byte[] frame = DecryptMeta(input, header, footer, encKey, macKey);
        ContainerMeta? meta = ContainerMeta.ParseFrame(frame);
        if (meta == null) throw new CryptographicException("容器元数据缺失或损坏。");

        result = new ContainerReadResult
        {
            Meta = meta,
            FullHash = footer.FullHash,
            PayloadHash = footer.PayloadHash
        };
        return true;
    }

    /// <summary>完整解密：把"元数据帧 + 内容"按 v2 的同一形状写给 output，并返回 FullHash。</summary>
    public static void Decrypt(Stream input, byte[] header, Stream output, byte[] encKey, byte[] macKey,
        out byte[] fullHash, CancellationToken ct = default)
    {
        byte[] key = DeriveKey(encKey, macKey);
        try
        {
            int chunkSize = ParseHeader(header);
            Footer footer = ReadFooter(input, chunkSize);
            byte[] frame = DecryptMeta(input, header, footer, key);

            long expectedChunks = footer.PlainLength == 0
                ? 0
                : (footer.PlainLength + chunkSize - 1) / chunkSize;
            if (footer.ChunkCount != expectedChunks)
                throw new CryptographicException("容器文件已损坏（分块数不符）。");

            using var shaFull = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var shaPayload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            shaFull.AppendData(frame);
            output.Write(frame, 0, frame.Length);
            ct.ThrowIfCancellationRequested();

            // 元数据在尾部，内容从 header 之后开始
            input.Seek(HeaderSize, SeekOrigin.Begin);
            long remaining = footer.PlainLength;
            byte[] cipher = new byte[chunkSize + TagSize];
            byte[] plain = new byte[chunkSize];
            byte[] prefix = header.AsSpan(16, 8).ToArray();
            byte[] nonce = new byte[12];
            prefix.CopyTo(nonce, 0);
            byte[] aad = new byte[HeaderSize + 4];
            header.CopyTo(aad, 0);

            using var gcm = new AesGcm(key, TagSize);
            for (long i = 0; i < footer.ChunkCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                int len = (int)Math.Min(chunkSize, remaining);
                ReadExactly(input, cipher.AsSpan(0, len + TagSize));

                BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), (uint)i);
                BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(HeaderSize, 4), (uint)i);
                gcm.Decrypt(nonce, cipher.AsSpan(0, len), cipher.AsSpan(len, TagSize),
                    plain.AsSpan(0, len), aad);

                shaPayload.AppendData(plain.AsSpan(0, len));
                shaFull.AppendData(plain.AsSpan(0, len));
                output.Write(plain, 0, len);
                remaining -= len;
            }

            if (remaining != 0 || input.Position != footer.MetaOffset)
                throw new CryptographicException("容器文件已损坏（长度不符）。");

            fullHash = shaFull.GetHashAndReset();
            byte[] payloadHash = shaPayload.GetHashAndReset();
            if (!CryptographicOperations.FixedTimeEquals(fullHash, footer.FullHash) ||
                !CryptographicOperations.FixedTimeEquals(payloadHash, footer.PayloadHash))
                throw new CryptographicException("校验失败：密码不正确，或文件已损坏。");

            output.Flush();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private readonly struct Footer
    {
        public long MetaOffset { get; init; }
        public int MetaLen { get; init; }
        public long ChunkCount { get; init; }
        public long PlainLength { get; init; }
        public byte[] PayloadHash { get; init; }
        public byte[] FullHash { get; init; }
    }

    private static int ParseHeader(byte[] header)
    {
        if (header[8] != AlgAesGcm)
            throw new CryptographicException("容器文件已损坏（算法标识不符）。");
        int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12, 4));
        if (chunkSize < 4096 || chunkSize > 16 * 1024 * 1024)
            throw new CryptographicException("容器文件已损坏（分块大小非法）。");
        return chunkSize;
    }

    private static Footer ReadFooter(Stream input, int chunkSize)
    {
        long length = input.Length;
        if (length < HeaderSize + FooterSize)
            throw new CryptographicException("容器文件已损坏（长度不足）。");

        input.Seek(length - FooterSize, SeekOrigin.Begin);
        byte[] buf = new byte[FooterSize];
        ReadExactly(input, buf);
        if (!buf.AsSpan(0, 8).SequenceEqual(FooterMagic))
            throw new CryptographicException("容器文件已损坏（尾部标记不符）。");

        var footer = new Footer
        {
            MetaOffset = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8, 8)),
            MetaLen = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(16, 4)),
            ChunkCount = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(20, 8)),
            PlainLength = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(28, 8)),
            PayloadHash = buf.AsSpan(36, 32).ToArray(),
            FullHash = buf.AsSpan(68, 32).ToArray()
        };

        if (footer.MetaOffset < HeaderSize || footer.MetaLen < TagSize ||
            footer.MetaOffset + footer.MetaLen != length - FooterSize ||
            footer.ChunkCount < 0 || footer.PlainLength < 0)
            throw new CryptographicException("容器文件已损坏（尾部字段非法）。");

        // 结构自洽：分块数与长度必须对得上，元数据必须紧跟在最后一块之后。
        // 这样"只读头部"也能拒绝被截断/拼接过的文件，而不只是拒绝被改过哈希的文件。
        long expectedChunks = footer.PlainLength == 0
            ? 0
            : (footer.PlainLength + chunkSize - 1) / chunkSize;
        if (footer.ChunkCount != expectedChunks ||
            footer.MetaOffset != HeaderSize + footer.PlainLength + footer.ChunkCount * TagSize)
            throw new CryptographicException("容器文件已损坏（结构不符）。");
        return footer;
    }

    private static byte[] DecryptMeta(Stream input, byte[] header, Footer footer, byte[] encKey, byte[] macKey)
    {
        byte[] key = DeriveKey(encKey, macKey);
        try { return DecryptMeta(input, header, footer, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] DecryptMeta(Stream input, byte[] header, Footer footer, byte[] key)
    {
        if (footer.MetaLen > ContainerMeta.MaxMetaBytes + 4 + TagSize)
            throw new CryptographicException("容器文件已损坏（元数据过长）。");

        input.Seek(footer.MetaOffset, SeekOrigin.Begin);
        byte[] metaBuf = new byte[footer.MetaLen];
        ReadExactly(input, metaBuf);
        int frameLen = footer.MetaLen - TagSize;
        byte[] frame = new byte[frameLen];
        byte[] nonce = BuildNonce(header.AsSpan(16, 8).ToArray(), MetaCounter);
        byte[] aad = BuildMetaAad(header, BuildFooterBytes(footer));
        using (var gcm = new AesGcm(key, TagSize))
            gcm.Decrypt(nonce, metaBuf.AsSpan(0, frameLen), metaBuf.AsSpan(frameLen, TagSize), frame, aad);

        if (frame.Length < 4)
            throw new CryptographicException("容器元数据缺失或损坏。");
        int declared = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(0, 4));
        if (declared != frame.Length - 4 || declared <= 0 || declared > ContainerMeta.MaxMetaBytes)
            throw new CryptographicException("容器元数据缺失或损坏。");
        return frame;
    }

    // ---------- 字段拼装 ----------

    private static byte[] BuildFooter(long metaOffset, int metaLen, long chunkCount, long plainLength,
        byte[] payloadHash, byte[] fullHash)
    {
        byte[] footer = new byte[FooterSize];
        FooterMagic.CopyTo(footer, 0);
        BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(8, 8), metaOffset);
        BinaryPrimitives.WriteInt32LittleEndian(footer.AsSpan(16, 4), metaLen);
        BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(20, 8), chunkCount);
        BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(28, 8), plainLength);
        payloadHash.CopyTo(footer, 36);
        fullHash.CopyTo(footer, 68);
        return footer;
    }

    private static byte[] BuildFooterBytes(Footer footer) =>
        BuildFooter(footer.MetaOffset, footer.MetaLen, footer.ChunkCount, footer.PlainLength,
            footer.PayloadHash, footer.FullHash);

    private static byte[] BuildMetaAad(byte[] header, byte[] footer)
    {
        byte[] aad = new byte[header.Length + footer.Length + MetaAadTail.Length];
        header.CopyTo(aad, 0);
        footer.CopyTo(aad, header.Length);
        MetaAadTail.CopyTo(aad, header.Length + footer.Length);
        return aad;
    }

    private static byte[] BuildNonce(byte[] prefix, uint counter)
    {
        byte[] nonce = new byte[12];
        prefix.AsSpan(0, 8).CopyTo(nonce);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(8, 4), counter);
        return nonce;
    }

    private static byte[] DeriveKey(byte[] encKey, byte[] macKey)
    {
        byte[] ikm = new byte[encKey.Length + macKey.Length];
        encKey.CopyTo(ikm, 0);
        macKey.CopyTo(ikm, encKey.Length);
        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt: null, info: KeyInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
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

/// <summary>v2 / v3 共用的容器写入器接口。</summary>
internal abstract class ContainerWriter : Stream
{
    public abstract byte[] PlainHash { get; protected set; }
    public abstract void Finish();
}
