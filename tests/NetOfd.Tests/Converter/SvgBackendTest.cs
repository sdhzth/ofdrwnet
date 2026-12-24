using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P1-API：SVG 后端接口化——默认行为不变、可注入替换、未配置显式失败。</summary>
public class SvgBackendTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_svg_backend_tests", name);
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
            doc.CreateDrawContext(new STBox(0, 0, 210, 297)).FillText("SVG backend", 10, 50);
        }
        return ofd;
    }

    private sealed class FakeSvgBackend : ISvgBackend
    {
        public string Name => "fake-svg";
        public int Calls;
        public SvgResources RenderSvg(SvgRenderSource source, TextWriter writer, SvgResourceMode mode)
        {
            Calls++;
            writer.Write("<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
            return SvgResources.Empty;
        }
    }

    [Fact]
    public void DefaultBackends_ExposeSvg()
    {
        DefaultRenderBackends.Register();
        var b = RenderBackendRegistry.Create(RenderBackendNames.Default);
        Assert.NotNull(b.Svg);
        Assert.Equal(DefaultRenderBackends.ManagedSvg, b.Svg!.Name); // 默认后端已切换为纯托管自研
        var info = b.Info();
        Assert.Equal(DefaultRenderBackends.ManagedSvg, info.Svg);
        Assert.True(info.CanRenderSvg);
    }

    [Fact]
    public void CustomBackend_ReplacesDefault_AndReceivesSource()
    {
        var dir = TempDir("replace");
        var ofd = MakeOfd(dir);
        var fake = new FakeSvgBackend();
        using var exporter = new SvgExporter(ofd, Path.Combine(dir, "out"), fake);
        exporter.Export();
        Assert.Equal(1, fake.Calls);
        var file = Path.Combine(Path.Combine(dir, "out"), "0.svg");
        Assert.True(File.Exists(file));
        Assert.Contains("<svg", File.ReadAllText(file));
    }

    [Fact]
    public void DefaultExporter_OutputMatchesMaker()
    {
        var dir = TempDir("default");
        var ofd = MakeOfd(dir);
        using var maker = new OfdSvgMaker(ofd);
        string expected = maker.MakePage(0);
        using var exporter = new SvgExporter(ofd, Path.Combine(dir, "out"));
        exporter.Export(0);
        string actual = File.ReadAllText(Path.Combine(dir, "out", "0.svg"));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Facade_WithoutSvg_Throws()
    {
        var backends = new RenderBackends(new DefaultRasterBackend(), new DefaultPageCompiler(), null);
        using var writer = new StringWriter();
        var source = new SvgRenderSource(new object(), new object(), 10, 10);
        Assert.Throws<InvalidOperationException>(() => OfdRendererFacade.RenderSvg(source, writer, backends));
    }

    [Fact]
    public void Facade_UsesRegisteredSvgBackend()
    {
        var backends = RenderBackendRegistry.Create(RenderBackendNames.Default);
        using var reader = new OFDReader(MakeOfd(TempDir("facade")));
        var page = reader.GetPage(0)!;
        var (w, h) = PageSizeUtil.GetPageSize(reader, 0);
        var source = new SvgRenderSource(page, reader.GetResourceManager(), w, h,
            Context: reader);
        using var writer = new StringWriter();
        var resources = OfdRendererFacade.RenderSvg(source, writer, backends);
        Assert.Contains("<svg", writer.ToString());
        Assert.Empty(resources.Files);
    }
}
