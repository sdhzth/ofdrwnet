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

    /// <summary>
    /// DRI 重启间隔（基线 SOF0 + RSTn）：T.81 要求重启边界重置 DC 预测器。
    /// 本样本 4 个 MCU、DRI=1、每块 DC 差分值 8；若重启处不重置 Pred，4 块 DC 会
    /// 累加成 8/16/24/32 导致块间亮度漂移（真实样本 Apple 报告首页 76 次重启后
    /// Cb/Cr 饱和成荧光绿）。正确解码时 4 块内容完全相同。
    /// </summary>
    [Fact]
    public void Decode_BaselineWithRestartInterval_ResetsDcPredictorAndResyncsBitstream()
    {
        var jpeg = BuildDriBaselineJpeg();
        var bmp = ManagedJpegDecoder.Decode(jpeg);
        Assert.Equal(32, bmp.Width);
        Assert.Equal(8, bmp.Height);
        int r0 = bmp.Pixels[0], g0 = bmp.Pixels[1], b0 = bmp.Pixels[2];
        Assert.Equal(255, bmp.Pixels[3]);
        Assert.True(r0 > 128, $"DC=8 解码后应亮于 128，实际 {r0}");
        for (int y = 0; y < bmp.Height; y++)
        for (int x = 0; x < bmp.Width; x++)
        {
            int k = (y * bmp.Width + x) * 4;
            Assert.True(bmp.Pixels[k] == r0 && bmp.Pixels[k + 1] == g0 && bmp.Pixels[k + 2] == b0,
                $"像素({x},{y})=({bmp.Pixels[k]},{bmp.Pixels[k + 1]},{bmp.Pixels[k + 2]}) 与首块 ({r0},{g0},{b0}) 不一致，疑似重启后 DC 预测器未重置");
        }
    }

    /// <summary>构造 32×8 灰度基线 JPEG：4 个 8×8 MCU，DRI=1，MCU 间插 RST0..RST2。</summary>
    private static byte[] BuildDriBaselineJpeg()
    {
        var ms = new MemoryStream();
        void Marker(byte m, params byte[] payload)
        {
            ms.WriteByte(0xFF); ms.WriteByte(m);
            ms.WriteByte((byte)((payload.Length + 2) >> 8));
            ms.WriteByte((byte)(payload.Length + 2));
            ms.Write(payload, 0, payload.Length);
        }

        ms.WriteByte(0xFF); ms.WriteByte(0xD8); // SOI

        // DQT：表 0，64 项全 1
        var dqt = new byte[65];
        for (int i = 1; i < 65; i++) dqt[i] = 1;
        Marker(0xDB, dqt);

        // SOF0：8 位、高 8、宽 32、1 分量(1x1 采样、量化表 0)
        Marker(0xC0, new byte[] { 8, 0, 8, 0, 32, 1, 1, 0x11, 0 });

        // DHT(DC,0)：标准亮度 DC 表，符号 4 码字 "101"
        var dhtDc = new byte[1 + 16 + 12];
        dhtDc[0] = 0x00;
        new byte[] { 0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0 }.CopyTo(dhtDc, 1);
        for (int i = 0; i < 12; i++) dhtDc[17 + i] = (byte)i;
        Marker(0xC4, dhtDc);

        // DHT(AC,0)：极简表，仅 EOB(0x00) 码字 "00"
        var dhtAc = new byte[1 + 16 + 1];
        dhtAc[0] = 0x10;
        dhtAc[2] = 1; // BITS[2]=1
        dhtAc[17] = 0x00;
        Marker(0xC4, dhtAc);

        // DRI = 1
        Marker(0xDD, new byte[] { 0, 1 });

        // SOS：1 分量，Td=0/Ta=0，Ss=0 Se=63 AhAl=0
        Marker(0xDA, new byte[] { 1, 1, 0x00, 0, 63, 0 });

        // 每块：DC 符号 4 "101" + 值 8 "1000" + AC EOB "00" = 9 位，补 7 个 1 对齐
        // → "1011000001111111" = 0xB0 0x7F
        byte[] block = { 0xB0, 0x7F };
        for (int mcu = 0; mcu < 4; mcu++)
        {
            ms.Write(block, 0, 2);
            if (mcu < 3) { ms.WriteByte(0xFF); ms.WriteByte((byte)(0xD0 + mcu)); }
        }
        ms.WriteByte(0xFF); ms.WriteByte(0xD9); // EOI
        return ms.ToArray();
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
