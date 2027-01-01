using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 轮廓字（CT_Text.Stroke / Fill）回归：
/// 此前 OwnPdfRenderer.DrawText 只设填充色，完全忽略 Stroke="true" / Fill="false"，
/// 导致轮廓字在原生 PDF 中消失或被错误填充。对齐光栅 OfdPageRenderer 的语义：
/// StrokeColor 回退填充色，线宽取 LineWidth → DrawParam 链 → 0.35mm。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfTextStrokeTest
{
    private static string BuildOfd(string textAttrs)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_text_stroke_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "stroke_" + Guid.NewGuid().ToString("N") + ".ofd");
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            doc.Add(new Paragraph().AddText("轮廓字测试 Outline").SetFontSize(8));
            doc.Close();
        }

        // 在 Content.xml 中给 TextObject 注入描边/填充属性与 StrokeColor
        var tmp = path + ".tmp";
        using (var src = ZipFile.OpenRead(path))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(dst, ZipArchiveMode.Create))
        {
            foreach (var entry in src.Entries)
            {
                using var s = entry.Open();
                byte[] bytes;
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    bytes = ms.ToArray();
                }
                string xmlCandidate = Encoding.UTF8.GetString(bytes);
                if (entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                    xmlCandidate.Contains("TextObject", StringComparison.Ordinal))
                {
                    var docXml = XDocument.Parse(xmlCandidate);
                    XNamespace ns = "http://www.ofdspec.org/2016";
                    var to = docXml.Descendants(ns + "TextObject").FirstOrDefault();
                    Assert.NotNull(to);
                    foreach (System.Text.RegularExpressions.Match m in
                        System.Text.RegularExpressions.Regex.Matches(textAttrs, "(\\w+)=\"([^\"]*)\""))
                        to!.SetAttributeValue(m.Groups[1].Value, m.Groups[2].Value);
                    to!.Add(new XElement(ns + "StrokeColor", new XAttribute("Value", "255 0 0")));
                    bytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                        docXml.ToString(SaveOptions.DisableFormatting));
                }
                using var d = zip.CreateEntry(entry.FullName).Open();
                d.Write(bytes, 0, bytes.Length);
            }
        }
        File.Delete(path);
        File.Move(tmp, path);
        return path;
    }

    private static string ExportAndDecompress(string ofd, bool asPath = false)
    {
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
            exporter.Options.PdfTextAsPath = asPath;
            exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var sb = new StringBuilder();
        var bytes = pdf;
        for (int i = 0; i < bytes.Length - 6; i++)
        {
            if (bytes[i] != 's' || bytes[i + 1] != 't' || bytes[i + 2] != 'r' ||
                bytes[i + 3] != 'e' || bytes[i + 4] != 'a' || bytes[i + 5] != 'm') continue;
            int start = i + 6;
            if (start < bytes.Length && bytes[start] == '\r') start++;
            if (start < bytes.Length && bytes[start] == '\n') start++;
            int end = -1;
            for (int j = start; j <= bytes.Length - 9; j++)
                if (bytes[j] == 'e' && bytes[j + 1] == 'n' && bytes[j + 2] == 'd' &&
                    bytes[j + 3] == 's' && bytes[j + 4] == 't' && bytes[j + 5] == 'r' &&
                    bytes[j + 6] == 'e' && bytes[j + 7] == 'a' && bytes[j + 8] == 'm') { end = j; break; }
            if (end < 0) continue;
            try
            {
                using var input = new MemoryStream(bytes, start, end - start - 1);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                sb.AppendLine(Encoding.ASCII.GetString(output.ToArray()));
            }
            catch { }
        }
        return sb.ToString();
    }

    [Fact]
    public void StrokeOnly_ShouldEmitTr1_WithStrokeColorAndWidth()
    {
        var ofd = BuildOfd("Stroke=\"true\" Fill=\"false\" LineWidth=\"2\"");
        var content = ExportAndDecompress(ofd);
        Assert.Contains("\n1 Tr", content);
        Assert.DoesNotContain("\n2 Tr", content);
        Assert.Contains("1 0 0 RG", content);       // StrokeColor 255 0 0
        Assert.Contains("5.669291 w", content);    // 2mm × 72/25.4
        Assert.Contains("1 J", content);
        Assert.Contains("1 j", content);
    }

    [Fact]
    public void StrokeAndFill_ShouldEmitTr2()
    {
        var ofd = BuildOfd("Stroke=\"true\" Fill=\"true\"");
        var content = ExportAndDecompress(ofd);
        Assert.Contains("\n2 Tr", content);
    }

    [Fact]
    public void Default_ShouldNotEmitTr()
    {
        var ofd = BuildOfd("Stroke=\"false\" Fill=\"true\"");
        var content = ExportAndDecompress(ofd);
        Assert.DoesNotContain("\n0 Tr", content);
        Assert.DoesNotContain("\n1 Tr", content);
        Assert.DoesNotContain("\n2 Tr", content);
    }

    [Fact]
    public void AsPath_StrokeOnly_ShouldEmitStrokeNotFill()
    {
        var ofd = BuildOfd("Stroke=\"true\" Fill=\"false\" LineWidth=\"2\"");
        var content = ExportAndDecompress(ofd, asPath: true);
        Assert.Contains("\nS\n", content);
        Assert.DoesNotContain("\nf\n", content);
        Assert.Contains("1 0 0 RG", content);
    }
}
