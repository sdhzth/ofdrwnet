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
