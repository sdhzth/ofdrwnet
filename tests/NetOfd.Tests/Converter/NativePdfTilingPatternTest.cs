using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-P5 回归：OFD 图案底纹（PatternShd/Pattern）必须在原生 PDF 中写出为 Tiling Pattern（PatternType 1）。
/// 修复前 OwnPdfShading 只处理轴向/径向渐变，图案底纹完全丢失（回退纯色）。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfTilingPatternTest
{
    [Fact]
    public void NativePdf_WithPatternShd_ShouldEmitTilingPattern()
    {
        byte[] pdf = ExportWithPattern();
        var text = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/PatternType 1", text);
        Assert.Contains("/PaintType 1", text);
        Assert.Contains("/TilingType 1", text);
        Assert.Contains("/XStep", text);
        Assert.Contains("/YStep", text);
        // 内容流是 FlateDecode 压缩的，需解压后断言着色指令
        var content = DecompressStreams(pdf);
        Assert.Contains("/Pattern cs", content);
        Assert.Contains("scn", content);
    }

    private static string DecompressStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < pdf.Length - 6; i++)
        {
            if (pdf[i] != 's' || pdf[i + 1] != 't' || pdf[i + 2] != 'r' ||
                pdf[i + 3] != 'e' || pdf[i + 4] != 'a' || pdf[i + 5] != 'm') continue;
            int start = i + 6;
            if (start < pdf.Length && pdf[start] == '\r') start++;
            if (start < pdf.Length && pdf[start] == '\n') start++;
            int end = -1;
            for (int j = start; j <= pdf.Length - 9; j++)
                if (pdf[j] == 'e' && pdf[j + 1] == 'n' && pdf[j + 2] == 'd' &&
                    pdf[j + 3] == 's' && pdf[j + 4] == 't' && pdf[j + 5] == 'r' &&
                    pdf[j + 6] == 'e' && pdf[j + 7] == 'a' && pdf[j + 8] == 'm') { end = j; break; }
            if (end < 0) continue;
            try
            {
                using var input = new MemoryStream(pdf, start, end - start - 1);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                sb.AppendLine(Encoding.ASCII.GetString(output.ToArray()));
            }
            catch { }
        }
        return sb.ToString();
    }

    private static byte[] ExportWithPattern()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_pattern_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "pattern_" + Guid.NewGuid().ToString("N") + ".ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Res><DrawParams><DrawParam ID=\"10\">" +
                "<FillColor><PatternShd PatternName=\"p1\"><Pattern Width=\"10\" Height=\"10\" XStep=\"10\" YStep=\"10\">" +
                "<CellContent><PathObject Boundary=\"0 0 10 10\"><AbbreviatedData>M 0 0 L 10 0 L 10 10 L 0 10 C</AbbreviatedData></PathObject></CellContent>" +
                "</Pattern></PatternShd></FillColor>" +
                "</DrawParam></DrawParams></Res>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<PathObject ID=\"3\" Boundary=\"10 10 50 50\" DrawParam=\"10\" Fill=\"true\" Stroke=\"false\">" +
                "<AbbreviatedData>M 10 10 L 50 10 L 50 50 L 10 50 C</AbbreviatedData></PathObject>" +
                "</Layer></Content></Page>"),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(path);
        exporter.Export(ms);
        return ms.ToArray();
    }
}
