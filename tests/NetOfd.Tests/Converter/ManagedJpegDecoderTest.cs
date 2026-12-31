using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P2-A：纯 BCL JPEG 解码器。用 Skia 编码/解码作参照，仅测试侧依赖 Skia。</summary>
public class ManagedJpegDecoderTest
{
    private static byte[] MakeJpeg(int w, int h, bool gray)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            byte r = (byte)(x * 16 % 256), g = (byte)(y * 16 % 256), b = (byte)((x + y) * 8 % 256);
            if (gray) r = g = b = (byte)((x * 8 + y * 4) % 256);
            bmp.SetPixel(x, y, new SKColor(r, g, b, 255));
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
    }

    [Fact]
    public void IsJpeg_AndDecode_BaselineRgb_MatchesSkiaClosely()
    {
        var jpeg = MakeJpeg(32, 24, gray: false);
        Assert.True(ManagedJpegDecoder.IsJpeg(jpeg));
        var managed = ManagedJpegDecoder.Decode(jpeg);
        using var sk = SKBitmap.Decode(jpeg);
        Assert.NotNull(sk);
        Assert.Equal(sk!.Width, managed.Width);
        Assert.Equal(sk.Height, managed.Height);
        var (mean, max) = Diff(sk, managed);
        Assert.True(mean < 12, $"平均通道差 {mean:F2} 应 <12");
        Assert.True(max < 100, $"最大通道差 {max} 应 <100");
    }

    [Fact]
    public void Decode_Grayscale_MatchesSkiaClosely()
    {
        var jpeg = MakeJpeg(24, 24, gray: true);
        var managed = ManagedJpegDecoder.Decode(jpeg);
        using var sk = SKBitmap.Decode(jpeg);
        Assert.Equal(sk!.Width, managed.Width);
        var (mean, _) = Diff(sk, managed);
        Assert.True(mean < 12, $"灰度平均通道差 {mean:F2} 应 <12");
    }

    [Fact]
    public void Decode_InvalidData_Throws()
    {
        Assert.Throws<InvalidDataException>(() => ManagedJpegDecoder.Decode(new byte[] { 1, 2, 3 }));
    }

    /// <summary>SOF2 10 次扫描：DC/AC 首扫描 + 逐次逼近 + 细化，交错与非交错混合。</summary>
    [Fact]
    public void Decode_Progressive_MultiScanWithRefinement()
    {
        var jpeg = File.ReadAllBytes(Path.Combine("Resources", "progressive_multiscan.jpg"));
        var bmp = ManagedJpegDecoder.Decode(jpeg);
        Assert.Equal(280, bmp.Width);
        Assert.Equal(155, bmp.Height);
        Assert.Equal(280 * 155 * 4, bmp.Pixels.Length);
        Assert.Equal(255, bmp.Pixels[3]);
        // 非纯色/非全灰：确认 AC 系数与色度分量实际参与了解码
        int distinct = 0;
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
            if (bmp.Pixels[i] != bmp.Pixels[i + 1] || bmp.Pixels[i + 1] != bmp.Pixels[i + 2]) distinct++;
        Assert.True(distinct > 100, $"彩色像素仅 {distinct} 个，疑似色度 AC 解码失败");
    }

    /// <summary>SOF2 2 次扫描：DC 首扫描 Al=1 + 非交错 AC 首扫描 Al=2。</summary>
    [Fact]
    public void Decode_Progressive_DcFirstAndAcFirst()
    {
        var jpeg = File.ReadAllBytes(Path.Combine("Resources", "progressive_dc_ac.jpg"));
        var bmp = ManagedJpegDecoder.Decode(jpeg);
        Assert.Equal(280, bmp.Width);
        Assert.Equal(155, bmp.Height);
        long sum = 0;
        for (int i = 0; i < bmp.Pixels.Length; i += 4) sum += bmp.Pixels[i] + bmp.Pixels[i + 1] + bmp.Pixels[i + 2];
        Assert.True(sum > 0);
    }

    /// <summary>DQT 16 位精度（PQ=1）与等价 8 位量化表应逐像素一致。</summary>
    [Fact]
    public void Decode_Progressive_16BitDqt_Matches8Bit()
    {
        var jpeg = File.ReadAllBytes(Path.Combine("Resources", "progressive_dc_ac.jpg"));
        var upgraded = UpgradeDqtTo16Bit(jpeg);
        var a = ManagedJpegDecoder.Decode(jpeg);
        var b = ManagedJpegDecoder.Decode(upgraded);
        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Height, b.Height);
        Assert.True(a.Pixels.AsSpan().SequenceEqual(b.Pixels), "16 位量化表解码结果与 8 位不一致");
    }

    private static byte[] UpgradeDqtTo16Bit(byte[] jpeg)
    {
        using var ms = new MemoryStream();
        ms.Write(jpeg, 0, 2); // SOI
        int i = 2;
        while (i + 4 <= jpeg.Length)
        {
            if (jpeg[i] != 0xFF) { ms.WriteByte(jpeg[i++]); continue; }
            while (i < jpeg.Length && jpeg[i] == 0xFF) i++;
            byte marker = jpeg[i++];
            ms.WriteByte(0xFF); ms.WriteByte(marker);
            if (marker == 0xD9) { ms.Write(jpeg, i, jpeg.Length - i); break; }
            int len = (jpeg[i] << 8) | jpeg[i + 1];
            int segEnd = i + len;
            if (marker == 0xDA) { ms.Write(jpeg, i, jpeg.Length - i); break; } // SOS + 熵编码数据
            if (marker == 0xDB)
            {
                var body = new List<byte>();
                int p = i + 2;
                while (p < segEnd)
                {
                    int pq = jpeg[p] >> 4, tq = jpeg[p] & 15; p++;
                    body.Add((byte)(0x10 | tq));
                    for (int k = 0; k < 64; k++)
                    {
                        int q = pq == 0 ? jpeg[p + k] : ((jpeg[p + k * 2] << 8) | jpeg[p + k * 2 + 1]);
                        body.Add((byte)(q >> 8)); body.Add((byte)(q & 255));
                    }
                    p += pq == 0 ? 64 : 128;
                }
                int newLen = body.Count + 2;
                ms.WriteByte((byte)(newLen >> 8)); ms.WriteByte((byte)newLen);
                ms.Write(body.ToArray(), 0, body.Count);
            }
            else ms.Write(jpeg, i, len);
            i = segEnd;
        }
        return ms.ToArray();
    }

    private static (double Mean, int Max) DiffScaledVsBox(RasterBitmap full, RasterBitmap scaled, int f)
    {
        long sum = 0; int max = 0, n = 0;
        for (int y = 0; y < scaled.Height; y++)
        for (int x = 0; x < scaled.Width; x++)
        {
            for (int c = 0; c < 3; c++)
            {
                int s = 0, cnt = 0;
                for (int dy = 0; dy < f; dy++)
                for (int dx = 0; dx < f; dx++)
                {
                    int fx = x * f + dx, fy = y * f + dy;
                    if (fx >= full.Width || fy >= full.Height) continue;
                    s += full.Pixels[(fy * full.Width + fx) * 4 + c]; cnt++;
                }
                int avg = s / cnt;
                int v = scaled.Pixels[(y * scaled.Width + x) * 4 + c];
                int d = Math.Abs(v - avg);
                sum += d; n++;
                if (d > max) max = d;
            }
        }
        return ((double)sum / n, max);
    }

    [Fact]
    public void SelectScale_PicksLargestFactorWithinOnePointFortyThreeUpsample()
    {
        // 严格不缩水：源 1000×800 目标 500×400 → f=2
        Assert.Equal(2, ManagedJpegDecoder.SelectScale(1000, 800, 500, 400));
        // 允许最多 1.43× 上采样：目标 300×200 → f=4 (250×200)
        Assert.Equal(4, ManagedJpegDecoder.SelectScale(1000, 800, 300, 200));
        // 极小目标 → f=8
        Assert.Equal(8, ManagedJpegDecoder.SelectScale(800, 600, 100, 100));
        // 目标不小于源 → 全尺寸
        Assert.Equal(1, ManagedJpegDecoder.SelectScale(100, 100, 500, 500));
        // 非法目标 → 全尺寸
        Assert.Equal(1, ManagedJpegDecoder.SelectScale(100, 100, 0, 0));
    }

    /// <summary>平滑渐变图（避免彩条周期跳变引发 4:2:0 色度最近邻上采样与均值滤波的固有差）。</summary>
    private static byte[] MakeSmoothJpeg(int w, int h)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            byte r = (byte)(40 + x * 170 / w), g = (byte)(50 + y * 160 / h), b = (byte)(60 + (x + y) * 120 / (w + h));
            bmp.SetPixel(x, y, new SKColor(r, g, b, 255));
        }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 95).ToArray();
    }

    [Fact]
    public void Decode_Scaled_BaselineRgb_MatchesBoxDownsampleOfFullDecode()
    {
        var jpeg = MakeSmoothJpeg(96, 64);
        var full = ManagedJpegDecoder.Decode(jpeg);
        int f = ManagedJpegDecoder.SelectScale(full.Width, full.Height, 48, 32);
        Assert.Equal(2, f);
        var scaled = ManagedJpegDecoder.Decode(jpeg, 48, 32);
        Assert.Equal(full.Width / f, scaled.Width);
        Assert.Equal(full.Height / f, scaled.Height);
        var (mean, max) = DiffScaledVsBox(full, scaled, f);
        Assert.True(mean < 3, $"缩放解码与盒式降采样平均差 {mean:F2} 应 <3");
        Assert.True(max < 16, $"缩放解码与盒式降采样最大差 {max} 应 <16");
    }

    [Fact]
    public void Decode_Scaled_Grayscale_MatchesBoxDownsampleOfFullDecode()
    {
        var jpeg = MakeJpeg(48, 48, gray: true);
        var full = ManagedJpegDecoder.Decode(jpeg);
        var scaled = ManagedJpegDecoder.Decode(jpeg, 24, 24);
        Assert.Equal(24, scaled.Width);
        Assert.Equal(24, scaled.Height);
        var (mean, max) = DiffScaledVsBox(full, scaled, 2);
        Assert.True(mean < 2, $"灰度缩放解码平均差 {mean:F2} 应 <2");
        Assert.True(max < 16, $"灰度缩放解码最大差 {max}");
    }

    [Fact]
    public void Decode_Scaled_Progressive_MatchesBoxDownsampleOfFullDecode()
    {
        var jpeg = File.ReadAllBytes(Path.Combine("Resources", "progressive_multiscan.jpg"));
        var full = ManagedJpegDecoder.Decode(jpeg);
        var scaled = ManagedJpegDecoder.Decode(jpeg, 140, 78);
        Assert.Equal(140, scaled.Width);
        Assert.Equal(78, scaled.Height);
        var (mean, _) = DiffScaledVsBox(full, scaled, 2);
        Assert.True(mean < 2, $"渐进式缩放解码平均差 {mean:F2} 应 <2");
    }

    [Fact]
    public void Decode_FullSize_OverloadWithLargeTarget_MatchesDefaultDecodeBitwise()
    {
        var jpeg = MakeJpeg(64, 48, gray: false);
        var a = ManagedJpegDecoder.Decode(jpeg);
        var b = ManagedJpegDecoder.Decode(jpeg, 1000, 1000); // 目标大于源 → f=1
        Assert.Equal(a.Width, b.Width);
        Assert.Equal(a.Height, b.Height);
        Assert.True(a.Pixels.AsSpan().SequenceEqual(b.Pixels), "f=1 路径必须与默认全尺寸解码逐位一致");
    }

    private static (double Mean, int Max) Diff(SKBitmap sk, RasterBitmap mg)
    {
        long sum = 0; int max = 0, n = 0;
        for (int y = 0; y < sk.Height; y++)
        for (int x = 0; x < sk.Width; x++)
        {
            var c = sk.GetPixel(x, y);
            int k = (y * sk.Width + x) * 4;
            sum += Math.Abs(c.Red - mg.Pixels[k]); n++;
            sum += Math.Abs(c.Green - mg.Pixels[k + 1]); n++;
            sum += Math.Abs(c.Blue - mg.Pixels[k + 2]); n++;
            max = Math.Max(max, Math.Abs(c.Red - mg.Pixels[k]));
            max = Math.Max(max, Math.Abs(c.Green - mg.Pixels[k + 1]));
            max = Math.Max(max, Math.Abs(c.Blue - mg.Pixels[k + 2]));
        }
        return ((double)sum / n, max);
    }
}
