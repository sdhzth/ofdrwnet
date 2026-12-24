using System.Buffers.Binary;
using System.IO.Compression;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 PNG 解码器（无 SkiaSharp / 无 System.Drawing）：解析 IHDR/PLTE/tRNS/IDAT/IEND，
/// 逐扫描线反滤波（None/Sub/Up/Average/Paeth），输出 RGBA8888 <see cref="RasterBitmap"/>。
/// <para>支持 8-bit 灰度/RGB/RGBA/调色板，支持 Adam7 隔行（通过逐 pass 反滤波后合成）。</para>
/// </summary>
public static class ManagedPngDecoder
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    /// <summary>判断数据是否为 PNG。</summary>
    public static bool IsPng(ReadOnlySpan<byte> data)
        => data.Length >= 8 && data[..8].SequenceEqual(Signature);

    public static RasterBitmap? Decode(byte[] data)
    {
        if (data is null || data.Length < 33 || !IsPng(data)) return null;
        int pos = 8;
        int width = 0, height = 0, bitDepth = 0, colorType = 0, interlace = 0;
        byte[]? palette = null, trns = null;
        using var idat = new MemoryStream();
        while (pos + 12 <= data.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > data.Length) break;
            var type = data.AsSpan(pos + 4, 4);
            var chunk = data.AsSpan(pos + 8, len);
            if (type.SequenceEqual("IHDR"u8))
            {
                if (len < 13) return null;
                width = BinaryPrimitives.ReadInt32BigEndian(chunk[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(chunk.Slice(4, 4));
                bitDepth = chunk[8]; colorType = chunk[9];
                interlace = chunk[12];
            }
            else if (type.SequenceEqual("PLTE"u8)) palette = chunk.ToArray();
            else if (type.SequenceEqual("tRNS"u8)) trns = chunk.ToArray();
            else if (type.SequenceEqual("IDAT"u8)) idat.Write(chunk);
            else if (type.SequenceEqual("IEND"u8)) break;
            pos += 12 + len;
        }
        if (width <= 0 || height <= 0 || idat.Length == 0) return null;
        if (bitDepth != 8) return null; // 本实现支持 8bit；其他位深可后续扩展
        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => -1 };
        if (channels < 0) return null;

        byte[] raw;
        idat.Position = 0; // 累积 IDAT 后 Position 在末尾，必须归零再解压
        try
        {
            using var z = new ZLibStream(idat, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            z.CopyTo(ms);
            raw = ms.ToArray();
        }
        catch { return null; }

        if (interlace == 0)
        {
            int stride = width * channels;
            if (raw.Length < (stride + 1) * height) return null;
            var outPx = new byte[width * height * 4];
            var prev = new byte[stride];
            int off = 0;
            for (int y = 0; y < height; y++)
            {
                int filter = raw[off++];
                var cur = new byte[stride];
                Buffer.BlockCopy(raw, off, cur, 0, stride); off += stride;
                Unfilter(cur, prev, filter, stride, channels);
                for (int x = 0; x < width; x++)
                    WritePixel(outPx, x, y, width, height, cur, x * channels, colorType, palette, trns);
                Buffer.BlockCopy(cur, 0, prev, 0, stride);
            }
            return new RasterBitmap(width, height, outPx);
        }
        // Adam7 隔行：逐 pass 解码后写回整幅
        var output = new byte[width * height * 4];
        int[][] xStart = { new[]{0}, new[]{4}, new[]{0,2}, new[]{0,4,2,6}, new[]{0,2,1}, new[]{0,4,2,6,1,3,5}, new[]{0} };
        int[][] yStart = { new[]{0}, new[]{0}, new[]{4}, new[]{0,0,4,4}, new[]{0,2,0,2}, new[]{0,0,4,4,2,2,6,6}, new[]{0} };
        int[][] xStep = { new[]{8}, new[]{8}, new[]{4}, new[]{4,4,4,4}, new[]{2,2,2}, new[]{2,2,2,2,2,2,2}, new[]{1} };
        int[][] yStep = { new[]{8}, new[]{8}, new[]{8}, new[]{4,4,4,4}, new[]{4,4,4}, new[]{2,2,2,2,2,2,2}, new[]{2} };
        int rp = 0;
        for (int pass = 0; pass < 7; pass++)
        {
            int pw = 0, ph = 0;
            for (int i = 0; i < xStart[pass].Length; i++)
            {
                pw += Math.Max(0, (width - xStart[pass][i] + xStep[pass][i] - 1) / xStep[pass][i]);
                ph += Math.Max(0, (height - yStart[pass][i] + yStep[pass][i] - 1) / yStep[pass][i]);
            }
            if (pw <= 0 || ph <= 0) continue;
            int stride = pw * channels;
            if (rp + (stride + 1) * ph > raw.Length) return null;
            var prev = new byte[stride];
            for (int py = 0; py < ph; py++)
            {
                int filter = raw[rp++];
                var cur = new byte[stride];
                Buffer.BlockCopy(raw, rp, cur, 0, stride); rp += stride;
                Unfilter(cur, prev, filter, stride, channels);
                // 展开到全局坐标（按 pass 内的行/列序号）
                int gy = 0, idx = 0;
                for (int i = 0; i < xStart[pass].Length; i++)
                {
                    int cnt = Math.Max(0, (width - xStart[pass][i] + xStep[pass][i] - 1) / xStep[pass][i]);
                    for (int k = 0; k < cnt; k++)
                    {
                        int x = xStart[pass][i] + k * xStep[pass][i];
                        // 计算该像素在当前 pass 行内的序号
                        int seq = 0, sx = 0;
                        for (int j = 0; j < xStart[pass].Length; j++)
                        {
                            int cj = Math.Max(0, (width - xStart[pass][j] + xStep[pass][j] - 1) / xStep[pass][j]);
                            if (j == i) { seq += k; break; }
                            seq += cj;
                        }
                        sx = seq;
                        var yy = MapPassRow(yStart[pass], yStep[pass], height, gy++);
                        if (yy >= 0 && yy < height) WritePixel(output, x, yy, width, height, cur, sx * channels, colorType, palette, trns);
                    }
                    idx += cnt;
                }
                Buffer.BlockCopy(cur, 0, prev, 0, stride);
            }
        }
        return new RasterBitmap(width, height, output);
    }

    private static int MapPassRow(int[] starts, int[] steps, int height, int seq)
    {
        int left = seq;
        for (int i = 0; i < starts.Length; i++)
        {
            int cnt = Math.Max(0, (height - starts[i] + steps[i] - 1) / steps[i]);
            if (left < cnt) return starts[i] + left * steps[i];
            left -= cnt;
        }
        return -1;
    }

    private static void Unfilter(byte[] cur, byte[] prev, int filter, int stride, int bpp)
    {
        switch (filter)
        {
            case 0: return;
            case 1:
                for (int i = bpp; i < stride; i++) cur[i] = (byte)(cur[i] + cur[i - bpp]);
                return;
            case 2:
                for (int i = 0; i < stride; i++) cur[i] = (byte)(cur[i] + prev[i]);
                return;
            case 3:
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0;
                    cur[i] = (byte)(cur[i] + ((a + prev[i]) >> 1));
                }
                return;
            case 4:
                for (int i = 0; i < stride; i++)
                {
                    int a = i >= bpp ? cur[i - bpp] : 0;
                    int b = prev[i];
                    int c = i >= bpp ? prev[i - bpp] : 0;
                    int p = a + b - c;
                    int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                    int pr = pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
                    cur[i] = (byte)(cur[i] + pr);
                }
                return;
            default: throw new InvalidDataException($"未知 PNG 滤波器 {filter}");
        }
    }

    private static void WritePixel(byte[] dst, int x, int y, int width, int height, byte[] src, int off,
        int colorType, byte[]? palette, byte[]? trns)
    {
        int k = (y * width + x) * 4;
        switch (colorType)
        {
            case 0: // 灰度
                byte g = src[off];
                dst[k] = dst[k + 1] = dst[k + 2] = g;
                dst[k + 3] = trns is not null && trns.Length >= 2 && trns[0] == 0 && trns[1] == g ? (byte)0 : (byte)255;
                break;
            case 2: // RGB
                dst[k] = src[off]; dst[k + 1] = src[off + 1]; dst[k + 2] = src[off + 2];
                dst[k + 3] = trns is not null && trns.Length >= 6 && src[off] == trns[0] && src[off + 1] == trns[2] && src[off + 2] == trns[4] ? (byte)0 : (byte)255;
                break;
            case 3: // 调色板
                int idx = src[off];
                if (palette is not null && idx * 3 + 2 < palette.Length)
                {
                    dst[k] = palette[idx * 3]; dst[k + 1] = palette[idx * 3 + 1]; dst[k + 2] = palette[idx * 3 + 2];
                    dst[k + 3] = trns is not null && idx < trns.Length ? trns[idx] : (byte)255;
                }
                else dst[k] = dst[k + 1] = dst[k + 2] = dst[k + 3] = 0;
                break;
            case 4: // 灰度+alpha
                dst[k] = dst[k + 1] = dst[k + 2] = src[off];
                dst[k + 3] = src[off + 1];
                break;
            case 6: // RGBA
                dst[k] = src[off]; dst[k + 1] = src[off + 1]; dst[k + 2] = src[off + 2]; dst[k + 3] = src[off + 3];
                break;
        }
    }
}
