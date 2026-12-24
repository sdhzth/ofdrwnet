using NetOfd.Converter.ManagedSkia;
using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P2-B：文字→自研字体轮廓→自研光栅化，全链路不接触 SKTypeface。
/// </summary>
public class ManagedFontRasterTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_managed_font_tests", name);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ManagedFontBackend_ProducesRealGlyphOutlines()
    {
        var fonts = new ManagedFontBackend();
        var run = fonts.Shape(new FontKey("Sans", 0), "电子病历", 4);
        Assert.NotNull(run);
        Assert.Equal(4, run!.Glyphs.Count);
        int totalPoints = run.Glyphs.Sum(g => g.Segments.Count);
        Assert.True(totalPoints > 20, $"字形轮廓点过少：{totalPoints}（退化成包围盒？）");
        Assert.All(run.Glyphs, g => Assert.True(g.Advance > 0));
    }

    [Fact]
    public void ManagedFontBackend_ShapedGlyphs_RasterizeByManagedBackend()
    {
        var fonts = new ManagedFontBackend();
        var run = fonts.Shape(new FontKey("Sans", 0), "A", 20)!;
        var cmds = run.Glyphs.Select(g => new RasterCommand
        {
            Path = g.Segments,
            Paint = new RasterPaint(new RasterColor(0, 0, 0, 255)),
            Transform = RasterMatrix.Translate(2, 24),
        }).ToArray();
        var page = new RasterPage { Width = 30, Height = 30, Dpi = 25.4, Commands = cmds };
        var bmp = new ManagedRasterBackend().Render(page);
        Assert.NotNull(bmp);
        int opaque = 0;
        for (int i = 3; i < bmp!.Pixels.Length; i += 4)
            if (bmp.Pixels[i] > 0) opaque++;
        Assert.True(opaque > 20, $"字形栅格化后不透明像素过少：{opaque}");
    }

    [Fact]
    public void ManagedAllBackend_RegisteredAndUsesManagedFontAndCompiler()
    {
        DefaultRenderBackends.RegisterManagedAll();
        var b = RenderBackendRegistry.Create(DefaultRenderBackends.ManagedAll);
        Assert.IsType<ManagedRasterBackend>(b.Raster);
        Assert.IsType<GraphicLevelCompiler>(b.Compiler);
        Assert.IsType<ManagedFontBackend>(b.Fonts);
        Assert.IsType<ManagedSvgBackend>(b.Svg);
        Assert.Equal("managed-font", b.Fonts!.Name);
    }

    [Fact]
    public void ManagedAllBackend_RendersChineseTextEndToEnd()
    {
        DefaultRenderBackends.RegisterManagedAll();
        var dir = TempDir("e2e");
        string ofd = Path.Combine(dir, "src.ofd");
        using (var doc = new OFDDoc(ofd))
        {
            doc.AddPage();
            doc.CreateDrawContext(new STBox(0, 0, 100, 50)).FillText("电子病历", 10, 20);
        }
        using var reader = new OFDReader(ofd);
        var page = reader.GetPage(0)!;
        var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
        var source = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h,
            new ConverterOptions { PPM = 8 });
        var backends = RenderBackendRegistry.Create(DefaultRenderBackends.ManagedAll);
        using var bmp = OfdRendererFacade.Render(source, backends, dpi: 8 * 25.4);
        Assert.NotNull(bmp);
        int opaque = 0;
        for (int y = 0; y < bmp!.Height; y++)
        for (int x = 0; x < bmp.Width; x++)
            if (bmp.GetPixel(x, y).Alpha > 0) opaque++;
        Assert.True(opaque > 50, $"端到端文字渲染不透明像素过少：{opaque}");
    }
}
