using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Converter;
using NetOfd.Graphics2D;
using NetOfd.Graphics2D.AWT;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>
/// 渐变画刷契约测试：插值数学 + 写入 OFD 的真实 AxialShd/RadialShd 颜色簇与像素渲染。
/// </summary>
public class GradientPaintTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_gradient_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static XDocument ReadContent(string ofdPath)
    {
        var bytes = File.ReadAllBytes(ofdPath);
        using var ms = new MemoryStream(bytes);
        using var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read);
        var entry = za.Entries.First(e => e.FullName.EndsWith("Content.xml", StringComparison.Ordinal));
        using var s = entry.Open();
        using var buf = new MemoryStream();
        s.CopyTo(buf);
        return XDocument.Parse(System.Text.Encoding.UTF8.GetString(buf.ToArray()));
    }

    private static XElement? FindFillColor(XDocument content) =>
        content.Descendants().FirstOrDefault(e => e.Name.LocalName == "FillColor");

    [Fact]
    public void LinearGradient_EndpointsAndMidpoint()
    {
        var red = new OFDColor(255, 0, 0);
        var blue = new OFDColor(0, 0, 255);
        var g = new OFDLinearGradientPaint(
            new Point2D(0, 0), new Point2D(10, 0),
            new[] { red, blue }, new[] { 0f, 1f }, OFDLinearGradientPaint.NO_CYCLE);

        Assert.Equal(255, g.GetColor(0).R);
        Assert.Equal(0, g.GetColor(0).B);
        Assert.Equal(0, g.GetColor(1).R);
        Assert.Equal(255, g.GetColor(1).B);

        var mid = g.GetColor(0.5);
        Assert.InRange(mid.R, 120, 136);
        Assert.InRange(mid.B, 120, 136);
    }

    [Fact]
    public void LinearGradient_RepeatCycle_ShouldWrap()
    {
        var c0 = new OFDColor(0, 0, 0);
        var c1 = new OFDColor(200, 200, 200);
        var g = new OFDLinearGradientPaint(
            new Point2D(0, 0), new Point2D(1, 0),
            new[] { c0, c1 }, new[] { 0f, 1f }, OFDLinearGradientPaint.REPEAT);

        // t=1.25 → 回绕到 0.25
        var c = g.GetColor(1.25);
        Assert.InRange(c.R, 40, 60);
    }

    [Fact]
    public void RadialGradient_And_GradientPaint_Interpolation()
    {
        var a = new OFDColor(0, 0, 0);
        var b = new OFDColor(100, 100, 100);
        var rg = new OFDRadialGradientPaint(
            new Point2D(5, 5), 10, new Point2D(5, 5),
            new[] { a, b }, new[] { 0f, 1f }, OFDLinearGradientPaint.NO_CYCLE);
        Assert.Equal(50, rg.GetColor(0.5).R);

        var gp = new OFDGradientPaint(0, 0, a, 10, 0, b, cyclic: true);
        Assert.Equal(0, gp.GetColor(0).R);
        Assert.Equal(100, gp.GetColor(1).R);
        // Cyclic：t=1.5 反射回 0.5
        Assert.Equal(50, gp.GetColor(1.5).R);
    }

    [Fact]
    public void LinearGradient_ShouldWriteAxialShading()
    {
        var outPath = Path.Combine(OutDir(), "gradient_axial.ofd");
        using (var doc = OFDGraphicsDocument.Create(outPath))
        {
            using var g = doc.NewPage();
            var lg = new OFDLinearGradientPaint(
                new Point2D(0, 0), new Point2D(50, 0),
                new[] { new OFDColor(255, 0, 0), new OFDColor(128, 64, 32), new OFDColor(0, 0, 255) },
                new[] { 0f, 0.25f, 1f }, OFDLinearGradientPaint.NO_CYCLE);
            g.SetPaint(lg);
            g.FillRect(10, 10, 40, 20);
        }

        var fill = FindFillColor(ReadContent(outPath));
        Assert.NotNull(fill);
        Assert.Null(fill!.Attribute("Value")); // 渐变色不应写死纯色 Value
        var axial = fill.Elements().FirstOrDefault(e => e.Name.LocalName == "AxialShd");
        Assert.NotNull(axial);
        Assert.Equal("0 0", axial!.Attribute("StartPoint")?.Value);
        Assert.Equal("50 0", axial.Attribute("EndPoint")?.Value);
        Assert.Equal("Direct", axial.Attribute("MapType")?.Value);
        var segments = axial.Elements().Where(e => e.Name.LocalName == "Segment").ToList();
        Assert.Equal(3, segments.Count);
        Assert.Equal("0", segments[0].Attribute("Position")?.Value);
        Assert.Equal("0.25", segments[1].Attribute("Position")?.Value);
        Assert.Equal("1", segments[2].Attribute("Position")?.Value);
        Assert.Equal("255 0 0", segments[0].Elements().First(e => e.Name.LocalName == "Color").Attribute("Value")?.Value);
        Assert.Equal("0 0 255", segments[2].Elements().First(e => e.Name.LocalName == "Color").Attribute("Value")?.Value);
    }

    [Fact]
    public void RadialGradient_ShouldWriteRadialShading()
    {
        var outPath = Path.Combine(OutDir(), "gradient_radial.ofd");
        using (var doc = OFDGraphicsDocument.Create(outPath))
        {
            using var g = doc.NewPage();
            var rg = new OFDRadialGradientPaint(
                new Point2D(30, 20), 15, new Point2D(25, 18),
                new[] { new OFDColor(255, 255, 0), new OFDColor(0, 0, 255) },
                new[] { 0f, 1f }, OFDLinearGradientPaint.REFLECT);
            g.SetPaint(rg);
            g.FillOval(15, 5, 30, 30);
        }

        var fill = FindFillColor(ReadContent(outPath));
        Assert.NotNull(fill);
        Assert.Null(fill!.Attribute("Value"));
        var radial = fill.Elements().FirstOrDefault(e => e.Name.LocalName == "RadialShd");
        Assert.NotNull(radial);
        Assert.Equal("25 18", radial!.Attribute("StartPoint")?.Value);
        Assert.Equal("30 20", radial.Attribute("EndPoint")?.Value);
        Assert.Equal("0", radial.Attribute("StartRadius")?.Value);
        Assert.Equal("15", radial.Attribute("EndRadius")?.Value);
        Assert.Equal("Reflect", radial.Attribute("MapType")?.Value);
        Assert.Equal(2, radial.Elements().Where(e => e.Name.LocalName == "Segment").Count());
    }

    [Fact]
    public void SimpleGradientPaint_ShouldWriteAxialShadingWithReflect()
    {
        var outPath = Path.Combine(OutDir(), "gradient_simple.ofd");
        using (var doc = OFDGraphicsDocument.Create(outPath))
        {
            using var g = doc.NewPage();
            g.SetPaint(new OFDGradientPaint(0, 0, new OFDColor(0, 0, 0), 40, 0, new OFDColor(255, 255, 255), cyclic: true));
            g.FillRect(10, 10, 40, 20);
        }

        var axial = FindFillColor(ReadContent(outPath))?
            .Elements().FirstOrDefault(e => e.Name.LocalName == "AxialShd");
        Assert.NotNull(axial);
        Assert.Equal("Reflect", axial!.Attribute("MapType")?.Value);
        Assert.Equal("0 0", axial.Attribute("StartPoint")?.Value);
        Assert.Equal("40 0", axial.Attribute("EndPoint")?.Value);
        Assert.Equal(2, axial.Elements().Where(e => e.Name.LocalName == "Segment").Count());
    }

    [Fact]
    public void InvalidGradient_ShouldFallbackToMidpointSolidColor()
    {
        var outPath = Path.Combine(OutDir(), "gradient_fallback.ofd");
        using (var doc = OFDGraphicsDocument.Create(outPath))
        {
            using var g = doc.NewPage();
            // 起止点重合 → 无法构造合法轴向渐变，回退中点色
            g.SetPaint(new OFDLinearGradientPaint(
                new Point2D(10, 10), new Point2D(10, 10),
                new[] { new OFDColor(255, 0, 0), new OFDColor(0, 0, 255) },
                new[] { 0f, 1f }, OFDLinearGradientPaint.NO_CYCLE));
            g.FillRect(10, 10, 40, 20);
        }

        var fill = FindFillColor(ReadContent(outPath));
        Assert.NotNull(fill);
        Assert.NotNull(fill!.Attribute("Value"));
        Assert.DoesNotContain(fill.Elements(), e => e.Name.LocalName == "AxialShd");
    }

    [Fact]
    public void LinearGradient_ShouldRenderActualColorTransition()
    {
        var outPath = Path.Combine(OutDir(), "gradient_render.ofd");
        using (var doc = OFDGraphicsDocument.Create(outPath))
        {
            using var g = doc.NewPage();
            g.SetPaint(new OFDLinearGradientPaint(
                new Point2D(10, 10), new Point2D(50, 10),
                new[] { new OFDColor(255, 0, 0), new OFDColor(0, 0, 255) },
                new[] { 0f, 1f }, OFDLinearGradientPaint.NO_CYCLE));
            g.FillRect(10, 10, 40, 20);
        }

        var imgDir = Path.Combine(OutDir(), "gradient_render_png");
        var pngs = ConvertHelper.ToImage(outPath, imgDir, "png", 8);
        Assert.Single(pngs);
        using var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(File.ReadAllBytes(pngs[0]));
        Assert.NotNull(bmp);
        // ppm=8：矩形 x∈[80,400], y∈[80,240]，取中线上左右两点
        int y = 160;
        var left = bmp.GetPixel(100, y);
        var right = bmp.GetPixel(380, y);
        Assert.True(left.Red > 180 && left.Blue < 60, $"左侧应接近红色，实际 {left}");
        Assert.True(right.Blue > 180 && right.Red < 60, $"右侧应接近蓝色，实际 {right}");
    }
}
