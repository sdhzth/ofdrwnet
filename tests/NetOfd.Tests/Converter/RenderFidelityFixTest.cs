using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using NetOfd.PdfWriter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 渲染保真回归（2026-12-31）：
/// 1) PathObject Rule="EvenOdd" 必须真正传递到光栅后端（此前 SKCanvas.RecordPath 恒写 EvenOdd=false）；
/// 2) HScale 必须同时缩放字形宽度（此前光栅只缩推进不缩轮廓）；
/// 3) PDF 文本模式 DeltaX 缺省时按字形实际推进宽（此前固定 0.5em，CJK 叠字）；
/// 4) PDF 文本模式 HScale 同时缩放字形与步进。
/// </summary>
public class RenderFidelityFixTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_fidelity_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string BuildOfd(string contentXml, string fontXml = "")
    {
        var path = Path.Combine(OutDir(), "fid_" + Guid.NewGuid().ToString("N") + ".ofd");
        string ofdXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        string documentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document><CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 120 60</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>";
        string publicResXml = fontXml.Length == 0
            ? "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"
            : "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res><Fonts><Font ID=\"5\" FontName=\"SimSun\" FamilyName=\"SimSun\"/></Fonts></Res>";
        string documentResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        string pageXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 120 60</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" + contentXml + "</Layer></Content></Page>";

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes(publicResXml),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes(documentResXml),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(pageXml),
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

    private static SKBitmap RenderFirstPage(string ofdPath, out string pngPath)
    {
        var imgDir = Path.Combine(OutDir(), "img_" + Guid.NewGuid().ToString("N"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 10);
        var paths = exporter.Export();
        Assert.Single(paths);
        pngPath = paths[0];
        var bmp = SKBitmap.Decode(File.ReadAllBytes(pngPath));
        Assert.NotNull(bmp);
        return bmp!;
    }

    private static (int minX, int minY, int maxX, int maxY) InkBounds(SKBitmap bmp)
    {
        int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < bmp.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
            {
                var p = bmp.GetPixel(x, y);
                if (p.Alpha > 0 && (p.Red < 128 || p.Green < 128 || p.Blue < 128))
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        return (minX, minY, maxX, maxY);
    }

    // 同心同向双矩形：NonZero 填实，EvenOdd 中间留空
    private const string NestedSquares =
        "M 20 10 L 100 10 L 100 50 L 20 50 Z M 40 20 L 80 20 L 80 40 L 40 40 Z";

    [Fact]
    public void Raster_EvenOddRule_LeavesInnerContourUnfilled()
    {
        var eo = BuildOfd("<PathObject ID=\"3\" Boundary=\"0 0 120 60\" Fill=\"true\" Stroke=\"false\" Rule=\"EvenOdd\">" +
            "<AbbreviatedData>" + NestedSquares + "</AbbreviatedData><FillColor Value=\"0 0 0\"/></PathObject>");
        var nz = BuildOfd("<PathObject ID=\"3\" Boundary=\"0 0 120 60\" Fill=\"true\" Stroke=\"false\" Rule=\"NonZero\">" +
            "<AbbreviatedData>" + NestedSquares + "</AbbreviatedData><FillColor Value=\"0 0 0\"/></PathObject>");

        using var bmpEo = RenderFirstPage(eo, out _);
        using var bmpNz = RenderFirstPage(nz, out _);
        int cx = bmpEo.Width / 2, cy = bmpEo.Height / 2;
        var pEo = bmpEo.GetPixel(cx, cy);
        var pNz = bmpNz.GetPixel(cx, cy);
        Assert.True(pEo.Red > 200 && pEo.Green > 200 && pEo.Blue > 200,
            $"EvenOdd 内圈应为空白，实测中心=({pEo.Red},{pEo.Green},{pEo.Blue})");
        Assert.True(pNz.Red < 60 && pNz.Green < 60 && pNz.Blue < 60,
            $"NonZero 内圈应被填实，实测中心=({pNz.Red},{pNz.Green},{pNz.Blue})");
    }

    [Fact]
    public void Raster_HScale_ScalesGlyphShapeWidth()
    {
        var normal = BuildOfd(
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<TextCode X=\"10\" Y=\"35\">中文测</TextCode></TextObject>", fontXml: "font");
        var half = BuildOfd(
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\" HScale=\"0.5\">" +
            "<TextCode X=\"10\" Y=\"35\">中文测</TextCode></TextObject>", fontXml: "font");

        using var bmpNormal = RenderFirstPage(normal, out _);
        using var bmpHalf = RenderFirstPage(half, out _);
        var bNormal = InkBounds(bmpNormal);
        var bHalf = InkBounds(bmpHalf);
        int wNormal = bNormal.maxX - bNormal.minX + 1;
        int wHalf = bHalf.maxX - bHalf.minX + 1;
        Assert.True(wNormal > 20, $"正常字宽应大于 20px，实测 {wNormal}");
        // 旧实现只缩推进不缩轮廓：半个字距+全宽字形 → 外接框远大于一半；修复后应≈一半
        double ratio = (double)wHalf / wNormal;
        Assert.InRange(ratio, 0.38, 0.62);
    }

    [Fact]
    public void NativePdf_MissingDeltaX_UsesGlyphAdvanceInsteadOfHalfEm()
    {
        if (OwnPdfFontRegistry.LoadSystemFont("SimSun") is null) return; // 无中文字体的环境跳过

        var ofd = BuildOfd(
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<TextCode X=\"10\" Y=\"20\">中文测</TextCode></TextObject>", fontXml: "font");
        var pdfPath = Path.Combine(OutDir(), "nodx_" + Guid.NewGuid().ToString("N") + ".pdf");
        using (var exporter = new NativePdfExporter(ofd))
        using (var fs = File.Create(pdfPath))
            exporter.Export(fs);

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var letters = doc.GetPage(1).Letters.Where(l => l.Value.Length == 1 && l.Value[0] >= 0x4E00).Take(3).ToList();
        Assert.Equal(3, letters.Count);
        // 字号 10mm → 28.35pt；CJK 字形推进 1em，旧实现固定 0.5em=14.17pt
        double step1 = letters[1].StartBaseLine.X - letters[0].StartBaseLine.X;
        double step2 = letters[2].StartBaseLine.X - letters[1].StartBaseLine.X;
        Assert.InRange(step1, 27.0, 29.7);
        Assert.InRange(step2, 27.0, 29.7);
    }

    [Fact]
    public void NativePdf_HScale_ScalesGlyphAndAdvance()
    {
        if (OwnPdfFontRegistry.LoadSystemFont("SimSun") is null) return;

        var ofd = BuildOfd(
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\" HScale=\"0.5\">" +
            "<TextCode X=\"10\" Y=\"20\">中文测</TextCode></TextObject>", fontXml: "font");
        var pdfPath = Path.Combine(OutDir(), "hscale_" + Guid.NewGuid().ToString("N") + ".pdf");
        using (var exporter = new NativePdfExporter(ofd))
        using (var fs = File.Create(pdfPath))
            exporter.Export(fs);

        using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
        var letters = doc.GetPage(1).Letters.Where(l => l.Value.Length == 1 && l.Value[0] >= 0x4E00).Take(2).ToList();
        Assert.Equal(2, letters.Count);
        double step = letters[1].StartBaseLine.X - letters[0].StartBaseLine.X;
        Assert.InRange(step, 13.5, 14.9); // 0.5 × 28.35pt
        // 字形本身也按 HScale 横向压缩（PdfPig 的 GlyphRectangle.Width 远小于 1em）
        Assert.True(letters[0].GlyphRectangle.Width < 28.35 * 0.9,
            $"HScale=0.5 时字形宽度应压缩，实测 {letters[0].GlyphRectangle.Width:F2}pt");
    }
}
