using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P1-API：自研矢量 EPS 后端——原生 PS 路径/文字/渐变输出，复杂页面回退位图。</summary>
public class VectorEpsBackendTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_vector_eps_tests", name);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeOfd(string dir)
    {
        string ofd = Path.Combine(dir, "src.ofd");
        using var doc = new OFDDoc(ofd);
        doc.AddPage();
        doc.CreateDrawContext(new STBox(0, 0, 210, 297)).FillText("矢量 EPS", 10, 50);
        return ofd;
    }

    [Fact]
    public void Writer_PathCommands_ProduceVectorOperators()
    {
        var page = new RasterPage
        {
            Width = 100, Height = 100, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Path = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(10, 10)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(90, 10)),
                        new RasterSegment(RasterVerb.Quad, new RasterPoint(70, 90), new RasterPoint(90, 70)),
                        new RasterSegment(RasterVerb.Cubic, new RasterPoint(30, 70), new RasterPoint(10, 90), new RasterPoint(30, 90)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(255, 0, 0, 255)),
                }
            }
        };
        using var ms = new MemoryStream();
        VectorEpsWriter.Write(page, ms);
        string ps = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.StartsWith("%!PS-Adobe-3.0 EPSF-3.0", ps);
        Assert.Contains("%%LanguageLevel: 3", ps);
        Assert.Contains("10 10 moveto", ps);
        Assert.Contains("curveto", ps);
        Assert.Contains("closepath", ps);
        Assert.Contains("1 0 0 setrgbcolor", ps);
        Assert.Contains("fill", ps);
        Assert.Contains("%%EOF", ps);
        Assert.DoesNotContain("ASCII85Decode filter image", ps);
    }

    [Fact]
    public void Writer_AxialGradient_UsesShfill()
    {
        var page = new RasterPage
        {
            Width = 50, Height = 50, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Path = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(0, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(50, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(50, 50)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(0, 0, 0, 255), new RasterGradient(
                        RasterGradientKind.Axial,
                        new[] { new RasterStop(new RasterColor(255, 0, 0, 255), 0), new RasterStop(new RasterColor(0, 0, 255, 255), 1) },
                        new RasterPoint(0, 0), new RasterPoint(50, 0))),
                }
            }
        };
        using var ms = new MemoryStream();
        VectorEpsWriter.Write(page, ms);
        string ps = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.Contains("/ShadingType 2", ps);
        Assert.Contains("shfill", ps);
        Assert.Contains("/FunctionType 3", ps);
    }

    [Fact]
    public void CanWrite_RejectsMeshGradient()
    {
        var page = new RasterPage
        {
            Commands = new[]
            {
                new RasterCommand
                {
                    Paint = new RasterPaint(new RasterColor(0, 0, 0, 255),
                        new RasterGradient(RasterGradientKind.Mesh, Array.Empty<RasterStop>())),
                }
            }
        };
        Assert.False(VectorEpsWriter.CanWrite(page));
    }

    [Fact]
    public void Exporter_CreateVector_UsesVectorBackend_OrFallsBack()
    {
        var dir = TempDir("export");
        var ofd = MakeOfd(dir);
        string outEps = Path.Combine(dir, "out.eps");
        using var exporter = EpsExporter.CreateVector(ofd, outEps);
        exporter.Export(0);
        string ps = File.ReadAllText(outEps);
        Assert.StartsWith("%!PS-Adobe-3.0 EPSF-3.0", ps);
        // 简单页面应走原生 PS；若页面被编译器判为复杂，则退化为位图 EPS（仍为合法 EPS）
        Assert.True(ps.Contains("moveto") && (ps.Contains("fill") || ps.Contains("stroke")),
            ps.Length > 600 ? ps.Substring(0, 600) : ps);
    }

    [Fact]
    public void Registry_VectorEps_ProvidesVectorBackend()
    {
        DefaultRenderBackends.RegisterVector();
        var b = RenderBackendRegistry.Create(DefaultRenderBackends.VectorEps);
        Assert.NotNull(b.Eps);
        Assert.Equal("vector-eps", b.Eps!.Name);
        Assert.Equal("vector-eps", b.Info().Eps);
        Assert.True(b.Info().CanRenderEps);
    }
}
