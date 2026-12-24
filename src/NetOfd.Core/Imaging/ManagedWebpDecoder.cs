using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 VP8L 无损 WebP 解码器（零 SkiaSharp / 零第三方库）。
/// 与 <see cref="ManagedWebpEncoder"/> 对称：支持其产出的「无 transform / 无 color cache /
/// 无 meta huffman / 无 LZ77」最小 VP8L 流；simple tree 与 full tree 均支持。
/// </summary>
public static class ManagedWebpDecoder
{
    private const int CodeLengthCodes = 19;
    private static readonly int[] StorageOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

    public static bool IsWebP(byte[] data)
        => data.Length >= 12 &&
           data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
           data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';


    public static RasterBitmap? Decode(byte[] data)
    {
        if (!IsWebP(data) || data.Length < 20) return null;
        int off = 12;
        while (off + 8 <= data.Length)
        {
            string fourcc = System.Text.Encoding.ASCII.GetString(data, off, 4);
            int size = data[off + 4] | (data[off + 5] << 8) | (data[off + 6] << 16) | (data[off + 7] << 24);
            off += 8;
            if (size < 0 || off + size > data.Length) return null;
            if (fourcc == "VP8L")
                return DecodeVp8L(data, off, size);
            off += size + (size & 1);
        }
        return null;
    }

    private static RasterBitmap? DecodeVp8L(byte[] data, int off, int size)
    {
        try
        {
            var br = new BitReader(data, off, size);
            if (br.Read(8) != 0x2F) return null;
            int w = br.Read(14) + 1, h = br.Read(14) + 1;
            br.Read(1); // alphaUsed
            br.Read(3); // version
            if (br.Read(1) != 0) return null; // transform
            if (br.Read(1) != 0) return null; // color cache
            if (br.Read(1) != 0) return null; // meta huffman

            var gTree = ReadTree(br, 256 + 24);
            var rTree = ReadTree(br, 256);
            var bTree = ReadTree(br, 256);
            var aTree = ReadTree(br, 256);
            _ = ReadTree(br, 40); // distance tree（本编码器不发射 LZ77）

            var result = new RasterBitmap(w, h);
            var px = result.Pixels;
            for (int i = 0, p = 0; i < w * h; i++, p += 4)
            {
                px[p + 1] = (byte)gTree.Decode(br);
                px[p] = (byte)rTree.Decode(br);
                px[p + 2] = (byte)bTree.Decode(br);
                px[p + 3] = (byte)aTree.Decode(br);
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private sealed class Huffman
    {
        private readonly Dictionary<uint, int> _map = new();
        private readonly int _maxLen;
        private readonly int _singleSymbol;

        public Huffman(int[] lengths)
        {
            _singleSymbol = -1;
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] > 0) { if (_singleSymbol >= 0) { _singleSymbol = -2; break; } _singleSymbol = i; }
            if (_singleSymbol >= 0) { _maxLen = 0; return; }
            var counts = new int[16];
            foreach (int l in lengths) if (l > 0) counts[l]++;
            counts[0] = 0;
            var next = new int[16];
            int code = 0;
            for (int len = 1; len <= 15; len++)
            {
                code = (code + counts[len - 1]) << 1;
                next[len] = code;
            }
            _maxLen = 0;
            for (int i = 0; i < lengths.Length; i++)
            {
                int len = lengths[i];
                if (len == 0) continue;
                int c = Reverse(next[len]++, len);
                _map[((uint)len << 24) | (uint)c] = i;
                if (len > _maxLen) _maxLen = len;
            }
        }

        private static int Reverse(int code, int len)
        {
            int r = 0;
            for (int i = 0; i < len; i++) { r = (r << 1) | (code & 1); code >>= 1; }
            return r;
        }

        public int Decode(BitReader br)
        {
            if (_singleSymbol >= 0) return _singleSymbol;
            uint acc = 0;
            int usedLen = 0;
            for (int len = 1; len <= _maxLen; len++)
            {
                usedLen = len;
                acc |= (uint)br.Read(1) << (len - 1);
                if (_map.TryGetValue(((uint)len << 24) | acc, out int sym)) return sym;
            }
            throw new InvalidDataException($"WebP Huffman 码无效 len={usedLen} acc={acc}");
        }
    }

    private static Huffman ReadTree(BitReader br, int alphabet)
    {
        if (br.Read(1) == 1)
        {
            // simple tree
            int count = br.Read(1) + 1;
            int sym0 = ReadSimpleSymbol(br);
            int sym1 = count == 2 ? br.Read(8) : sym0;
            var lengths = new int[alphabet];
            lengths[sym0] = 1;
            if (count == 2) lengths[sym1] = 1;
            return new Huffman(lengths);
        }
        // full tree：先读取 code-length-code 的 19 个 bitdepth
        int codesToStore = br.Read(4) + 4;
        var clDepths = new int[CodeLengthCodes];
        for (int i = 0; i < codesToStore; i++)
            clDepths[StorageOrder[i]] = br.Read(3);
        br.Read(1); // no trimming（本编码器固定写 0）
        var cl = new Huffman(clDepths);
        var treeLengths = new int[alphabet];
        int prev = 8;
        int index = 0;
        while (index < alphabet)
        {
            int sym = cl.Decode(br);
            if (sym == 16)
            {
                int run = br.Read(2) + 3;
                for (int j = 0; j < run && index < alphabet; j++) treeLengths[index++] = prev;
            }
            else if (sym == 17)
            {
                int run = br.Read(3) + 3;
                for (int j = 0; j < run && index < alphabet; j++) treeLengths[index++] = 0;
                prev = 0;
            }
            else if (sym == 18)
            {
                int run = br.Read(7) + 11;
                for (int j = 0; j < run && index < alphabet; j++) treeLengths[index++] = 0;
                prev = 0;
            }
            else
            {
                treeLengths[index++] = sym;
                prev = sym;
            }
        }
        return new Huffman(treeLengths);
    }

    private static int ReadSimpleSymbol(BitReader br)
        => br.Read(1) == 0 ? br.Read(1) : br.Read(8);

    private sealed class BitReader
    {
        private readonly byte[] _data;
        private readonly int _end;
        private int _pos;
        private uint _buf;
        private int _bits;

        public BitReader(byte[] data, int start, int count) { _data = data; _pos = start; _end = start + count; }

        public int Read(int n)
        {
            while (_bits < n)
            {
                if (_pos >= _end) throw new EndOfStreamException("WebP 位流提前结束");
                _buf |= (uint)_data[_pos++] << _bits;
                _bits += 8;
            }
            int v = (int)(_buf & ((1u << n) - 1));
            _buf >>= n;
            _bits -= n;
            return v;
        }
    }
}
