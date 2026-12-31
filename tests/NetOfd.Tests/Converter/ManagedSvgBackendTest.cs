using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1：自研 SVG 后端（绕开 SKSvgCanvas）+ 纯 BCL PNG 编码器。
/// </summary>
public class ManagedSvgBackendTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_managed_svg_tests", name);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeOfd(string dir)
    {
        string ofd = Path.Combine(dir, "src.ofd");
        using (var doc = new OFDDoc(ofd))
        {
            doc.AddPage();
            doc.CreateDrawContext(new STBox(0, 0, 100, 100)).FillText("Managed SVG", 10, 50);
        }
        return ofd;
    }

    private static RasterPage SimplePage() => new()
    {
        Width = 10, Height = 10, Dpi = 25.4,
        Commands = new[]
        {
            new RasterCommand
            {
                Path = new[]
                {
                    new RasterSegment(RasterVerb.Move, new RasterPoint(1, 1)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(9, 1)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(9, 9)),
                    new RasterSegment(RasterVerb.Close, default),
                },
                Paint = new RasterPaint(new RasterColor(255, 0, 0, 255), new RasterGradient(
                    RasterGradientKind.Axial,
                    new[]
                    {
                        new RasterStop(new RasterColor(255, 0, 0, 255), 0),
                        new RasterStop(new RasterColor(0, 0, 255, 255), 1),
                    }, new RasterPoint(1, 1), new RasterPoint(9, 1))),
            }
        }
    };

    [Fact]
    public void PngEncoder_ProducesPngDecodableAndPixelExact()
    {
        var pixels = new byte[2 * 1 * 4];
        pixels[0] = 255; pixels[3] = 255;              // 红
        pixels[4] = 12; pixels[5] = 34; pixels[6] = 56; pixels[7] = 255;
        var bmp = new RasterBitmap(2, 1, pixels);
        var png = ManagedPngEncoder.Encode(bmp);
        Assert.Equal(new byte[] { 137, 80, 78, 71 }, png.Take(4));
        using var decoded = SKBitmap.Decode(png);
        Assert.NotNull(decoded);
        Assert.Equal(2, decoded!.Width);
        Assert.Equal(255, decoded.GetPixel(0, 0).Red);
        Assert.Equal(0, decoded.GetPixel(0, 0).Green);
        Assert.Equal(12, decoded.GetPixel(1, 0).Red);
        Assert.Equal(56, decoded.GetPixel(1, 0).Blue);
    }

    [Fact]
    public void SvgWriter_EmitsValidSvgWithGradientPath()
    {
        string svg = ManagedSvgWriter.Write(SimplePage());
        var doc = XDocument.Parse(svg);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal("svg", doc.Root!.Name.LocalName);
        Assert.Equal("10", doc.Root.Attribute("width")!.Value);
        Assert.Single(doc.Descendants(ns + "linearGradient"));
        Assert.Single(doc.Descendants(ns + "path"));
        Assert.Contains("fill=\"url(#grad", svg);
    }

    [Fact]
    public void SvgWriter_HandlesImageAndClip()
    {
        var imgPixels = new byte[1]; // 用 1x1 占位，PNG 编码器会按 Width*Height*4 读取，故用完整 RGBA
        imgPixels = new byte[4];
        imgPixels[0] = 255; imgPixels[3] = 255;
        var page = new RasterPage
        {
            Width = 10, Height = 10, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Image = new RasterBitmap(1, 1, imgPixels),
                    Transform = RasterMatrix.Scale(2, 2),
                    Clip = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(0, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(2, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(2, 2)),
                        new RasterSegment(RasterVerb.Close, default),
                    }
                }
            }
        };
        string svg = ManagedSvgWriter.Write(page);
        Assert.Contains("<image", svg);
        Assert.Contains("data:image/png;base64,", svg);
        Assert.Contains("<clipPath", svg);
        XDocument.Parse(svg); // 合法 XML
    }

    [Fact]
    public void ManagedSvgBackend_RegisteredAndRendersRealOfd()
    {
        DefaultRenderBackends.RegisterManagedSvg();
        var b = RenderBackendRegistry.Create(DefaultRenderBackends.ManagedSvg);
        Assert.Equal(DefaultRenderBackends.ManagedSvg, b.Svg!.Name);
        Assert.IsType<ManagedSvgBackend>(b.Svg);

        var dir = TempDir("e2e");
        var ofd = MakeOfd(dir);
        using var reader = new OFDReader(ofd);
        var page = reader.GetPage(0)!;
        var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
        var source = new SvgRenderSource(page, reader.GetResourceManager(), w, h, Context: reader);
        using var writer = new StringWriter();
        var resources = OfdRendererFacade.RenderSvg(source, writer, RenderBackendRegistry.Create(DefaultRenderBackends.ManagedSvg));
        string svg = writer.ToString();
        Assert.Contains("<svg", svg);
        Assert.Contains("</svg>", svg);
        Assert.Empty(resources.Files);
        XDocument.Parse(svg);
    }

    [Fact]
    public void ManagedSvgBackend_DocumentSizeMatchesDefaultBackend()
    {
        DefaultRenderBackends.Register();
        DefaultRenderBackends.RegisterManagedSvg();
        var dir = TempDir("size");
        var ofd = MakeOfd(dir);
        using var reader = new OFDReader(ofd);
        var page = reader.GetPage(0)!;
        var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
        var source = new SvgRenderSource(page, reader.GetResourceManager(), w, h, Context: reader);
        using var d = new StringWriter();
        OfdRendererFacade.RenderSvg(source, d, RenderBackendRegistry.Create(RenderBackendNames.Default));
        using var m = new StringWriter();
        OfdRendererFacade.RenderSvg(source, m, RenderBackendRegistry.Create(DefaultRenderBackends.ManagedSvg));
        var ds = XDocument.Parse(d.ToString()).Root!;
        var ms = XDocument.Parse(m.ToString()).Root!;
        Assert.Equal(ds.Attribute("width")!.Value, ms.Attribute("width")!.Value);
        Assert.Equal(ds.Attribute("height")!.Value, ms.Attribute("height")!.Value);
    }

    [Fact]
    public void SvgWriter_StrokeOnlyCommand_EmitsFillNone()
    {
        // SkCanvas.DrawPath 对 FillAndStroke 拆成 fill-only + stroke-only 两条命令；
        // 后者若被写成实心填充会覆盖下层内容（intro 第 7 页黑底白字被填白实证）。
        var page = new RasterPage
        {
            Width = 10, Height = 10, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Path = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(1, 1)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(9, 1)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(9, 9)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(255, 255, 255, 255)),
                    Stroke = new StrokeOptions(1.0, new RasterPaint(new RasterColor(255, 255, 255, 255))),
                }
            }
        };
        string svg = ManagedSvgWriter.Write(page);
        var path = XDocument.Parse(svg).Descendants(XNamespace.Get("http://www.w3.org/2000/svg") + "path").Single();
        Assert.Equal("none", path.Attribute("fill")!.Value);
        Assert.Equal("#ffffff", path.Attribute("stroke")!.Value);
    }

    [Fact]
    public void SvgWriter_ImageClip_IsInverseTransformedToLocalCoords()
    {
        // SVG 的 clip-path 作用在元素局部坐标系（transform 之前）。
        // 设备坐标 clip 必须乘 m.Inverse() 才与 <use transform="matrix(...)"> 对齐，
        // 否则 4 张图被裁掉 3 张（intro 第 31 页实证）。
        var imgPixels = new byte[10 * 10 * 4];
        var m = new RasterMatrix(0.5, 0, 0, 0.5, 20, 30);
        var page = new RasterPage
        {
            Width = 100, Height = 100, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Image = new RasterBitmap(10, 10, imgPixels),
                    Transform = m,
                    ClipIsPixel = true,
                    Clip = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(20, 30)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(25, 30)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(25, 35)),
                        new RasterSegment(RasterVerb.Close, default),
                    }
                }
            }
        };
        string svg = ManagedSvgWriter.Write(page);
        var doc = XDocument.Parse(svg);
        XNamespace ns = "http://www.w3.org/2000/svg";
        var clipPath = doc.Descendants(ns + "clipPath").Single().Element(ns + "path")!.Attribute("d")!.Value;
        var use = doc.Descendants(ns + "use").Single();
        Assert.Contains("transform=\"matrix(0.5 0 0 0.5 20 30)\"", use.ToString());
        Assert.StartsWith("M0 0L10 0L10 10Z", clipPath);
    }

    [Fact]
    public void RasterMatrix_Inverse_RoundTrips()
    {
        var m = new RasterMatrix(0.666, 0.02, -0.015, 0.665, 170.457, 115.109);
        var p = new RasterPoint(283.897, 191.679);
        var local = m.Inverse().Transform(p);
        var back = m.Transform(local);
        Assert.Equal(p.X, back.X, 6);
        Assert.Equal(p.Y, back.Y, 6);
        Assert.Equal(RasterMatrix.Identity, new RasterMatrix(0, 0, 0, 0, 0, 0).Inverse());
    }
}
