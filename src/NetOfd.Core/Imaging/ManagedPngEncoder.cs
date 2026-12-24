using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯 BCL PNG 编码器（P1：去 SkiaSharp）。输入后端无关 RGBA8888 <see cref="RasterBitmap"/>，
/// 输出标准 PNG 字节；不依赖 System.Drawing/SkiaSharp/任何第三方库。
/// <para>逐扫描线尝试 None/Sub/Up/Average/Paeth 五种 filter，取绝对值和最小者。</para>
/// </summary>
public static class ManagedPngEncoder
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static byte[] Encode(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("空位图无法编码", nameof(bitmap));

        var raw = new byte[h * (1 + w * 4)];
        var prev = new byte[w * 4];
        for (int y = 0; y < h; y++)
        {
            int rowStart = y * (1 + w * 4);
            var cur = new byte[w * 4];
            Buffer.BlockCopy(bitmap.Pixels, y * w * 4, cur, 0, w * 4);
            var (filter, filtered) = BestFilter(cur, prev);
            raw[rowStart] = filter;
            Buffer.BlockCopy(filtered, 0, raw, rowStart + 1, w * 4);
            prev = cur;
        }

        byte[] zdata;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            zdata = ms.ToArray();
        }

        using var outMs = new MemoryStream();
        outMs.Write(Signature);
        WriteChunk(outMs, "IHDR", Ihr(w, h));
        WriteChunk(outMs, "IDAT", zdata);
        WriteChunk(outMs, "IEND", Array.Empty<byte>());
        return outMs.ToArray();
    }

    private static byte[] Ihr(int w, int h)
    {
        var b = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4, 4), h);
        b[8] = 8;  // bit depth
        b[9] = 6;  // color type RGBA
        b[10] = 0; b[11] = 0; b[12] = 0;
        return b;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        uint crc = Crc32(Concat(t, data));
        Span<byte> cb = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(cb, crc);
        s.Write(cb);
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }

    private static (byte Filter, byte[] Data) BestFilter(byte[] cur, byte[] prev)
    {
        int n = cur.Length;
        var best = new byte[n];
        byte bestType = 0;
        long bestScore = long.MaxValue;
        for (byte type = 0; type <= 4; type++)
        {
            var trial = new byte[n];
            long score = 0;
            for (int i = 0; i < n; i++)
            {
                int a = i >= 4 ? cur[i - 4] : 0;
                int b = prev[i];
                int c = i >= 4 ? prev[i - 4] : 0;
                int predictor = type switch
                {
                    0 => 0,
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => 0,
                };
                int v = (cur[i] - predictor) & 0xFF;
                trial[i] = (byte)v;
                score += Math.Min(v, 256 - v);
            }
            if (score < bestScore) { bestScore = score; bestType = type; best = trial; }
        }
        return (bestType, best);
    }

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static readonly uint[] CrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
    private static uint Crc32(byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
