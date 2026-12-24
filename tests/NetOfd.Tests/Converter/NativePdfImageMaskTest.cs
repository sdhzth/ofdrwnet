using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.PdfWriter;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-P6 回归：OFD ImageMask（独立蒙版图像资源）必须在原生 PDF 中写出为 /SMask。
/// 修复前 OwnPdfImageRenderer.Draw 完全忽略 CTImage.ImageMask，蒙版丢失。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfImageMaskTest
{
    [Fact]
    public void PdfImageFactory_WithMask_ShouldEmitSMaskInMainImageDict()
    {
        var doc = new PdfDocument();
        var main = new byte[4 * 4 * 4];
        var mask = new byte[4 * 4 * 4];
        for (int i = 0; i < main.Length; i += 4) { main[i] = 255; mask[i] = 255; mask[i + 3] = 255; }
        var reference = PdfImageFactory.CreateWithMask(doc, main, mask, 4, 4);
        var pdf = Encoding.ASCII.GetString(doc.Save());
        // 主图字典必须含 /SMask 引用（DeviceGray 蒙版另成一个 XObject）
        Assert.Contains("/SMask", pdf);
        Assert.Contains("/DeviceGray", pdf);
    }

    [Fact]
    public void NativePdf_WithImageMask_ShouldEmitSMask()
    {
        var ofd = BuildMaskedOfd();
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
            exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var text = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/SMask", text);
        Assert.Contains("/DeviceGray", text);
    }

    private static string BuildMaskedOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_mask_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "mask_" + Guid.NewGuid().ToString("N") + ".ofd");
        byte[] mainPng = SolidPng(SKColors.Red);
        byte[] maskPng = SolidPng(new SKColor(128, 128, 128));
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res>" +
                "<MultiMedias>" +
                "<MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/main.png</MediaFile></MultiMedia>" +
                "<MultiMedia ID=\"11\" Type=\"Image\"><MediaFile>Res/mask.png</MediaFile></MultiMedia>" +
                "</MultiMedias></Res>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<ImageObject ID=\"3\" Boundary=\"10 10 50 50\" ResourceID=\"10\" ImageMask=\"11\"/>" +
                "</Layer></Content></Page>"),
            ["Doc_0/Res/main.png"] = mainPng,
            ["Doc_0/Res/mask.png"] = maskPng,
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return path;
    }

    private static byte[] SolidPng(SKColor color)
    {
        using var bmp = new SKBitmap(8, 8);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
