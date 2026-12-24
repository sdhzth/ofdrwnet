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
