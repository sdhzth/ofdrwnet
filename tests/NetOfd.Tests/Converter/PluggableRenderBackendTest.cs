using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>K1：可插拔渲染后端、RasterPage 中间表示与注册机制。</summary>
public class PluggableRenderBackendTest
{
    [Fact]
    public void Registry_RegistersDefault_RejectsDuplicate_UnknownThrows()
    {
        DefaultRenderBackends.Register(); // 幂等
        var b = RenderBackendRegistry.Create(RenderBackendNames.Default);
        Assert.NotNull(b.Raster);
        Assert.NotNull(b.Compiler);
        Assert.NotNull(b.Scene);
        Assert.Equal(RenderBackendNames.ManagedRaster, b.Raster!.Name); // 默认后端已切换为纯托管自研
        Assert.False(RenderBackendRegistry.TryRegister(RenderBackendNames.Default, DefaultRenderBackends.Create));
        Assert.Throws<KeyNotFoundException>(() => RenderBackendRegistry.Create("no-such-backend"));
        Assert.True(RenderBackendRegistry.Infos().ContainsKey(RenderBackendNames.Default));
    }

    [Fact]
    public void RasterMatrix_ConcatAndTransform()
    {
        var m = RasterMatrix.Translate(10, 20).Concat(RasterMatrix.Scale(2, 3));
        var p = m.Transform(new RasterPoint(1, 1));
        Assert.Equal(12, p.X);
        Assert.Equal(23, p.Y);
    }

    [Fact]
    public void DefaultBackend_RendersFilledPath()
    {
        var page = new RasterPage
        {
            Width = 10, Height = 10, Dpi = 25.4, // 1px/mm → 10×10
            Commands = new[]
            {
                new RasterCommand
                {
                    Path = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(2, 2)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(8, 2)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(8, 8)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(2, 8)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(255, 0, 0, 255)),
                }
            }
        };
        var backend = new DefaultRasterBackend();
        var bmp = backend.Render(page);
        Assert.NotNull(bmp);
        Assert.Equal(10, bmp!.Width);
        Assert.Equal(10, bmp.Height);
        Assert.Equal((byte)255, bmp.Pixels[(5 * 10 + 5) * 4]);     // 内部 BGRA：中心应为红色
        Assert.Equal((byte)0, bmp.Pixels[(5 * 10 + 5) * 4 + 1]);
        Assert.Equal((byte)0, bmp.Pixels[(0 * 10 + 0) * 4 + 3]);       // 边角透明
    }

    [Fact]
    public void RenderInto_RequiresMatchingTarget()
    {
        var backend = new DefaultRasterBackend();
        var page = new RasterPage { Width = 2, Height = 2, Dpi = 25.4 };
        Assert.False(backend.RenderInto(page, new RasterBitmap(1, 1)));
        var target = new RasterBitmap(2, 2);
        Assert.True(backend.RenderInto(page, target));
        Assert.All(target.Pixels, p => Assert.Equal(0, p));
    }

    [Fact]
    public void Scene_IsRepeatable()
    {
        var page = new RasterPage { Width = 2, Height = 2, Dpi = 25.4 };
        var backend = new DefaultRasterBackend();
        var scene = backend.Prepare(page, RasterColorSpace.Default);
        var a = scene.Render();
        var b = scene.Render();
        Assert.NotSame(a, b);
        Assert.Equal(a.Pixels, b.Pixels);
    }

    [Fact]
    public void Facade_CompilesAndRendersRealOfdPage()
    {
        var src = Path.Combine(Path.GetTempPath(), "netofd_k1_" + Guid.NewGuid().ToString("N") + ".ofd");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd"), src, true);
        try
        {
            using var reader = new OFDReader(src);
            var page = reader.GetPage(0)!;
            var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
            var source = new DefaultPageCompiler.PageSource(page, reader.GetResourceManager(), w, h);
            var bmp = OfdRendererFacade.Render(source, OfdRendererFacade.Backends(), dpi: 72);
            Assert.NotNull(bmp);
            Assert.True(bmp!.Width > 0 && bmp.Height > 0);
        }
        finally { File.Delete(src); }
    }
}
