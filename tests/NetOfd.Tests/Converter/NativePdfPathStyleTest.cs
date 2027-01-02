using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.PdfWriter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-P3/P4 回归：原生 PDF 链路必须输出路径填充规则（EvenOdd → f*/B*）与
/// 描边样式（线宽、Cap/Join、斜接限制、虚线阵列及偏移），裁剪用 W/W*。
/// 修复前 OwnPdfPathRenderer.Draw 一律输出 f/B，完全忽略 Rule/Cap/Join/Dash，
/// 且 OwnPdfRenderer.ApplyClips 恒用 W n（非零规则，多 Area 不能正确并集）。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfPathStyleTest
{
    // ── 内容流指令级断言（PDF 流 API 自身）───────────────────────────────
    [Fact]
    public void PdfContentStream_ShouldEmitRuleAndStrokeStyleCommands()
    {
        var c = new PdfContentStream();
        c.SetLineWidth(2.5).SetLineCap(1).SetLineJoin(2).SetMiterLimit(8)
         .SetLineDashPattern(new[] { 3.0, 2.0 }, 1.5)
         .MoveTo(0, 0).LineTo(10, 10);
        c.FillAndStrokeEvenOdd().FillEvenOdd().ClipEvenOdd();
        c.SetLineDashPattern(Array.Empty<double>(), 0); // 实线复位
        var text = Encoding.ASCII.GetString(c.ToBytes());
        Assert.Contains("2.5 w", text);
        Assert.Contains("1 J", text);
        Assert.Contains("2 j", text);
        Assert.Contains("8 M", text);
        Assert.Contains("[3 2] 1.5 d", text);
        Assert.Contains("B*", text);
        Assert.Contains("f*", text);
        Assert.Contains("W* n", text);
        Assert.Contains("[] 0 d", text);
    }

    // ── 端到端：OFD → 原生 PDF 内容流 ────────────────────────────────────

    [Fact]
    public void NativePdf_EvenOddRule_ShouldEmitFillStar()
    {
        var ofd = BuildStyleOfd(
            "<PathObject ID=\"3\" Boundary=\"0 0 200 200\" Fill=\"true\" Stroke=\"false\" Rule=\"EvenOdd\">" +
            "<AbbreviatedData>M 0 0 L 100 0 L 100 100 L 0 100 Z M 20 20 L 80 20 L 80 80 L 20 80 Z</AbbreviatedData>" +
            "<FillColor Value=\"0 0 0\"/></PathObject>");
        var content = ExportAndDecompress(ofd);
        Assert.Contains("f*", content);
    }

    [Fact]
    public void NativePdf_NonZeroRule_ShouldEmitPlainFill()
    {
        var ofd = BuildStyleOfd(
            "<PathObject ID=\"3\" Boundary=\"0 0 200 200\" Fill=\"true\" Stroke=\"false\">" +
            "<AbbreviatedData>M 0 0 L 100 0 L 100 100 Z</AbbreviatedData>" +
            "<FillColor Value=\"0 0 0\"/></PathObject>");
        var content = ExportAndDecompress(ofd);
        Assert.Contains("\nf\n", content);
        Assert.DoesNotContain("f*", content);
    }

    [Fact]
    public void NativePdf_StrokeStyle_ShouldEmitCapJoinAndDash()
    {
        var ofd = BuildStyleOfd(
            "<PathObject ID=\"3\" Boundary=\"0 0 200 200\" Fill=\"false\" Stroke=\"true\" " +
            "LineWidth=\"2\" Cap=\"Round\" Join=\"Bevel\" DashPattern=\"3 2\" DashOffset=\"1\">" +
            "<AbbreviatedData>M 0 0 L 100 100</AbbreviatedData>" +
            "<StrokeColor Value=\"1 0 0\"/></PathObject>");
        var content = ExportAndDecompress(ofd);
        // mm → pt（PPM=2.8346），线宽 2mm ≈ 5.669pt；Cap=Round→1，Join=Bevel→2
        Assert.Contains(" J", content); Assert.Contains(" j", content);
        Assert.Contains(" M", content);
        Assert.Contains(" d", content); // 虚线阵列
        Assert.True(content.Contains("S\n") || content.Contains("S\r"), "应输出描边指令 S，实际内容:\n" + content); // 描边
    }

    [Fact]
    public void NativePdf_StrokeOnlyPath_ShouldEmitStrokeColorRG()
    {
        // 纯描边（Fill=false）路径此前漏设 RG，继承 PDF 默认黑色：
        // 999.ofd 模板中 22 条棕色表格线（StrokeColor="156 82 35"）在原生 PDF 全变黑。
        var ofd = BuildStyleOfd(
            "<PathObject ID=\"3\" Boundary=\"0 0 200 200\" Fill=\"false\" Stroke=\"true\" LineWidth=\"0.25\">" +
            "<AbbreviatedData>M 0 0.2 L 200 0.2</AbbreviatedData>" +
            "<StrokeColor Value=\"156 82 35\"/></PathObject>");
        var content = ExportAndDecompress(ofd);
        Assert.Contains("0.611765 0.321569 0.137255 RG", content);
        Assert.True(content.Contains("\nS\n") || content.Contains("\nS\r"), "应输出描边指令 S");
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static string ExportAndDecompress(string ofd)
    {
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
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

    private static string BuildStyleOfd(string pathObjectXml)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_style_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "style_" + Guid.NewGuid().ToString("N") + ".ofd");

        var ofdXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        var documentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document><CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 210 297</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>";
        var publicResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        var documentResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        var contentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" + pathObjectXml + "</Layer></Content></Page>";

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes(publicResXml),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes(documentResXml),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(contentXml),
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
}
