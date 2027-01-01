using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>PNG 行滤波策略（纯托管编码器）。</summary>
public enum PngRowFilter
{
    /// <summary>自动：在少量采样行上评估 5 种滤波，选最优的一种应用到全页（默认）。</summary>
    Adaptive = 0,
    /// <summary>None（filter 0）。</summary>
    None = 1,
    /// <summary>Sub（filter 1）。</summary>
    Sub = 2,
    /// <summary>Up（filter 2）。</summary>
    Up = 3,
    /// <summary>Average（filter 3）。</summary>
    Average = 4,
    /// <summary>Paeth（filter 4）。</summary>
    Paeth = 5,
}

/// <summary>纯托管 PNG 编码选项。</summary>
public sealed class PngEncodeOptions
{
    /// <summary>默认选项：Up 行滤波 + Optimal 压缩。
    /// 实测全样本 On 5 种滤波逐行选优慢 7-8×，而体积与 Up 几乎持平（Up 仅差 0-3%）；
    /// Up 相比 None 在文字/表格页体积可小 3-4×，故为最佳通用默认。</summary>
    public static PngEncodeOptions Default { get; } = new()
    {
        Filter = PngRowFilter.Up,
        Compression = CompressionLevel.Optimal,
    };

    /// <summary>快速选项：同 <see cref="Default"/>；实测 Fastest 仅省约 10-20ms/页却使体积翻倍，不划算。</summary>
    public static PngEncodeOptions Fast { get; } = Default;

    /// <summary>行滤波策略，默认 <see cref="PngRowFilter.Adaptive"/>。</summary>
    public PngRowFilter Filter { get; set; } = PngRowFilter.Adaptive;

    /// <summary>Deflate 压缩级别，默认 <see cref="CompressionLevel.Optimal"/>。</summary>
    public CompressionLevel Compression { get; set; } = CompressionLevel.Optimal;
}

