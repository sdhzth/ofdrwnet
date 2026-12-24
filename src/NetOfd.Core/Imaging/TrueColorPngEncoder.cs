using System.Buffers.Binary;
using System.IO.Compression;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 PNG 编码器：输出 24 位真彩色（PNG color type 2，<b>无 alpha 通道</b>），
/// 对齐 Java ofdrw 的 <c>new BufferedImage(w,h,TYPE_INT_RGB) + ImageIO.write(PNG)</c> 与
/// ofdgo 的 <c>KnownOpaque</c> 优化。
/// <para>
/// 不使用任何 native 图像库或 System.Drawing.Common —— ZLibStream 纯 BCL，
/// 跨平台（Windows/Linux/macOS）。仅当整幅位图<b>完全不透明</b>（alpha 全为 255）时调用方
/// 才应使用本编码器；含透明像素时须回退 RGBA 路径，否则会丢失透明信息（由调用方负责判定）。
/// </para>
/// <para>
/// 行滤波采用 Sub（filter type 1），压缩用 zlib 默认级别，输出体积通常比 Skia 的
/// RGBA8 PNG 小 40–60%；代价是 BGRA→RGB 转换 + 托管压缩比 Skia native 慢约 2×。
/// </para>
/// </summary>
public static class TrueColorPngEncoder
{
    /// <summary>把不透明 RasterBitmap（RGBA8888）编码为 24 位真彩色 PNG。</summary>
    public static byte[] Encode(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("位图尺寸非法");
        return EncodeCore(w, h, (x, y) =>
        {
            int src = (y * w + x) * 4;
            return (bitmap.Pixels[src], bitmap.Pixels[src + 1], bitmap.Pixels[src + 2]);
        });
    }

    private static byte[] EncodeCore(int w, int h, Func<int, int, (byte R, byte G, byte B)> sample)
    {
        int stride = w * 3 + 1;      // 每行：1 字节 filter + w 像素 ×3 字节
        var raw = new byte[stride * (long)h];

        byte prevR = 0, prevG = 0, prevB = 0;
        for (int y = 0; y < h; y++)
        {
            int dst = (int)((long)y * stride);
            raw[dst] = 1; // PNG filter type 1 = Sub（相邻像素差分，提升压缩率）
            prevR = prevG = prevB = 0;
            for (int x = 0; x < w; x++)
            {
                var (r, g, b) = sample(x, y);
                raw[dst + 1 + x * 3] = (byte)(r - prevR);
                raw[dst + 2 + x * 3] = (byte)(g - prevG);
                raw[dst + 3 + x * 3] = (byte)(b - prevB);
                prevR = r; prevG = g; prevB = b;
            }
        }

        byte[] zipped;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                z.Write(raw, 0, raw.Length);
            zipped = ms.ToArray();
        }

        using var png = new MemoryStream();
        png.Write(PngSignature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), h);
        ihdr[8] = 8; // bit depth 8
        ihdr[9] = 2; // color type 2 = truecolor RGB（无 alpha）
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", zipped);
        WriteChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    /// <summary>检测 RasterBitmap（RGBA8888）是否完全不透明。</summary>
    public static bool IsOpaque(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var p = bitmap.Pixels;
        for (int i = 3; i < p.Length; i += 4)
            if (p[i] != 255) return false;
        return true;
    }

    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var tb = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(tb);
        s.Write(data);
        var crcData = new byte[4 + data.Length];
        tb.CopyTo(crcData, 0);
        data.CopyTo(crcData, 4);
        Span<byte> cb = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(cb, Crc32(crcData));
        s.Write(cb);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
