using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P1-API：字体后端自研——真实字形轮廓编译，替换包围盒近似。</summary>
public class FontBackendTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_font_backend_tests", name);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeOfd(string dir)
    {
        string ofd = Path.Combine(dir, "src.ofd");
        using var doc = new OFDDoc(ofd);
        doc.AddPage();
        doc.CreateDrawContext(new STBox(0, 0, 210, 297)).FillText("OFD 字体后端", 10, 50);
        return ofd;
    }

    private sealed class FakeFontBackend : IFontBackend
    {
        public string Name => "fake-font";
        public GlyphRun? Shape(FontKey key, string text, double sizeMm)
            => new(new[] { new GlyphOutline(new[] { new RasterSegment(RasterVerb.Move, new RasterPoint(1, 2)) }, 3.5) });
    }

    [Fact]
    public void Shape_ReturnsRealGlyphOutlines_WithAdvance()
    {
        var backend = new SkiaFontBackend();
        var run = backend.Shape(new FontKey("Sans"), "OFD中文", 4.0);
        Assert.NotNull(run);
        Assert.Equal(5, run!.Glyphs.Count); // O / F / D / 中 / 文
        Assert.All(run.Glyphs, g => Assert.True(g.Advance > 0));
        var complex = run.Glyphs.Count(g => g.Segments.Count(s => s.Verb is RasterVerb.Quad or RasterVerb.Cubic) > 0);
        Assert.True(complex >= 2, $"应至少 2 个字形含曲线段，实际 {complex}");
    }

    [Fact]
    public void Shape_EmptyOrInvalid_ReturnsNull()
    {
        var backend = new SkiaFontBackend();
        Assert.Null(backend.Shape(new FontKey("Sans"), "", 4));
        Assert.Null(backend.Shape(new FontKey("Sans"), "A", 0));
    }

    [Fact]
    public void FromSkPath_ConvertsConicAndQuad()
    {
        using var path = new SKPath();
        path.MoveTo(0, 0);
        path.ConicTo(50, 0, 50, 50, 0.7071f); // 圆弧
        path.QuadTo(80, 80, 100, 0);
        path.LineTo(120, 0);
        path.Close();
        var segs = SkiaFontBackend.FromSkPath(path);
        Assert.Contains(segs, s => s.Verb == RasterVerb.Move);
        Assert.Contains(segs, s => s.Verb == RasterVerb.Quad);
        Assert.Contains(segs, s => s.Verb == RasterVerb.Line);
        Assert.Contains(segs, s => s.Verb == RasterVerb.Close);
    }

    [Fact]
    public void DefaultBackends_ExposeFonts()
    {
        DefaultRenderBackends.Register();
        var b = RenderBackendRegistry.Create(RenderBackendNames.Default);
        Assert.NotNull(b.Fonts);
        Assert.True(b.Info().CanShapeFonts);
        Assert.Equal("managed-font", b.Info().Fonts); // 默认后端已切换为纯托管自研
    }

    [Fact]
    public void Compiler_WithFontBackend_ProducesRealGlyphs_AndCustomBackendInjectable()
    {
        var dir = TempDir("compile");
        var ofd = MakeOfd(dir);
        using var reader = new OFDReader(ofd);
        var page = reader.GetPage(0)!;
        var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
        var src = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h);
        var opts = new RasterCompileOptions(96);

        var box = new GraphicLevelCompiler().CompileDetailed(src, opts)!;
        var real = new GraphicLevelCompiler(new SkiaFontBackend()).CompileDetailed(src, opts)!;
        Assert.NotNull(box);
        Assert.NotNull(real);
        Assert.True(real.Commands.Count > box.Commands.Count * 3,
            $"真实字形段数应远多于包围盒：box={box.Commands.Count}, real={real.Commands.Count}, " +
            $"NETOFD_FONTS={Environment.GetEnvironmentVariable("NETOFD_FONTS")}, " +
            $"shape={new SkiaFontBackend().Shape(new FontKey("SimSun"), "OFD 字体后端", 1.0)?.Glyphs.Sum(g => g.Segments.Count)}");
        Assert.All(real.Commands, c => Assert.NotEmpty(c.Path!));

        var fake = new GraphicLevelCompiler(new FakeFontBackend()).CompileDetailed(src, opts)!;
        // 第 0 条命令是整页背景填充；真实图元从第 1 条开始。
        Assert.All(fake.Commands.Skip(1), c => Assert.Single(c.Path!));
        Assert.Equal(new RasterPoint(1, 2), fake.Commands[1].Path![0].End);
    }

    [Fact]
    public void VectorEps_WithFontBackend_OutputsManyCurveSegments()
    {
        var dir = TempDir("eps");
        var ofd = MakeOfd(dir);
        string outEps = Path.Combine(dir, "out.eps");
        using var exporter = EpsExporter.CreateVector(ofd, outEps);
        exporter.Export(0);
        string ps = File.ReadAllText(outEps);
        Assert.Contains("curveto", ps);
        Assert.Contains("moveto", ps);
        Assert.True(ps.Split("curveto").Length > 20, "真实字形应产生大量曲线段");
    }
}
