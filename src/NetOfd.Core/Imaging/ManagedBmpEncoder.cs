using System.Buffers.Binary;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 BMP 编码器（零 SkiaSharp / 零 System.Drawing / 零第三方库）。
/// <para>整页不透明时输出 24 位 BI_RGB；含 alpha 时输出 32 位 BI_RGB（BITMAPV4HEADER 带 alpha 掩码），
/// 自下而上扫描行、4 字节对齐。像素与输入逐字节一致（无量化、无压缩）。</para>
/// </summary>
public static class ManagedBmpEncoder
{
    public static byte[] Encode(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("位图尺寸无效", nameof(bitmap));

        bool opaque = IsOpaque(bitmap.Pixels);
        int bpp = opaque ? 24 : 32;
        int stride = ((w * bpp + 31) / 32) * 4; // 4 字节对齐
        int pixelBytes = stride * h;
        // 含 alpha 时用 BITMAPV5HEADER（PIL/GDI+ 均认其 alpha 掩码）；不透明时用 BITMAPINFOHEADER。
        int headerSize = opaque ? 54 : 14 + 124;
        int fileSize = headerSize + pixelBytes;
        var result = new byte[fileSize];
        var span = result.AsSpan();

        // ── BITMAPFILEHEADER (14) ──
        span[0] = (byte)'B'; span[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(2, 4), fileSize);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(10, 4), headerSize);

        // ── DIB 头：不透明用 BITMAPINFOHEADER(40)，含 alpha 用 BITMAPV5HEADER(124) ──
        int dib = opaque ? 40 : 124;;
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(14, 4), dib);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(18, 4), w);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(22, 4), h); // 正 = 自下而上
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(26, 2), 1);  // planes
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(28, 2), (ushort)bpp);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(30, 4), opaque ? 0 : 3); // BI_RGB / BI_BITFIELDS
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(34, 4), pixelBytes);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(38, 4), 2835);   // 72 DPI
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(42, 4), 2835);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(46, 4), 0);     // 全部调色板
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(50, 4), 0);     // 全部重要色
        if (!opaque)
        {
            // BITMAPV5HEADER：R/G/B/A 掩码 + CSType = LCS_sRGB
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(54, 4), 0x00FF0000);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(58, 4), 0x0000FF00);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(62, 4), 0x000000FF);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(66, 4), 0xFF000000);
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(70, 4), 0x73524742); // 'sRGB'
        }

        // ── 像素：BGR(A)，自下而上 ──
        var src = bitmap.Pixels;
        int dst = headerSize;
        for (int y = h - 1; y >= 0; y--)
        {
            int row = dst;
            for (int x = 0; x < w; x++)
            {
                int s = (y * w + x) * 4;
                result[row] = src[s + 2];     // B
                result[row + 1] = src[s + 1]; // G
                result[row + 2] = src[s];     // R
                if (!opaque) result[row + 3] = src[s + 3]; // A
                row += bpp / 8;
            }
            dst += stride;
        }
        return result;
    }

    private static bool IsOpaque(byte[] p)
    {
        for (int i = 3; i < p.Length; i += 4)
            if (p[i] != 255) return false;
        return true;
    }
}
