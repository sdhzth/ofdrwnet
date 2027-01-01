using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 文本保真回归（2027-01-01）：
/// <list type="bullet">
/// <item>CTM 旋转文本（如 45° 斜向水印）此前 Tm 固定 (hscale,0,0,1) → 字形直立错位；
/// 现 Tm 折入画布当前矩阵的归一化线性部分 (cos,-sin,sin,cos)。</item>
/// <item>TextObject 的 Weight="700" 此前被忽略 → 粗体变常规字重（hello.ofd 参考 PDF 以 2 Tr 伪粗体）；
/// 现以填充+同色 0.0182em 细描边合成粗体。</item>
/// <item>带旋转 CTM 的图像此前只取两角差计算轴对齐矩形，旋转 90° 时宽高为负被整张跳过。</item>
/// </list>
/// </summary>
[Collection("PdfSerial")]
public class NativePdfTextTransformTest
{
    private const string OfdXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";

    private const string DocumentXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:CommonData><ofd:MaxUnitID>100</ofd:MaxUnitID><ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea>" +
        "<ofd:PublicRes>PublicRes.xml</ofd:PublicRes>" +
        "<ofd:DocumentRes>DocumentRes.xml</ofd:DocumentRes>" +
        "</ofd:CommonData><ofd:Pages>" +
        "<ofd:Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/>" +
        "</ofd:Pages></ofd:Document>";

    private const string RotatedTextPageXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area><Content><Layer ID=\"2\">" +
        "<TextObject ID=\"3\" Boundary=\"0 0 210 297\" Size=\"8\" " +
        "CTM=\"0.7071067811865476 0.7071067811865476 -0.7071067811865476 0.7071067811865476 0 0\">" +
        "<TextCode X=\"10\" Y=\"10\">AB</TextCode></TextObject>" +
        "</Layer></Content></Page>";

    private const string BoldTextPageXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area><Content><Layer ID=\"2\">" +
        "<TextObject ID=\"3\" Boundary=\"10 10 100 10\" Size=\"8\" Weight=\"700\">" +
        "<TextCode X=\"0\" Y=\"8\">B</TextCode></TextObject>" +
        "<TextObject ID=\"4\" Boundary=\"10 30 100 10\" Size=\"8\">" +
        "<TextCode X=\"0\" Y=\"28\">N</TextCode></TextObject>" +
        "</Layer></Content></Page>";

