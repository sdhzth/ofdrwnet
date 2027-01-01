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
/// 长尾渲染保真（2026-12-31 第四轮）：
/// 1) SKCanvas.ClipPath 透传路径偶奇规则（置换裁剪区的内孔）；
/// 2) 竖排（ReadDirection=90）字形锚点 = 字身框中心，基线/水平偏移随 HScale 与旋转矩阵变换；
///    与光栅 DrawVerticalGlyph 同一几何（此前 PDF 文本模式基线偏低约 1em、HScale 下横向偏心）。
/// </summary>
public class PaintingEdgeFixTest
{
    private static void AddNestedRects(SKPath path, float outer, float inner)
    {
        path.MoveTo(outer, outer); path.LineTo(100 - outer, outer);
        path.LineTo(100 - outer, 100 - outer); path.LineTo(outer, 100 - outer); path.Close();
        path.MoveTo(inner, inner); path.LineTo(100 - inner, inner);
        path.LineTo(100 - inner, 100 - inner); path.LineTo(inner, 100 - inner); path.Close();
    }

    private static (byte ring, byte center) FillThroughClip(SKPathFillType fillType)
    {
        using var bmp = new SKBitmap(100, 100);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(255, 255, 255, 255));
        using var clip = new SKPath { FillType = fillType };
        AddNestedRects(clip, 10, 30);
        canvas.Save();
        canvas.ClipPath(clip);
        using var paint = new SKPaint { Color = new SKColor(0, 0, 0, 255), Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(0, 0, 100, 100), paint);
        canvas.Restore();
        canvas.Dispose(); // 触发 flush
        var r = bmp.GetPixel(15, 15); // 内外矩形之间的环带
        var c = bmp.GetPixel(50, 50); // 内矩形中心
        return (r.Red, c.Red);
    }

    [Fact]
    public void SkCanvas_ClipPath_EvenOdd_LeavesInnerHoleUnclipped()
    {
        var evenOdd = FillThroughClip(SKPathFillType.EvenOdd);
        Assert.True(evenOdd.ring < 60, $"偶奇裁剪环带应被绘黑，实测 R={evenOdd.ring}");
        Assert.True(evenOdd.center > 200, $"偶奇裁剪内孔不应被绘制（应保持白底），实测 R={evenOdd.center}");

        var winding = FillThroughClip(SKPathFillType.Winding);
        Assert.True(winding.ring < 60, $"非零裁剪环带应被绘黑，实测 R={winding.ring}");
        Assert.True(winding.center < 60, $"非零裁剪内孔应被绘制（实心裁剪），实测 R={winding.center}");
    }

    private static string BuildVerticalOfd(string textObjectAttrs)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_edge_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "vert_" + Guid.NewGuid().ToString("N") + ".ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 120 60</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Res><Fonts><Font ID=\"5\" FontName=\"SimSun\" FamilyName=\"SimSun\"/></Fonts></Res>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 120 60</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<TextObject ID=\"4\" Boundary=\"0 0 40 120\" Font=\"5\" Size=\"10\" ReadDirection=\"90\" " + textObjectAttrs + ">" +
                "<TextCode X=\"40\" Y=\"10\">中文字</TextCode></TextObject>" +
                "</Layer></Content></Page>"),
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

    private static (double px, double py, double w1, double vEm, double emPt) VerticalGeometry()
    {
        // 与 OwnPdfRenderer/DrawVerticalGlyph 同一套：系统思源黑体缺失时用内置思源 OTF 兜底
        byte[] bytes = OwnPdfFontRegistry.LoadSystemFont("SimSun")
                       ?? OwnPdfFontRegistry.LoadBuiltinFont(false)!;
        var reader = TrueTypeReader.Parse(bytes);
        Assert.True(reader.TryGetGlyph('中', out int gid));
        double emPt = 10.0 * 72.0 / 25.4;
        double px = 45.0 * 72.0 / 25.4; // cell 中心 x：X(40)+em/2
        double py = (60.0 - 15.0) * 72.0 / 25.4; // cell 中心 y（PDF 原点左下）
        double w1 = reader.GetAdvanceWidth1000(gid) / 1000.0;
        double vEm = -(reader.Ascender + reader.Descender)
                     / (2.0 * (reader.UnitsPerEm > 0 ? reader.UnitsPerEm : 1000));
        return (px, py, w1, vEm, emPt);
    }

    private static UglyToad.PdfPig.Content.Letter FirstZhong(string ofdPath)
    {
        using var ms = new MemoryStream();
        using (var exp = new NativePdfExporter(ofdPath))
        {
            exp.Options.PdfTextAsPath = false;
            exp.Export(ms);
        }
        var pdfPath = Path.Combine(Path.GetTempPath(), "netofd_edge_tests", "v_" + Guid.NewGuid().ToString("N") + ".pdf");
        File.WriteAllBytes(pdfPath, ms.ToArray());
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
            var letter = doc.GetPages().First().Letters.FirstOrDefault(l => l.Value == "中");
            Assert.NotNull(letter);
            return letter!;
        }
        finally { File.Delete(pdfPath); }
    }

    [Fact]
    public void NativePdf_VerticalText_BaselineAnchoredAtCellCenter()
    {
        var (px, py, w1, vEm, emPt) = VerticalGeometry();
        var ofd = BuildVerticalOfd("");
        var letter = FirstZhong(ofd);

        double expectX = px - w1 * 0.5 * emPt;
        double expectY = py + vEm * emPt;
        Assert.InRange(letter.StartBaseLine.X, expectX - 1.5, expectX + 1.5);
        Assert.InRange(letter.StartBaseLine.Y, expectY - 1.5, expectY + 1.5);
    }

    [Fact]
    public void NativePdf_VerticalText_HScale_ScalesOffsetWithMatrix()
    {
        var (px, py, w1, vEm, emPt) = VerticalGeometry();
        var ofd = BuildVerticalOfd("HScale=\"0.5\"");
        var letter = FirstZhong(ofd);

        // HScale=0.5：字形横向压缩，字身框中心补偿量也按 a=hscale 缩放
        double expectX = px - 0.5 * w1 * 0.5 * emPt;
        double expectY = py + vEm * emPt;
        Assert.InRange(letter.StartBaseLine.X, expectX - 1.5, expectX + 1.5);
        Assert.InRange(letter.StartBaseLine.Y, expectY - 1.5, expectY + 1.5);
    }
}
