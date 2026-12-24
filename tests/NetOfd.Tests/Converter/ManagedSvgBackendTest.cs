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
}
