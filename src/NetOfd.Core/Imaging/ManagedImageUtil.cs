using System;
using System.Buffers.Binary;
using System.IO;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管图像解码统一入口（零 SkiaSharp / 零 System.Drawing）。
/// <para>PNG/JPEG 走已有自研解码器；BMP/GIF 用 BCL 手写解析；其余未知格式返回 null，
/// 由调用方决定回退策略（不隐式引入第三方图像库）。</para>
/// </summary>
public static class ManagedImageUtil
{
    /// <summary>按文件头分发解码；失败/不支持返回 null。</summary>
    public static RasterBitmap? Decode(byte[] data)
    {
        if (data is null || data.Length < 8) return null;
        if (ManagedPngDecoder.IsPng(data)) return ManagedPngDecoder.Decode(data);
        if (ManagedJpegDecoder.IsJpeg(data))
            try { return ManagedJpegDecoder.Decode(data); } catch { return null; }
        if (IsBmp(data)) return DecodeBmp(data);
        if (IsGif(data)) return DecodeGif(data);
        if (ManagedWebpDecoder.IsWebP(data)) return ManagedWebpDecoder.Decode(data);
        return null;
    }

    /// <summary>
    /// 按目标像素尺寸解码：JPEG 在 DCT 域按 2/4/8 整数因子缩小解码（输出不小于目标尺寸），
    /// 用于大尺寸底纹/背景图缩小绘制时降低托管堆峰值与解码耗时；其余格式回退全尺寸解码。
    /// </summary>
    public static RasterBitmap? Decode(byte[] data, int targetWidth, int targetHeight)
    {
        if (data is null || data.Length < 8) return null;
        if (ManagedJpegDecoder.IsJpeg(data) && targetWidth > 0 && targetHeight > 0)
        {
            try { return ManagedJpegDecoder.Decode(data, targetWidth, targetHeight); }
            catch { return null; }
        }
        return Decode(data);
    }

