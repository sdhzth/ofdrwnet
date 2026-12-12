using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Converter;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// PDF→OFD 图片编码策略回归（对齐 Java ofdrw 2.5.4 PdfImageOptimizeTest）：
/// JPEG 原始字节直通、资源按内容去重、透明图片保留 PNG。
/// </summary>
public class PdfImageEncodingTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_pdfimg_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] MakeJpeg(int w, int h)
    {
        using var bmp = new SkiaSharp.SKBitmap(w, h);
        using (var canvas = new SkiaSharp.SKCanvas(bmp))
            canvas.Clear(new SkiaSharp.SKColor(180, 40, 60, 255));
        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>生成带透明通道的 PNG（PDF 内会产生 SMask，必须回退 PNG）。</summary>
    private static byte[] MakeAlphaPng(int w, int h)
    {
        using var bmp = new SkiaSharp.SKBitmap(w, h);
        using (var canvas = new SkiaSharp.SKCanvas(bmp))
            canvas.Clear(new SkiaSharp.SKColor(180, 40, 60, 100));
        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string CreatePdfWithImage(byte[] bytes, int pages, bool jpeg)
    {
        var path = Path.Combine(OutDir(), $"src_{(jpeg ? "jpg" : "png")}_{pages}.pdf");
        using var builder = new PdfDocumentBuilder();
        for (int i = 0; i < pages; i++)
        {
            var page = builder.AddPage(200, 300);
            var rect = new PdfRectangle(20 + i * 5, 100, 90 + i * 5, 160);
            if (jpeg) page.AddJpeg(bytes, rect);
            else page.AddPng(bytes, rect);
        }
        File.WriteAllBytes(path, builder.Build());
        return path;
    }

    private static (string ofdPath, ZipArchive Zip) Convert(string pdf, string name)
    {
        var ofdPath = Path.Combine(OutDir(), name);
        if (File.Exists(ofdPath)) File.Delete(ofdPath);
        using (var conv = new PdfConverter(ofdPath)) conv.Convert(pdf);
        Assert.True(File.Exists(ofdPath), "OFD 未生成");
        return (ofdPath, ZipFile.OpenRead(ofdPath));
    }

    private static ZipArchiveEntry[] ImageResources(ZipArchive zip) => zip.Entries
        .Where(e => e.FullName.Contains("/Res/", StringComparison.OrdinalIgnoreCase) &&
                    (e.FullName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                     e.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                     e.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)))
        .ToArray();

    private static byte[] Read(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Jpeg_IsPassedThroughAsRawBytes()
    {
        var jpeg = MakeJpeg(41, 29);
        var pdf = CreatePdfWithImage(jpeg, 1, jpeg: true);
        var (ofdPath, zip) = Convert(pdf, "pdfimg_jpeg.ofd");
        using (zip)
        {
            var res = ImageResources(zip);
            Assert.Single(res);
            Assert.EndsWith(".jpeg", res[0].FullName, StringComparison.OrdinalIgnoreCase);
            Assert.Equal<byte>(jpeg, Read(res[0]));   // 字节级直通：零重编码

            // DocumentRes 声明 Format=JPEG
            var dr = zip.GetEntry("Doc_0/DocumentRes.xml");
            Assert.NotNull(dr);
            using var s = dr.Open();
            var xml = XDocument.Load(s);
            var mm = xml.Descendants().First(e => e.Name.LocalName == "MultiMedia");
            Assert.Equal("JPEG", mm.Attribute("Format")?.Value);
        }
    }

    [Fact]
    public void SameJpegOnTwoPages_WrittenOnce()
    {
        var jpeg = MakeJpeg(37, 23);
        var pdf = CreatePdfWithImage(jpeg, 2, jpeg: true);
        var (ofdPath, zip) = Convert(pdf, "pdfimg_jpeg_2p.ofd");
        using (zip)
        {
            var res = ImageResources(zip);
            Assert.Single(res);   // 内容摘要去重：两页共用一份资源

            var contents = zip.Entries
                .Where(e => e.FullName.Contains("/Pages/", StringComparison.OrdinalIgnoreCase) &&
                            e.FullName.EndsWith("/Content.xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, contents.Length);
            var ids = contents.Select(e =>
                XDocument.Parse(System.Text.Encoding.UTF8.GetString(Read(e)))
                    .Descendants().First(x => x.Name.LocalName == "ImageObject")
                    .Attribute("ResourceID")?.Value).ToArray();
            Assert.Equal(2, ids.Length);
            Assert.Equal(ids[0], ids[1]);  // 两页引用同一个 ResourceID
        }
    }

    [Fact]
    public void AlphaPng_StaysPng()
    {
        var png = MakeAlphaPng(35, 25);
        var pdf = CreatePdfWithImage(png, 1, jpeg: false);
        var (ofdPath, zip) = Convert(pdf, "pdfimg_png.ofd");
        using (zip)
        {
            var res = ImageResources(zip);
            Assert.Single(res);
            Assert.EndsWith(".png", res[0].FullName, StringComparison.OrdinalIgnoreCase);
            var bytes = Read(res[0]);
            Assert.Equal(0x89, bytes[0]);   // PNG magic，不是 JPEG
            Assert.Equal(0x50, bytes[1]);
        }
    }
}
