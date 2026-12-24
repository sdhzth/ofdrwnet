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
/// P1-P7 回归：DrawParam/@Composite 混合模式必须写出为 ExtGState /BM。
/// 修复前 NativePdfCanvas 只写 ca/CA，非 Normal 混合模式完全丢失。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfBlendModeTest
{
    [Theory]
    [InlineData("Normal", "Normal")]
    [InlineData("Multiply", "Multiply")]
    [InlineData("Darken", "Darken")]
    [InlineData("Color Dodge", "ColorDodge")]
    [InlineData("color-burn", "ColorBurn")]
    [InlineData("HARD_LIGHT", "HardLight")]
    [InlineData("UnknownMode", "Normal")]
    public void OfdBlendMode_MapsToExpectedPdfName(string ofd, string expected)
    {
        bool known = OfdBlendMode.TryMapToPdf(ofd, out var pdf);
        Assert.Equal(expected, pdf);
        Assert.Equal(ofd != "UnknownMode", known);
    }

    [Fact]
    public void Canvas_WithBlend_ShouldEmitBMInExtGState()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage(100, 100);
        var canvas = new NativePdfCanvas(doc, page, new PdfFontManager(doc), 100, 1.0);
        canvas.Save();
        canvas.SetBlendMode("Darken");
        canvas.Content.SetFillColor(1, 0, 0);
        canvas.Content.Rectangle(10, 10, 50, 50).Fill();
        canvas.Restore();

        var text = Encoding.ASCII.GetString(doc.Save());
        Assert.Contains("/BM", text);
        Assert.Contains("/Darken", text);
    }

    [Fact]
    public void Canvas_WithAlphaAndBlend_ShouldShareOneExtGState()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage(100, 100);
        var canvas = new NativePdfCanvas(doc, page, new PdfFontManager(doc), 100, 1.0);
        canvas.Save();
        canvas.SetGraphicsState(0.5, "Multiply");
        canvas.Restore();

        var text = Encoding.ASCII.GetString(doc.Save());
        // 同一 ExtGState 同时含 /ca /CA 与 /BM
        int bm = text.IndexOf("/BM", StringComparison.Ordinal);
        int ca = text.IndexOf("/ca", StringComparison.Ordinal);
        Assert.True(bm >= 0 && ca >= 0);
        // 两者应落在同一个字典对象内（BM 出现在 CA/ca 附近）
        Assert.True(Math.Abs(bm - ca) < 80, $"/BM 与 /ca 未同字典: bm={bm}, ca={ca}");
    }

    [Fact]
    public void NativePdf_WithCompositeMultiply_ShouldEmitBM()
    {
        byte[] pdf = ExportWithComposite("Multiply");
        var text = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/BM", text);
        Assert.Contains("/Multiply", text);
    }

    [Fact]
    public void NativePdf_WithNormalComposite_ShouldNotEmitBM()
    {
        byte[] pdf = ExportWithComposite("Normal");
        var text = Encoding.ASCII.GetString(pdf);
        Assert.DoesNotContain("/BM", text);
    }

    private static byte[] ExportWithComposite(string composite)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_blend_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "blend_" + Guid.NewGuid().ToString("N") + ".ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Res><DrawParams><DrawParam ID=\"10\" Composite=\"" + composite + "\"/></DrawParams></Res>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<PathObject ID=\"3\" Boundary=\"10 10 50 50\" DrawParam=\"10\">" +
                "<AbbreviatedData>M 10 10 L 50 10 L 50 50 S</AbbreviatedData></PathObject>" +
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
