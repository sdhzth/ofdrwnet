using System.Security.Cryptography;
using NetOfd.Converter;
using NetOfd.Graphics2D;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 导出器图像并行预编码优化：
/// 导出前多核并行 decode + 照片判定 + JPEG 编码，渲染时按原图 hash 命中缓存。
/// 核心保证：并行模式与串行模式输出字节完全一致（内容寻址 + 相同编码参数）。
/// </summary>
public class ParallelImagePreencodeTest
{
    private static string BuildMultiImageOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_parallel_img_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "multi.ofd");
        if (File.Exists(path)) return path;

        using var doc = new OFDGraphicsDocument(path);
        using (var g = doc.NewPage(210, 297))
        {
            // 多张照片类 PNG（颜色丰富、无透明）→ 走 JPEG 编码路径
            for (int i = 0; i < 6; i++)
            {
                byte[] photo = PhotoPng(120 + i * 7, 90 + i * 5, seed: i);
                g.DrawImage(doc.AddImage(photo, "PNG"), 10 + (i % 3) * 65, 10 + (i / 3) * 100, 60, 45);
            }
            // 一张扁平小图 → 走 RGBA+Flate 路径（预编码缓存不覆盖，须回退原路径）
            using var flat = new SKBitmap(40, 30);
            using (var fc = new SKCanvas(flat)) fc.Clear(new SKColor(30, 200, 90));
            using var data = SKImage.FromBitmap(flat).Encode(SKEncodedImageFormat.Png, 100);
            g.DrawImage(doc.AddImage(data.ToArray(), "PNG"), 140, 120, 40, 30);
            doc.NewId();
            doc.NewId();
        }
        return path;
    }

    private static byte[] Export(string ofd, bool parallel)
    {
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(ofd);
        exporter.Options.PdfParallelImagePreencode = parallel;
        exporter.Export(ms);
        return ms.ToArray();
    }

    [Fact]
    public void ParallelAndSerial_ProduceIdenticalPdf()
    {
        var ofd = BuildMultiImageOfd();
        byte[] serial = Export(ofd, false);
        byte[] parallel = Export(ofd, true);
        Assert.Equal(serial.Length, parallel.Length);
        Assert.Equal(serial, parallel);
    }

    [Fact]
    public void ParallelMode_OutputIsValidPdf()
    {
        var ofd = BuildMultiImageOfd();
        byte[] pdf = Export(ofd, true);
        string raw = System.Text.Encoding.ASCII.GetString(pdf);
        Assert.StartsWith("%PDF-1.", raw);
        Assert.Contains("/Type /Page", raw);
        // 照片 PNG 应转为 DCTDecode（JPEG），扁平 PNG 保持 FlateDecode
        Assert.Contains("/DCTDecode", raw);
        Assert.Contains("/FlateDecode", raw);
    }

    [Fact]
    public void DisableSwitch_FallsBackToSerial_AndStillValid()
    {
        var ofd = BuildMultiImageOfd();
        byte[] pdf = Export(ofd, false);
        Assert.StartsWith("%PDF-1.", System.Text.Encoding.ASCII.GetString(pdf));
        Assert.True(pdf.Length > 1000);
    }

    private static byte[] PhotoPng(int w, int h, int seed)
    {
        using var bmp = new SKBitmap(w, h);
        var rnd = new Random(seed);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }
}