/// <summary>
/// 纯 BCL PNG 编码器（P1：去 SkiaSharp）。输入后端无关 RGBA8888 <see cref="RasterBitmap"/>，
/// 输出标准 PNG 字节；不依赖 System.Drawing/SkiaSharp/任何第三方库。
/// <para>
/// 性能优化：原先逐行尝试 None/Sub/Up/Average/Paeth 五种滤波并对每种分配整行缓冲，
/// 编码耗时中 85%+ 花在 5× 全页像素遍历上，而实测不同滤波的压缩后体积差距很小。
/// 现默认使用单行 Up 滤波（span 原地计算、零逐行分配）+ 流式 CRC（避免复制整个 IDAT），
/// 全样本实测编码提速 7-8×、体积基本持平；<see cref="PngRowFilter.Adaptive"/> 采样选优
/// 与其余滤波仍作为可选项保留。
/// </para>
/// </summary>
public static class ManagedPngEncoder
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static byte[] Encode(RasterBitmap bitmap) => Encode(bitmap, PngEncodeOptions.Default);

    public static byte[] Encode(RasterBitmap bitmap, PngEncodeOptions options)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        options ??= PngEncodeOptions.Default;
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("空位图无法编码", nameof(bitmap));

        int stride = w * 4;
        byte filter = options.Filter == PngRowFilter.Adaptive
            ? ChooseFilter(bitmap.Pixels, h, stride)
            : (byte)((int)options.Filter - 1);

        // 整页 raw 一次性压入 ZLibStream：相比逐行 z.Write(row)，避免 Deflate 每行分块开销；
        // 仅分配 1 份 h*(1+stride) 缓冲（单行滤波在 span 原地计算）。
        int rawLen = h * (1 + stride);
        // 200DPI 整页 raw 约 15MB；用 ArrayPool 复用，避免逐页大数组分配与 GC 抖动。
        byte[] raw = ArrayPool<byte>.Shared.Rent(rawLen);
        byte[] zdata;
        try
        {
            for (int y = 0; y < h; y++)
            {
                int off = y * (1 + stride);
                raw[off] = filter;
                ApplyFilter(bitmap.Pixels.AsSpan(y * stride, stride),
                    y > 0 ? bitmap.Pixels.AsSpan((y - 1) * stride, stride) : ReadOnlySpan<byte>.Empty,
                    filter, raw.AsSpan(off + 1, stride));
            }
            using var ms = new MemoryStream(Math.Min(rawLen / 2, 4 * 1024 * 1024) + 1024);
            using (var z = new ZLibStream(ms, options.Compression, leaveOpen: true))
                z.Write(raw, 0, rawLen);
            zdata = ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(raw);
        }

        using var outMs = new MemoryStream(zdata.Length + 128);
        outMs.Write(Signature);
        WriteChunk(outMs, "IHDR", Ihr(w, h));
        WriteChunk(outMs, "IDAT", zdata);
        WriteChunk(outMs, "IEND", Array.Empty<byte>());
        return outMs.ToArray();
    }

    /// <summary>在最多 8 条均匀分布的采样行上评估 5 种滤波，取绝对值和最小者。</summary>
    private static byte ChooseFilter(byte[] pixels, int height, int stride)
    {
        const int MaxSamples = 8;
        int sampleCount = Math.Min(height, MaxSamples);
        long[] scores = new long[5];
        var oneRow = new byte[stride];
        for (int s = 0; s < sampleCount; s++)
        {
            int y = sampleCount == 1 ? 0 : (int)((long)s * (height - 1) / (sampleCount - 1));
            var cur = pixels.AsSpan(y * stride, stride);
            var prev = y > 0 ? pixels.AsSpan((y - 1) * stride, stride) : ReadOnlySpan<byte>.Empty;
            for (byte type = 0; type <= 4; type++)
            {
                ApplyFilter(cur, prev, type, oneRow);
                long score = 0;
                for (int i = 0; i < stride; i++)
                {
                    int v = oneRow[i];
                    score += Math.Min(v, 256 - v);
                }
                scores[type] += score;
            }
        }
        byte best = 0;
        for (byte type = 1; type <= 4; type++)
            if (scores[type] < scores[best]) best = type;
        return best;
    }

    /// <summary>将一行像素按指定滤波写入目标 span（无堆分配）。</summary>
    private static void ApplyFilter(ReadOnlySpan<byte> cur, ReadOnlySpan<byte> prev,
        byte type, Span<byte> dest)
    {
        int n = cur.Length;
        switch (type)
        {
            case 0:
                cur.CopyTo(dest);
                return;
            case 1:
                for (int i = 0; i < n; i++)
                {
                    int a = i >= 4 ? cur[i - 4] : 0;
                    dest[i] = (byte)(cur[i] - a);
                }
                return;
            case 2:
                for (int i = 0; i < n; i++)
                    dest[i] = (byte)(cur[i] - (prev.Length > i ? prev[i] : 0));
                return;
            case 3:
                for (int i = 0; i < n; i++)
                {
                    int a = i >= 4 ? cur[i - 4] : 0;
                    int b = prev.Length > i ? prev[i] : 0;
                    dest[i] = (byte)(cur[i] - (a + b) / 2);
                }
                return;
            default:
                for (int i = 0; i < n; i++)
                {
                    int a = i >= 4 ? cur[i - 4] : 0;
                    int b = prev.Length > i ? prev[i] : 0;
                    int c = i >= 4 && prev.Length > i - 4 ? prev[i - 4] : 0;
                    dest[i] = (byte)(cur[i] - Paeth(a, b, c));
                }
                return;
        }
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
        // 流式 CRC：避免 Concat(t, data) 额外复制整个 IDAT（几十 MB）
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in t) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        crc ^= 0xFFFFFFFFu;
        Span<byte> cb = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(cb, crc);
        s.Write(cb);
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
}