    /// <summary>
    /// 轻量读取图片宽高（只解析文件头，不解码像素）。
    /// 支持 PNG / JPEG / BMP / GIF / WebP(VP8/VP8L/VP8X)，与 <see cref="Decode(byte[])"/> 的格式集合一致。
    /// 用于 SVG 原始字节直通场景：只需宽高计算几何，无需完整解码。
    /// </summary>
    public static bool TryGetSize(byte[] data, out int width, out int height)
    {
        width = height = 0;
        if (data is null || data.Length < 12) return false;
        // PNG: IHDR 位于 offset 16..23
        if (ManagedPngDecoder.IsPng(data) && data.Length >= 24)
        {
            width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
            height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
            return width > 0 && height > 0;
        }
        // JPEG: 扫描 SOF0..SOF15（排除 DHT/C4、JPG/C8、DAC/CC）
        if (ManagedJpegDecoder.IsJpeg(data))
        {
            int p = 2;
            while (p + 9 < data.Length)
            {
                if (data[p] != 0xFF) { p++; continue; }
                while (p < data.Length && data[p] == 0xFF) p++;
                if (p >= data.Length) break;
                byte marker = data[p++];
                if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
                if (p + 2 > data.Length) break;
                int len = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p, 2));
                if (len < 2 || p + len > data.Length) break;
                if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                {
                    height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 3, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 5, 2));
                    return width > 0 && height > 0;
                }
                p += len;
            }
            return false;
        }
        // BMP: DIB header 起始 offset 14
        if (IsBmp(data))
        {
            int dib = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(14, 4));
            if (dib == 12 && data.Length >= 22)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(18, 2));
                height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(20, 2));
            }
            else if (data.Length >= 26)
            {
                width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(18, 4));
                height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(22, 4)));
            }
            return width > 0 && height > 0;
        }
        // GIF: offset 6..9
        if (IsGif(data))
        {
            width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6, 2));
            height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8, 2));
            return width > 0 && height > 0;
        }
        // WebP: RIFF....WEBP + VP8 / VP8L / VP8X
        if (ManagedWebpDecoder.IsWebP(data))
        {
            string chunk = System.Text.Encoding.ASCII.GetString(data, 12, 4);
            if (chunk == "VP8X" && data.Length >= 30)
            {
                width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
                height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
                return true;
            }
            if (chunk == "VP8L" && data.Length >= 25)
            {
                uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(21, 4));
                width = (int)(bits & 0x3FFF) + 1;
                height = (int)((bits >> 14) & 0x3FFF) + 1;
                return true;
            }
            if (chunk == "VP8 " && data.Length >= 30)
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(26, 2)) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(28, 2)) & 0x3FFF;
                return width > 0 && height > 0;
            }
        }
        return false;
    }

    /// <summary>
    /// 纯托管双线性重采样（RGBA8888）。替代 Skia <c>SKCanvas.DrawBitmap</c> + FilterQuality.High，
    /// 用于 ImageMask 尺寸不一致时把蒙版重采样到主图尺寸。零 Skia / 零平台 API。
    /// </summary>
    public static RasterBitmap Resample(RasterBitmap src, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(src);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (src.Width == width && src.Height == height) return src;
        var result = new RasterBitmap(width, height);
        double sx = (double)src.Width / width, sy = (double)src.Height / height;
        var sp = src.Pixels;
        var dp = result.Pixels;
        for (int y = 0; y < height; y++)
        {
            double fy = (y + 0.5) * sy - 0.5;
            int y0 = (int)Math.Floor(fy), y1 = y0 + 1;
            double wy = fy - y0;
            if (y0 < 0) { y0 = 0; wy = 0; }
            if (y1 >= src.Height) { y1 = src.Height - 1; wy = 0; }
            for (int x = 0; x < width; x++)
            {
                double fx = (x + 0.5) * sx - 0.5;
                int x0 = (int)Math.Floor(fx), x1 = x0 + 1;
                double wx = fx - x0;
                if (x0 < 0) { x0 = 0; wx = 0; }
                if (x1 >= src.Width) { x1 = src.Width - 1; wx = 0; }
                int k00 = (y0 * src.Width + x0) * 4, k01 = (y0 * src.Width + x1) * 4;
                int k10 = (y1 * src.Width + x0) * 4, k11 = (y1 * src.Width + x1) * 4;
                int k = (y * width + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    double top = sp[k00 + c] + (sp[k01 + c] - sp[k00 + c]) * wx;
                    double bot = sp[k10 + c] + (sp[k11 + c] - sp[k10 + c]) * wx;
                    dp[k + c] = (byte)Math.Clamp((int)Math.Round(top + (bot - top) * wy), 0, 255);
                }
            }
        }
        return result;
    }

    private static bool IsBmp(ReadOnlySpan<byte> d) => d.Length >= 2 && d[0] == (byte)'B' && d[1] == (byte)'M';
    private static bool IsGif(ReadOnlySpan<byte> d) => d.Length >= 6 &&
        (d[0] == (byte)'G' && d[1] == (byte)'I' && d[2] == (byte)'F');

    // ── BMP（24/32-bit，BITMAPINFOHEADER，未压缩） ──────────────────────
    private static RasterBitmap? DecodeBmp(byte[] d)
    {
        try
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(10, 4));
            int w = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(18, 4));
            int h = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(22, 4));
            int bpp = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(28, 2));
            int compression = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(30, 4));
            if (w <= 0 || h <= 0 || off <= 0 || off > d.Length || compression != 0) return null;
            if (bpp != 24 && bpp != 32) return null;
            bool bottomUp = h > 0;
            int height = Math.Abs(h);
            int stride = ((w * bpp + 31) / 32) * 4;
            if (off + (long)stride * height > d.Length) return null;
            var result = new RasterBitmap(w, height);
            for (int row = 0; row < height; row++)
            {
                int srcRow = bottomUp ? height - 1 - row : row;
                int p = off + srcRow * stride;
                for (int x = 0; x < w; x++)
                {
                    int q = p + x * (bpp / 8);
                    int k = (row * w + x) * 4;
                    result.Pixels[k] = d[q + 2];
                    result.Pixels[k + 1] = d[q + 1];
                    result.Pixels[k + 2] = d[q];
                    result.Pixels[k + 3] = bpp == 32 ? d[q + 3] : (byte)255;
                }
            }
            return result;
        }
        catch { return null; }
    }

    // ── GIF（首帧，LZW 解码，局部/全局调色板，透明色索引） ──────────────
    private static RasterBitmap? DecodeGif(byte[] d)
    {
        try
        {
            int p = 6;
            int w = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
            int h = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
            byte flags = d[p++]; p++; // bgColor
            p++; // aspect
            int globalBits = flags & 7;
            int globalSize = 1 << (globalBits + 1);
            byte[]? gct = null;
            if ((flags & 0x80) != 0)
            {
                gct = new byte[globalSize * 3];
                if (p + gct.Length > d.Length) return null;
                d.AsSpan(p, gct.Length).CopyTo(gct); p += gct.Length;
            }
            int transparent = -1;
            while (p < d.Length)
            {
                byte b = d[p++];
                if (b == 0x21) // extension
                {
                    byte label = d[p++];
                    if (label == 0xF9) // graphic control
                    try
                    {
                        int len = d[p++];
                        byte packed = d[p + 1];
                        if ((packed & 1) != 0)
                            transparent = d[p + 4];
                        p += len + 1;
                    }
                    catch { return null; }
                    continue;
                }
                if (b == 0x3B) break; // trailer
                if (b != 0x2C) return null; // image descriptor
                int left = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
                int top = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
                int iw = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
                int ih = BinaryPrimitives.ReadInt16LittleEndian(d.AsSpan(p, 2)); p += 2;
                byte lf = d[p++];
                byte[] palette = gct!;
                if ((lf & 0x80) != 0)
                {
                    int sz = 1 << ((lf & 7) + 1);
                    palette = new byte[sz * 3];
                    if (p + palette.Length > d.Length) return null;
                    d.AsSpan(p, palette.Length).CopyTo(palette); p += palette.Length;
                }
                if (palette is null) return null;
                if ((lf & 0x40) != 0) p++; // interlaced — 首帧按普通处理
                int minCodeSize = d[p++];
                int dataLen = d[p++];
                using var lzw = new MemoryStream();
                while (dataLen > 0)
                {
                    if (p + dataLen > d.Length) return null;
                    lzw.Write(d, p, dataLen); p += dataLen;
                    dataLen = d[p++];
                }
                var indices = GifLzw.Decode(lzw.ToArray(), minCodeSize, iw * ih);
                if (indices is null || indices.Length < iw * ih) return null;
                var result = new RasterBitmap(w, h);
                for (int y = 0; y < ih && top + y < h; y++)
                    for (int x = 0; x < iw && left + x < w; x++)
                    {
                        int idx = indices[y * iw + x];
                        int k = ((top + y) * w + (left + x)) * 4;
                        if (idx == transparent || idx * 3 + 2 >= palette.Length) continue;
                        result.Pixels[k] = palette[idx * 3];
                        result.Pixels[k + 1] = palette[idx * 3 + 1];
                        result.Pixels[k + 2] = palette[idx * 3 + 2];
                        result.Pixels[k + 3] = 255;
                    }
                return result;
                }
            return null;
            }
            catch { return null; }
        }


    private static class GifLzw
    {
        public static int[]? Decode(byte[] data, int minCodeSize, int expected)
        {
            if (minCodeSize < 2 || minCodeSize > 8) return null;
            int clear = 1 << minCodeSize, end = clear + 1;
            int codeSize = minCodeSize + 1, next = end + 1;
            var dict = new System.Collections.Generic.List<int[]>();
            for (int i = 0; i < clear; i++) dict.Add(new[] { i });
            dict.Add(Array.Empty<int>()); dict.Add(Array.Empty<int>());
            var result = new System.Collections.Generic.List<int>(expected);
            int bitPos = 0, oldCode = -1;
            int[]? prefix = null;
            while (bitPos + codeSize <= data.Length * 8)
            {
                int code = 0;
                for (int i = 0; i < codeSize; i++)
                {
                    int byteIdx = bitPos >> 3;
                    code |= ((data[byteIdx] >> (bitPos & 7)) & 1) << i;
                    bitPos++;
                }
                if (code == clear)
                {
                    dict.Clear();
                    for (int i = 0; i < clear; i++) dict.Add(new[] { i });
                    dict.Add(Array.Empty<int>()); dict.Add(Array.Empty<int>());
                    codeSize = minCodeSize + 1; next = end + 1; oldCode = -1; prefix = null;
                    continue;
                }
                if (code == end) break;
                int[] entry;
                if (code < dict.Count) entry = dict[code];
                else if (code == next && prefix is not null)
                {
                    entry = new int[prefix.Length + 1];
                    prefix.CopyTo(entry, 0);
                    entry[^1] = prefix[0];
                }
                else return null;
                result.AddRange(entry);
                if (oldCode >= 0 && next < 4096)
                {
                    var combined = new int[dict[oldCode].Length + 1];
                    dict[oldCode].CopyTo(combined, 0);
                    combined[^1] = entry[0];
                    dict.Add(combined); next++;
                    if (next == (1 << codeSize) && codeSize < 12) codeSize++;
                }
                oldCode = code; prefix = entry;
            }
            return result.ToArray();
        }
    }
}
