using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P0-P1 回归：原生 PDF 导出链路（<see cref="NativePdfExporter"/>）必须解引用并渲染
/// CompositeObject。修复前 OwnPdfRenderer.DrawGraphicUnit 的 switch 无 CT_Composite 分支，
/// 整棵子树静默丢失（Skia 链路正常）。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfCompositeTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_composite_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>构造含 CompositeObject（引用红色图片矢量资源）的最小 OFD。</summary>
    private static string BuildCompositeOfd()
    {
        var path = Path.Combine(OutDir(), "Composite.ofd");
        if (File.Exists(path)) File.Delete(path);

        byte[] png;
        using (var bmp = new SKBitmap(100, 100))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Red);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            png = data.ToArray();
        }

        const string ofdXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        const string documentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document><CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 210 297</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>";
        const string publicResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        const string documentResXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res>" +
            "<MultiMedias><MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/img.png</MediaFile></MultiMedia></MultiMedias>" +
            "<CompositeGraphicUnits><CompositeGraphicUnit ID=\"20\" Width=\"40\" Height=\"30\">" +
            "<Content ID=\"21\"><ImageObject ID=\"22\" Boundary=\"0 0 40 30\" ResourceID=\"10\"/>" +
            "</Content></CompositeGraphicUnit></CompositeGraphicUnits></Res>";
        const string contentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" +
            "<CompositeObject ID=\"30\" Boundary=\"10 10 40 30\" ResourceID=\"20\"/>" +
            "</Layer></Content></Page>";

        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        void Add(string entry, byte[] bytes)
        {
            using var s = zip.CreateEntry(entry).Open();
            s.Write(bytes, 0, bytes.Length);
        }
        Add("OFD.xml", Encoding.UTF8.GetBytes(ofdXml));
        Add("Doc_0/Document.xml", Encoding.UTF8.GetBytes(documentXml));
        Add("Doc_0/PublicRes.xml", Encoding.UTF8.GetBytes(publicResXml));
        Add("Doc_0/DocumentRes.xml", Encoding.UTF8.GetBytes(documentResXml));
        Add("Doc_0/Pages/Page_0/Content.xml", Encoding.UTF8.GetBytes(contentXml));
        Add("Doc_0/Res/img.png", png);
        return path;
    }

    [Fact]
    public void NativePdf_ShouldRenderCompositeObjectContent()
    {
        var ofd = BuildCompositeOfd();
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
            exporter.Export(ms);
            pdf = ms.ToArray();
        }

        // 内容流经 FlateDecode 压缩，需解压后检查绘制指令。
        var raw = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/Subtype /Image", raw); // 图像 XObject 字典未压缩

        bool hasDo = false;
        var bytes = pdf;
        for (int i = 0; i < bytes.Length - 6; i++)
        {
            if (bytes[i] != 's' || bytes[i + 1] != 't' || bytes[i + 2] != 'r' ||
                bytes[i + 3] != 'e' || bytes[i + 4] != 'a' || bytes[i + 5] != 'm') continue;
            int dataStart = i + 6;
            if (dataStart < bytes.Length && bytes[dataStart] == '\r') dataStart++;
            if (dataStart < bytes.Length && bytes[dataStart] == '\n') dataStart++;
            int end = Array.IndexOf(bytes, (byte)'e', dataStart);
            if (end < 0) continue;
            try
            {
                using var input = new MemoryStream(bytes, dataStart, end - dataStart - 1);
                using var z = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                var text = Encoding.ASCII.GetString(output.ToArray());
                if (text.Contains(" Do")) { hasDo = true; break; }
            }
            catch { /* 非 Flate 流（如 DCTDecode）跳过 */ }
        }
        // 修复前：原生 PDF 无任何图像 XObject，也无 Do 绘制指令（整棵子树丢失）。
        Assert.True(hasDo, "原生 PDF 内容流应包含图像 XObject 绘制指令");
    }
}