    private static string WriteOfd(string fileName, string documentResXml, string pageXml, byte[]? png = null)
    {
        string path = Path.Combine(Path.GetTempPath(), fileName);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string entry, string xml)
            {
                using var s = zip.CreateEntry(entry).Open();
                var b = Encoding.UTF8.GetBytes(xml);
                s.Write(b, 0, b.Length);
            }
            Add("OFD.xml", OfdXml);
            Add("Doc_0/Document.xml", DocumentXml);
            Add("Doc_0/PublicRes.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>");
            Add("Doc_0/DocumentRes.xml", documentResXml);
            Add("Doc_0/Pages/Page_0/Content.xml", pageXml);
            if (png is not null)
            {
                using var s = zip.CreateEntry("Doc_0/Res/img.png").Open();
                s.Write(png, 0, png.Length);
            }
        }
        return path;
    }

    private static byte[] ExportNativePdf(string ofdPath)
    {
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(ofdPath);
        exporter.Export(ms);
        return ms.ToArray();
    }

    private static List<string> DecompressedStreams(byte[] pdf)
    {
        var list = new List<string>();
        for (int i = 0; i + 6 <= pdf.Length; i++)
        {
            if (pdf[i] != 's' || pdf[i + 1] != 't' || pdf[i + 2] != 'r' ||
                pdf[i + 3] != 'e' || pdf[i + 4] != 'a' || pdf[i + 5] != 'm') continue;
            int start = i + 6;
            if (start < pdf.Length && pdf[start] == '\r') start++;
            if (start < pdf.Length && pdf[start] == '\n') start++;
            int end = -1;
            for (int k = start; k + 9 <= pdf.Length; k++)
            {
                if (pdf[k] == 'e' && pdf[k + 1] == 'n' && pdf[k + 2] == 'd' &&
                    pdf[k + 3] == 's' && pdf[k + 4] == 't' && pdf[k + 5] == 'r' &&
                    pdf[k + 6] == 'e' && pdf[k + 7] == 'a' && pdf[k + 8] == 'm')
                {
                    end = k;
                    break;
                }
            }
            if (end < 0) continue;
            int len = end - start;
            if (len > 0 && pdf[end - 1] == '\n') len--;
            if (len > 0 && pdf[end - 1] == '\r') len--;
            try
            {
                using var input = new MemoryStream(pdf, start, len);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                list.Add(Encoding.ASCII.GetString(output.ToArray()));
            }
            catch { /* 非 FlateDecode 流跳过 */ }
            i = end + 8;
        }
        return list;
    }

    [Fact]
    public void RotatedText_TextMatrix_ShouldCarryCanvasRotation()
    {
        var ofd = WriteOfd("netofd_native_pdf_rottext.ofd",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>", RotatedTextPageXml);
        var pdf = ExportNativePdf(ofd);
        var streams = DecompressedStreams(pdf);

        // 45° 旋转：Tm 线性部分应为 (cos, -sin, sin, cos)（PDF 空间纯旋转，det=+1）
        Assert.Contains(streams, s => s.Contains("0.707107 -0.707107 0.707107 0.707107"));
        Assert.DoesNotContain(streams, s => s.Contains("1 -0 -0 1"));
    }

    [Fact]
    public void Weight700_ShouldUseSyntheticBold_OnlyForBoldText()
    {
        var ofd = WriteOfd("netofd_native_pdf_weightbold.ofd",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>", BoldTextPageXml);
        var pdf = ExportNativePdf(ofd);
        var streams = DecompressedStreams(pdf);
        string? content = streams.Find(s => s.Contains("Tf") && s.Contains("Tm"));
        Assert.NotNull(content);

        // Weight=700 文本走 2 Tr（填充+描边伪粗体），无 Weight 的文本保持 0 Tr（不写 Tr）
        int tr2 = CountOccurrences(content!, "2 Tr");
        Assert.Equal(1, tr2);
        Assert.Contains(" w\n", content); // 描边线宽
    }

    [Fact]
    public void RotatedImage_ShouldEmitFullAffineTransform()
    {
        byte[] png;
        using (var bmp = new SKBitmap(8, 8))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Red);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            png = data.ToArray();
        }

        const string docResXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res>" +
            "<MultiMedias><MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/img.png</MediaFile></MultiMedia></MultiMedias></Res>";
        // CTM 旋转 90°（OFD 矩阵 [0 1 -1 0 50 50]）
        const string pageXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area><Content><Layer ID=\"2\">" +
            "<ImageObject ID=\"20\" Boundary=\"0 0 1 1\" ResourceID=\"10\" CTM=\"0 1 -1 0 50 50\"/>" +
            "</Layer></Content></Page>";

        var ofd = WriteOfd("netofd_native_pdf_rotimage.ofd", docResXml, pageXml, png);
        var pdf = ExportNativePdf(ofd);
        var streams = DecompressedStreams(pdf);

        // 旋转 90°：u 轴 (a,b)=(0,-1)、v 轴 (c,d)=(1,0) × PPM(2.834646)
        Assert.Contains(streams, s => s.Contains("0 -2.834646 2.834646 0"));
        Assert.Contains(streams, s => s.Contains(" Do"));
    }

    private static int CountOccurrences(string text, string sub)
    {
        int n = 0, i = 0;
        while ((i = text.IndexOf(sub, i, StringComparison.Ordinal)) >= 0)
        {
            n++;
            i += sub.Length;
        }
        return n;
    }
}
