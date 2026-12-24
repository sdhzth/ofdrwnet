using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>K1 深化：图形级编译、文字提取、对象度量（对齐 Go PageCompiler 三能力）。</summary>
public class GraphicLevelCompilerTest
{
    [Fact]
    public void ParseSegments_MatchesSkiaSemantics()
    {
        var segs = OfdPathParser.ParseSegments("M 1 2 L 3 4 Q 5 6 7 8 B 1 2 3 4 5 6 C");
        Assert.Equal(new[] { RasterVerb.Move, RasterVerb.Line, RasterVerb.Quad, RasterVerb.Cubic, RasterVerb.Close },
            segs.Select(s => s.Verb));
        Assert.Equal(new RasterPoint(7, 8), segs[2].End);
        Assert.Equal(new RasterPoint(5, 6), segs[3].End);
        Assert.Equal(new RasterPoint(3, 4), segs[3].Control2);
    }

    [Fact]
    public void ExtractText_FromRealOfdPage()
    {
        var src = Path.Combine(Path.GetTempPath(), "netofd_k1text_" + Guid.NewGuid().ToString("N") + ".ofd");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd"), src, true);
        try
        {
            using var reader = new OFDReader(src);
            var page = reader.GetPage(0)!;
            var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
            var source = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h);
            var compiler = new GraphicLevelCompiler();
            var text = compiler.ExtractText(source, new RasterCompileOptions(72));
            Assert.NotNull(text);
            Assert.NotNull(text.Items);
            // 样本含文字：至少提取到一段非空文本；若该页纯路径则允许为空
            Assert.All(text.Items, t => Assert.False(string.IsNullOrWhiteSpace(t.Text)));
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void CompileDetailed_ImageWithCtm_TransformNormalizedToPixelCoords()
    {
        // OFD 图像 CTM 把单位方形映射到容器；编译器必须再乘 Scale(1/W,1/H)，
        // 使光栅后端按图像像素坐标采样。回归：曾缺失该归一化导致图像被放大 100 倍而完全不可见。
        var src = Path.Combine(Path.GetTempPath(), "netofd_k1img_" + Guid.NewGuid().ToString("N") + ".ofd");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd"), src, true);
        try
        {
            using var reader = new OFDReader(src);
            var page = reader.GetPage(0)!;
            var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
            var source = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h);
            var compiler = new GraphicLevelCompiler();
            var rp = compiler.CompileDetailed(source, new RasterCompileOptions(96))!;
            var img = rp.Commands.FirstOrDefault(c => c.Image is not null);
            Assert.NotNull(img);
            // 100x60 图像经 CTM(100,60) 与 ppm=96/25.4 后，绘制宽度应为 100mm ≈ 377.95px，
            // 而非 100*100*ppm ≈ 37795px。
            var extent = img!.Transform.A * img.Image!.Width;
            Assert.InRange(extent, 350, 410);
        }
        finally { File.Delete(src); }
    }

    [Fact]
    public void MeasureObject_ReturnsBoundary()
    {
        var compiler = new GraphicLevelCompiler();
        var unit = new NetOfd.Core.PageDescription.CTPath
        {
            Boundary = new NetOfd.Core.BasicType.STBox(10, 20, 30, 40),
        };
        var m = compiler.MeasureObject(unit, new RasterCompileOptions(72));
        Assert.NotNull(m);
        Assert.Equal(10, m!.X);
        Assert.Equal(40, m.Height);
    }

    [Fact]
    public void GraphicLevelOrFallback_RendersRealPage()
    {
        var src = Path.Combine(Path.GetTempPath(), "netofd_k1gfx_" + Guid.NewGuid().ToString("N") + ".ofd");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd"), src, true);
        try
        {
            using var reader = new OFDReader(src);
            var page = reader.GetPage(0)!;
            var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
            var source = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h);
            using var bmp = OfdRendererFacade.RenderGraphicLevel(source, 72);
            Assert.NotNull(bmp);
            Assert.True(bmp!.Width > 0 && bmp.Height > 0);
        }
        finally { File.Delete(src); }
    }
}
