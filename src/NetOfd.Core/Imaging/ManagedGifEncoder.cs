using System.Buffers.Binary;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 GIF89a 编码器（零 SkiaSharp / 零 System.Drawing / 零第三方库）。
/// <para>固定 256 色全局调色板（6×6×6 色立方 + 灰度 ramp），最近色匹配无抖动；
/// alpha&lt;128 的像素映射到透明索引。LZW 压缩为标准 GIF 变长码实现。</para>
/// </summary>
public static class ManagedGifEncoder
{
    private static readonly byte[] Palette = BuildPalette();
    private const int TransparentIndex = 255;

    public static byte[] Encode(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("位图尺寸无效", nameof(bitmap));

        bool hasTransparent = false;
        var indices = new byte[w * h];
        var src = bitmap.Pixels;
        for (int i = 0, p = 0; i < indices.Length; i++, p += 4)
        {
            if (src[p + 3] < 128) { indices[i] = TransparentIndex; hasTransparent = true; }
            else indices[i] = Nearest(src[p], src[p + 1], src[p + 2]);
        }

        using var ms = new MemoryStream();
        ms.Write("GIF89a"u8);
        WriteU16(ms, w); WriteU16(ms, h);
        ms.WriteByte(0xF7); // GCT flag=1, color resolution=7, sort=0, size=256
        ms.WriteByte(0);    // background
        ms.WriteByte(0);    // pixel aspect
        ms.Write(Palette);  // 256*3
        if (hasTransparent)
        {
            // Graphic Control Extension：透明色索引
            ms.WriteByte(0x21); ms.WriteByte(0xF9); ms.WriteByte(4); ms.WriteByte(1);
            WriteU16(ms, 0); // delay
            ms.WriteByte(TransparentIndex); ms.WriteByte(0);
        }
        // Image Descriptor
        ms.WriteByte(0x2C);
        WriteU16(ms, 0); WriteU16(ms, 0); WriteU16(ms, w); WriteU16(ms, h);
        ms.WriteByte(0); // no local table / no interlace
        // LZW
        ms.WriteByte(8); // LZW minimum code size
        var lzw = Lzw(indices);
        for (int p = 0; p < lzw.Length; p += 255)
        {
            int n = Math.Min(255, lzw.Length - p);
            ms.WriteByte((byte)n); ms.Write(lzw, p, n);
        }
        ms.WriteByte(0); // block terminator
        ms.WriteByte(0x3B); // trailer
        return ms.ToArray();
    }

    private static void WriteU16(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v);
        s.Write(b);
    }

    private static byte[] BuildPalette()
    {
        var p = new byte[256 * 3];
        int k = 0;
        for (int r = 0; r < 6; r++)
            for (int g = 0; g < 6; g++)
                for (int b = 0; b < 6; b++)
                {
                    p[k++] = (byte)(r * 51); p[k++] = (byte)(g * 51); p[k++] = (byte)(b * 51);
                }
        // 剩余 216..254：16 级灰度（近似），255 保留为透明索引
        for (int i = 216; i < 255; i++)
        {
            byte v = (byte)((i - 216) * 17);
            p[k++] = v; p[k++] = v; p[k++] = v;
        }
        p[k++] = 0; p[k++] = 0; p[k++] = 0; // transparent
        return p;
    }

    private static byte Nearest(byte r, byte g, byte b)
    {
        int best = 0, bestD = int.MaxValue;
        for (int i = 0; i < 255; i++)
        {
            int dr = r - Palette[i * 3], dg = g - Palette[i * 3 + 1], db = b - Palette[i * 3 + 2];
            int d = dr * dr + dg * dg + db * db;
            if (d < bestD) { bestD = d; best = i; if (d == 0) break; }
        }
        return (byte)best;
    }

    /// <summary>标准 GIF LZW：最小码长 8，clear=256, EOI=257，码长随字典增长到 12。</summary>
    private static byte[] Lzw(byte[] indices)
    {
        var outBytes = new List<byte>();
        int codeSize = 9, nextCode = 258;
        var dict = new Dictionary<int, int>(); // (prefix<<8)|suffix -> code
        int bitBuf = 0, bitCount = 0;

        void Emit(int code)
        {
            bitBuf |= code << bitCount;
            bitCount += codeSize;
            while (bitCount >= 8) { outBytes.Add((byte)bitBuf); bitBuf >>= 8; bitCount -= 8; }
        }

        Emit(256); // clear
        if (indices.Length == 0) { Emit(257); Flush(); return outBytes.ToArray(); }

        int prefix = indices[0];
        for (int i = 1; i < indices.Length; i++)
        {
            int c = indices[i];
            int key = (prefix << 8) | c;
            if (dict.TryGetValue(key, out int code))
            {
                prefix = code;
                continue;
            }
            Emit(prefix);
            if (nextCode < 4096)
            {
                dict[key] = nextCode++;
                if (nextCode > (1 << codeSize) && codeSize < 12) codeSize++;
            }
            else
            {
                Emit(256); dict.Clear(); codeSize = 9; nextCode = 258;
            }
            prefix = c;
        }
        Emit(prefix);
        Emit(257);
        Flush();
        return outBytes.ToArray();

        void Flush() { if (bitCount > 0) outBytes.Add((byte)bitBuf); }
    }
}
