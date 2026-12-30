using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.Rendering;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P2-API MeasureOptions / Contours 专项（对齐 Go MeasureObject 语义）。</summary>
public class MeasureOptionsTest
{
    private static CTPath MakeRect(double x, double y, double w, double h, string? ctm = null)
    {
        var p = new CTPath { Boundary = new STBox(x, y, w, h) };
        if (ctm is not null) p.CTM = STArray.Parse(ctm);
        return p;
    }

    private static readonly RasterCompileOptions Compile = new();

    [Fact]
    public void Default_MatchesOriginalBoundary()
    {
        var c = new GraphicLevelCompiler();
        var rect = MakeRect(10, 20, 30, 40);
        var m = c.MeasureObject(rect, Compile);
        Assert.NotNull(m);
        Assert.Equal(10, m!.X, 6);
        Assert.Equal(20, m.Y, 6);
        Assert.Equal(30, m.Width, 6);
        Assert.Equal(40, m.Height, 6);
        Assert.Null(m.Contours);
    }

    [Fact]
    public void ParentTransform_TranslatesAndScales()
    {
        var c = new GraphicLevelCompiler();
        var rect = MakeRect(10, 20, 5, 5);
        // 先平移 (100, 200)，再缩放 2 倍
        var m = c.MeasureObject(rect, Compile,
            new MeasureOptions(Parent: new RasterMatrix(2, 0, 0, 2, 100, 200)));
        Assert.NotNull(m);
        Assert.Equal(120, m!.X, 6);
        Assert.Equal(240, m.Y, 6);
        Assert.Equal(10, m.Width, 6);
        Assert.Equal(10, m.Height, 6);
    }

    [Fact]
    public void BoundaryInCTM_AppliesOwnCTM()
    {
        var c = new GraphicLevelCompiler();
        // 自身 CTM 平移 (50, 60)
        var rect = MakeRect(10, 20, 5, 5, "1 0 0 1 50 60");
        var without = c.MeasureObject(rect, Compile,
            new MeasureOptions(BoundaryInCTM: false));
        Assert.Equal(10, without!.X, 6);
        Assert.Equal(20, without.Y, 6);

        var with = c.MeasureObject(rect, Compile,
            new MeasureOptions(BoundaryInCTM: true));
        Assert.Equal(60, with!.X, 6);
        Assert.Equal(80, with.Y, 6);
        Assert.Equal(5, with.Width, 6);
        Assert.Equal(5, with.Height, 6);
    }

    [Fact]
    public void Clip_IntersectsBoundsAndCollectsContours()
    {
        var c = new GraphicLevelCompiler();
        var rect = MakeRect(0, 0, 100, 100);
        var clip = new[]
        {
            new RasterPoint(20, 10), new RasterPoint(80, 10),
            new RasterPoint(80, 60), new RasterPoint(20, 60),
        };
        var m = c.MeasureObject(rect, Compile,
            new MeasureOptions(Clip: clip, Contours: true));
        Assert.NotNull(m);
        Assert.Equal(20, m!.X, 6);
        Assert.Equal(10, m.Y, 6);
        Assert.Equal(60, m.Width, 6);
        Assert.Equal(50, m.Height, 6);
        var contour = Assert.Single(m.Contours!);
        Assert.Equal(4, contour.Points.Count);
        // 顶点应落在裁剪矩形角上
        Assert.Contains(contour.Points, p => Math.Abs(p.X - 20) < 1e-6 && Math.Abs(p.Y - 10) < 1e-6);
        Assert.Contains(contour.Points, p => Math.Abs(p.X - 80) < 1e-6 && Math.Abs(p.Y - 60) < 1e-6);
    }

    [Fact]
    public void NonConvexOrDisjointClip_ReturnsNullWhenFullyClipped()
    {
        var c = new GraphicLevelCompiler();
        var rect = MakeRect(0, 0, 10, 10);
        var clip = new[]
        {
            new RasterPoint(100, 100), new RasterPoint(120, 100),
            new RasterPoint(120, 120), new RasterPoint(100, 120),
        };
        Assert.Null(c.MeasureObject(rect, Compile, new MeasureOptions(Clip: clip, Contours: true)));
    }
}
