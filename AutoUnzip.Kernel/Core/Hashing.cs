using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace AutoUnzip.Kernel;

/// <summary>[v3.7.0+] 单个文件的三种哈希（小写十六进制，Blake3/SHA256 64 位，CRC32 8 位）。</summary>
public readonly record struct HashTriple(string Blake3, string Sha256, string Crc32);

/// <summary>
/// [v3.7.0+] 哈希工具：Blake3（纯 C# 流式实现，无第三方依赖）、SHA-256、CRC32（IEEE）
/// 单趟读文件全部算出，供解压记录 / Krokiet 缓存比对使用。
/// </summary>
public static class Hashing
{
    /// <summary>单趟流式计算文件三种哈希；文件不存在/无权限时返回空字符串三元组。</summary>
    public static HashTriple ComputeFile(string path)
    {
        try
        {
            var b3 = new Blake3Hasher();
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var crc = new Crc32Hasher();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            var buf = new byte[1 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0)
            {
                b3.Append(buf.AsSpan(0, n));
                sha.AppendData(buf, 0, n);
                crc.Append(buf.AsSpan(0, n));
            }
            var shaHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            return new HashTriple(b3.FinishHex(), shaHex, crc.FinishHex());
        }
        catch (Exception)
        {
            return new HashTriple("", "", "");
        }
    }

    /// <summary>只算 Blake3（与 Krokiet 缓存哈希一致）。</summary>
    public static string Blake3File(string path)
    {
        try
        {
            var b3 = new Blake3Hasher();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan);
            var buf = new byte[1 << 20];
            int n;
            while ((n = fs.Read(buf, 0, buf.Length)) > 0) b3.Append(buf.AsSpan(0, n));
            return b3.FinishHex();
        }
        catch (Exception)
        {
            return "";
        }
    }

    public static byte[] Blake3Hash(ReadOnlySpan<byte> data)
    {
        var hasher = new Blake3Hasher();
        hasher.Append(data);
        return hasher.Finish();
    }

    public static string Blake3Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(Blake3Hash(data)).ToLowerInvariant();

    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = new Crc32Hasher();
        crc.Append(data);
        return crc.Finish();
    }

    public static string Crc32Hex(ReadOnlySpan<byte> data) => Crc32(data).ToString("x8");
}

/// <summary>[v3.7.0+] CRC32（IEEE 802.3，多项式 0xEDB88320，与 zip/Krokiet 一致）。</summary>
public sealed class Crc32Hasher
{
    private static readonly uint[] Table = BuildTable();
    private uint _crc = 0xFFFFFFFFu;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = _crc;
        foreach (byte b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        _crc = crc;
    }

    public uint Finish() => ~_crc;

    public string FinishHex() => Finish().ToString("x8");
}

/// <summary>
/// [v3.7.0+] BLAKE3 流式哈希（hash 模式，256 位输出；纯 C# 实现，对齐官方参考实现）。
/// 支持任意长度输入：1024 字节一个 chunk，64 字节一个 block，二进制 Merkle 树合并。
/// </summary>
public sealed class Blake3Hasher
{
    private static readonly uint[] IV =
    {
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u,
    };

    private static readonly byte[] MsgPermutation = { 2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8 };
    private const uint ChunkStart = 1u;
    private const uint ChunkEnd = 2u;
    private const uint ParentFlag = 4u;
    private const uint RootFlag = 8u;

