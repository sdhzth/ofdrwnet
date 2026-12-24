using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NetOfd.Layout.Edit;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Edit;

/// <summary>OFD 写出压缩选项测试（对齐 ofdgo CompressionOptions）。</summary>
public class CompressionOptionsTest
{
    private static byte[] MakeNoisyJpeg(int w = 800, int h = 600, int quality = 90)
    {
        using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var rnd = new Random(42);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data!.ToArray();
    }

    private static Dictionary<string, byte[]> MapWith(byte[] image) => new()
    {
        ["OFD.xml"] = System.Text.Encoding.UTF8.GetBytes("<ofd:OFD xmlns:ofd=\"http://www.ofdspec.org/2016\"/>"),
        ["Doc_0/Res/pic1.jpg"] = image,
    };

    private static byte[] ZipEntry(byte[] zipBytes, string key)
    {
        using var ms = new MemoryStream(zipBytes);
        using var za = new ZipArchive(ms, ZipArchiveMode.Read);
        using var s = za.GetEntry(key)!.Open();
        using var buf = new MemoryStream();
        s.CopyTo(buf);
        return buf.ToArray();
    }

    [Fact]
    public void Defaults_MatchOfdgoLevels()
    {
        var light = new CompressionOptions();
        Assert.Equal(85, light.Quality);
        Assert.Equal(0, light.MaxDpi);
        Assert.Equal(OfdCompressionMode.Unchanged, light.Mode);

        var medium = new CompressionOptions { Level = CompressionPreset.Medium };
        Assert.Equal(60, medium.Quality);
        Assert.Equal(150, medium.MaxDpi);

        var strong = new CompressionOptions { Level = CompressionPreset.Strong };
        Assert.Equal(40, strong.Quality);
        Assert.Equal(96, strong.MaxDpi);

        Assert.Equal(70, new CompressionOptions { Level = CompressionPreset.Strong, Quality = 70 }.Quality);
        Assert.Equal(200, new CompressionOptions { MaxDpi = 200 }.MaxDpi);
    }

    [Fact]
    public void P1L_LossyCompression_ShouldSkipSignatureProtectedImage()
    {
        var image = MakeNoisyJpeg();
        var sigXml = System.Text.Encoding.UTF8.GetBytes(
            "<ofd:Signatures xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:Signature>" +
            "<ofd:References><ofd:Reference FileRef=\"Res/pic1.jpg\" CheckValue=\"x\"/>" +
            "</ofd:References></ofd:Signature></ofd:Signatures>");
        var map = MapWith(image);
        map["Doc_0/Signatures.xml"] = sigXml;

        var lossy = new CompressionOptions { Mode = OfdCompressionMode.Lossy, Quality = 20 };
        var bytes = ZipMapIO.WriteZipToBytes(map, lossy);
        // 受签名保护的图片必须原样，否则签名 References 摘要失配
        Assert.Equal(image, ZipEntry(bytes, "Doc_0/Res/pic1.jpg"));

        // 对照组：无签名描述时，同一图片在有损模式下确实被重编码（字节应变化/变小）
        var unsigned = ZipMapIO.WriteZipToBytes(MapWith(image), lossy);
        Assert.NotEqual(image, ZipEntry(unsigned, "Doc_0/Res/pic1.jpg"));
    }

    [Fact]
    public void Unchanged_LeavesBytesExactly()
    {
        var image = MakeNoisyJpeg();
        var map = MapWith(image);
        var bytes = ZipMapIO.WriteZipToBytes(map, CompressionOptions.Unchanged);
        Assert.Equal(image, ZipEntry(bytes, "Doc_0/Res/pic1.jpg"));
        // 与不传选项完全一致
        Assert.Equal(ZipMapIO.WriteZipToBytes(map), bytes);
    }

    [Fact]
    public void Lossy_JpegQuality_ReducesSize()
    {
        var image = MakeNoisyJpeg();
        var map = MapWith(image);
        var bytes = ZipMapIO.WriteZipToBytes(map, new CompressionOptions
        {
            Mode = OfdCompressionMode.Lossy, Level = CompressionPreset.Strong,
        });
        var outImage = ZipEntry(bytes, "Doc_0/Res/pic1.jpg");
        Assert.NotEqual(image, outImage);
        Assert.True(outImage.Length < image.Length, $"lossy {outImage.Length} >= original {image.Length}");
        using var dec = SKBitmap.Decode(outImage);
        Assert.NotNull(dec);
        Assert.Equal(800, dec!.Width);
        Assert.Equal(600, dec.Height);
    }

    [Fact]
    public void Lossy_MaxDpi_DownscalesPixels()
    {
        var image = MakeNoisyJpeg();
        var map = MapWith(image);
        // MaxDpi=48 → scale=0.5 → 400x300
        var bytes = ZipMapIO.WriteZipToBytes(map, new CompressionOptions
        {
            Mode = OfdCompressionMode.Lossy, MaxDpi = 48,
        });
        using var dec = SKBitmap.Decode(ZipEntry(bytes, "Doc_0/Res/pic1.jpg"));
        Assert.NotNull(dec);
        Assert.Equal(400, dec!.Width);
        Assert.Equal(300, dec.Height);
    }

    [Fact]
    public void Lossless_KeepsImageBytesExactly()
    {
        // 无损语义 = 不引入任何额外损失：图片字节原样，仅 ZIP 级别提升
        var image = MakeNoisyJpeg();
        var map = MapWith(image);
        var lossless = new CompressionOptions { Mode = OfdCompressionMode.Lossless };
        var bytes = ZipMapIO.WriteZipToBytes(map, lossless);
        Assert.Equal(image, ZipEntry(bytes, "Doc_0/Res/pic1.jpg"));
        Assert.Equal(ZipMapIO.WriteZipToBytes(map), bytes); // 默认 ZipLevel=Optimal 时与 Unchanged 字节一致
    }
}