    private readonly byte[] _chunk = new byte[1024];
    private int _chunkLen;
    private readonly List<uint[]> _cvStack = new();
    private ulong _chunkCounter;
    private bool _finished;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished) throw new InvalidOperationException("Blake3Hasher 已完成，不能继续追加数据");
        while (data.Length > 0)
        {
            if (_chunkLen == 1024) PushFullChunk();
            int take = Math.Min(1024 - _chunkLen, data.Length);
            data[..take].CopyTo(_chunk.AsSpan(_chunkLen));
            _chunkLen += take;
            data = data[take..];
        }
    }

    private void PushFullChunk()
    {
        var cv = ChunkOutput(_chunkCounter, _chunk.AsSpan(0, 1024)).ChainingValue();
        AddChainingValue(cv, _chunkCounter + 1);
        _chunkCounter++;
        _chunkLen = 0;
    }

    // 与官方 Hasher::add_chunk_chaining_value 一致：合并二进制树，栈里保留左侧子树 CV。
    private void AddChainingValue(uint[] newCv, ulong totalChunks)
    {
        while ((totalChunks & 1) == 0)
        {
            var left = _cvStack[^1];
            _cvStack.RemoveAt(_cvStack.Count - 1);
            newCv = ParentOutput(left, newCv).ChainingValue();
            totalChunks >>= 1;
        }
        _cvStack.Add(newCv);
    }

    public byte[] Finish()
    {
        var bytes = new byte[32];
        if (_finished) return bytes;
        _finished = true;

        var output = FinalOutput();
        var words = output.RootWords();
        for (int i = 0; i < 8; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        return bytes;
    }

    public string FinishHex() => Convert.ToHexString(Finish()).ToLowerInvariant();

    private Blake3Output FinalOutput()
    {
        var last = ChunkOutput(_chunkCounter, _chunk.AsSpan(0, _chunkLen));
        if (_cvStack.Count == 0) return last;

        var right = last.ChainingValue();
        var left = _cvStack[^1];
        _cvStack.RemoveAt(_cvStack.Count - 1);
        var output = ParentOutput(left, right);
        while (_cvStack.Count > 0)
        {
            left = _cvStack[^1];
            _cvStack.RemoveAt(_cvStack.Count - 1);
            output = ParentOutput(left, output.ChainingValue());
        }
        return output;
    }

    private static Blake3Output ChunkOutput(ulong chunkCounter, ReadOnlySpan<byte> data)
    {
        var cv = (uint[])IV.Clone();
        int blockCount = Math.Max(1, (data.Length + 63) / 64);
        for (int i = 0; i < blockCount; i++)
        {
            int blockLen = Math.Min(64, data.Length - i * 64);
            var block = new uint[16];
            var src = data.Slice(i * 64, blockLen);
            for (int w = 0; w < 16; w++)
            {
                uint word = 0;
                int off = w * 4;
                if (off + 4 <= blockLen)
                    word = BinaryPrimitives.ReadUInt32LittleEndian(src.Slice(off, 4));
                else if (off < blockLen)
                {
                    // 末尾不足 4 字节：按小端补 0
                    for (int b = 0; b < blockLen - off; b++)
                        word |= (uint)src[off + b] << (8 * b);
                }
                block[w] = word;
            }
            uint flags = 0;
            if (i == 0) flags |= ChunkStart;
            if (i == blockCount - 1) flags |= ChunkEnd;
            if (i == blockCount - 1)
                return new Blake3Output(cv, block, chunkCounter, (uint)blockLen, flags);
            var words = Compress(cv, block, chunkCounter, 64, flags);
            cv = new[] { words[0], words[1], words[2], words[3], words[4], words[5], words[6], words[7] };
        }
        // 不可达（blockCount >= 1 时循环最后一块直接返回）
        return new Blake3Output(cv, new uint[16], chunkCounter, 0, ChunkStart | ChunkEnd);
    }

    private static Blake3Output ParentOutput(uint[] leftCv, uint[] rightCv)
    {
        var block = new uint[16];
        for (int i = 0; i < 8; i++)
        {
            block[i] = leftCv[i];
            block[i + 8] = rightCv[i];
        }
        return new Blake3Output((uint[])IV.Clone(), block, 0, 64, ParentFlag);
    }

    private static uint[] Compress(uint[] cv, uint[] blockWords, ulong counter, uint blockLen, uint flags)
    {
        Span<uint> state = stackalloc uint[16];
        for (int i = 0; i < 8; i++) state[i] = cv[i];
        state[8] = IV[0];
        state[9] = IV[1];
        state[10] = IV[2];
        state[11] = IV[3];
        state[12] = (uint)counter;
        state[13] = (uint)(counter >> 32);
        state[14] = blockLen;
        state[15] = flags;

        Span<uint> m = stackalloc uint[16];
        for (int i = 0; i < 16; i++) m[i] = blockWords[i];
        Span<uint> next = stackalloc uint[16];

        for (int round = 0; round < 7; round++)
        {
            G(state, 0, 4, 8, 12, m[0], m[1]);
            G(state, 1, 5, 9, 13, m[2], m[3]);
            G(state, 2, 6, 10, 14, m[4], m[5]);
            G(state, 3, 7, 11, 15, m[6], m[7]);
            G(state, 0, 5, 10, 15, m[8], m[9]);
            G(state, 1, 6, 11, 12, m[10], m[11]);
            G(state, 2, 7, 8, 13, m[12], m[13]);
            G(state, 3, 4, 9, 14, m[14], m[15]);
            if (round < 6)
            {
                for (int i = 0; i < 16; i++) next[i] = m[MsgPermutation[i]];
                next.CopyTo(m);
            }
        }

        var outWords = new uint[16];
        for (int i = 0; i < 8; i++)
        {
            outWords[i] = state[i] ^ state[i + 8];
            outWords[i + 8] = state[i + 8] ^ cv[i];
        }
        return outWords;
    }

    private static void G(Span<uint> s, int a, int b, int c, int d, uint mx, uint my)
    {
        s[a] = unchecked(s[a] + s[b] + mx);
        s[d] = RotateRight(s[d] ^ s[a], 16);
        s[c] = unchecked(s[c] + s[d]);
        s[b] = RotateRight(s[b] ^ s[c], 12);
        s[a] = unchecked(s[a] + s[b] + my);
        s[d] = RotateRight(s[d] ^ s[a], 8);
        s[c] = unchecked(s[c] + s[d]);
        s[b] = RotateRight(s[b] ^ s[c], 7);
    }

    private static uint RotateRight(uint value, int bits) => (value >> bits) | (value << (32 - bits));

    private sealed class Blake3Output
    {
        private readonly uint[] _inputCv;
        private readonly uint[] _blockWords;
        private readonly ulong _counter;
        private readonly uint _blockLen;
        private readonly uint _flags;

        public Blake3Output(uint[] inputCv, uint[] blockWords, ulong counter, uint blockLen, uint flags)
        {
            _inputCv = inputCv;
            _blockWords = blockWords;
            _counter = counter;
            _blockLen = blockLen;
            _flags = flags;
        }

        public uint[] ChainingValue()
        {
            var words = Compress(_inputCv, _blockWords, _counter, _blockLen, _flags);
            return new[] { words[0], words[1], words[2], words[3], words[4], words[5], words[6], words[7] };
        }

        public uint[] RootWords() => Compress(_inputCv, _blockWords, _counter, _blockLen, _flags | RootFlag);
    }
}
