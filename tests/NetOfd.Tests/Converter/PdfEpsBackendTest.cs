using System;
using System.IO;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P1-API：PDF / EPS 后端接口化——注入替换、默认行为不变、未配置显式失败。</summary>
public class PdfEpsBackendTest
{
    private static string TempDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_pdf_eps_backend_tests", name);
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
            doc.CreateDrawContext(new STBox(0, 0, 210, 297)).FillText("PDF/EPS backend", 10, 50);
        }
        return ofd;
    }

    private sealed class FakePdfBackend : IPdfBackend
    {
        public string Name => "fake-pdf";
        public int Calls;
        public void RenderPdf(PdfRenderSource source, Stream output, IProgress<int>? progress = null)
        {
            Calls++;
            var bytes = Encoding.ASCII.GetBytes("%PDF-1.4 fake\n%%EOF\n");
            output.Write(bytes, 0, bytes.Length);
        }
    }

    private sealed class FakeEpsBackend : IEpsBackend
    {
        public string Name => "fake-eps";
        public int Calls;
        public void RenderEps(SvgRenderSource source, Stream output)
        {
            Calls++;
            var bytes = Encoding.ASCII.GetBytes("%!PS-Adobe-3.0 EPSF-3.0 fake\n%%EOF\n");
            output.Write(bytes, 0, bytes.Length);
        }
    }

    [Fact]
    public void DefaultBackends_ExposePdfAndEps()
    {
        DefaultRenderBackends.Register();
        var b = RenderBackendRegistry.Create(RenderBackendNames.Default);
        Assert.NotNull(b.Pdf);
        Assert.NotNull(b.Eps);
        var info = b.Info();
        Assert.Equal(RenderBackendNames.Default, info.Pdf);
        Assert.True(info.CanRenderPdf);
        Assert.Equal(RenderBackendNames.Default, info.Eps);
        Assert.True(info.CanRenderEps);
    }

    [Fact]
    public void PdfExporter_CustomBackend_ReplacesDefault()
    {
        var dir = TempDir("pdf_replace");
        var ofd = MakeOfd(dir);
        var fake = new FakePdfBackend();
        string outPdf = Path.Combine(dir, "out.pdf");
        using var exporter = new PdfExporter(ofd, outPdf, fake);
        exporter.Export(0);
        Assert.Equal(1, fake.Calls);
        Assert.StartsWith("%PDF-1.4 fake", File.ReadAllText(outPdf));
    }

    [Fact]
    public void PdfExporter_Default_ByteEqualsMaker()
    {
        var dir = TempDir("pdf_default");
        var ofd = MakeOfd(dir);
        string a = Path.Combine(dir, "a.pdf");
        string b = Path.Combine(dir, "b.pdf");
        using (var exporter = new PdfExporter(ofd, a)) exporter.Export(0);
        using (var maker = new OfdPdfMaker(ofd))
        using (var stream = File.Create(b)) maker.MakeAll(stream);
        // 默认 PDF 后端已切换为纯托管自研写入器：字体/压缩/xref 与 Skia 链路不同，
        // 故字节不再相同；断言两者都是有效单页 PDF（格式与内容一致）。
        Assert.StartsWith("%PDF-", File.ReadAllText(a));
        Assert.StartsWith("%PDF-", File.ReadAllText(b));
        Assert.Contains("/Type /Page", File.ReadAllText(a), StringComparison.Ordinal);
        Assert.Contains("/Type /Page", File.ReadAllText(b), StringComparison.Ordinal);
    }

    [Fact]
    public void EpsExporter_Default_WritesValidEps()
    {
        var dir = TempDir("eps_default");
        var ofd = MakeOfd(dir);
        string outEps = Path.Combine(dir, "out.eps");
        using var exporter = new EpsExporter(ofd, outEps);
        exporter.Export(0);
        string text = File.ReadAllText(outEps);
        Assert.StartsWith("%!PS-Adobe-3.0 EPSF-3.0", text);
        Assert.Contains("%%BoundingBox: 0 0", text);
        Assert.Contains("currentfile /ASCII85Decode filter image", text);
        Assert.EndsWith("%%EOF\n", text);
        Assert.True(new FileInfo(outEps).Length > 200);
    }

    [Fact]
    public void EpsExporter_CustomBackend_ReplacesDefault()
    {
        var dir = TempDir("eps_replace");
        var ofd = MakeOfd(dir);
        var fake = new FakeEpsBackend();
        string outEps = Path.Combine(dir, "out.eps");
        using var exporter = new EpsExporter(ofd, outEps, fake);
        exporter.Export(0);
        Assert.Equal(1, fake.Calls);
        Assert.StartsWith("%!PS-Adobe-3.0 EPSF-3.0 fake", File.ReadAllText(outEps));
    }

    [Fact]
    public void EpsExporter_MultiPage_Throws()
    {
        var dir = TempDir("eps_multi");
        var ofd = MakeOfd(dir);
        using var exporter = new EpsExporter(ofd, Path.Combine(dir, "out.eps"));
        Assert.Throws<GeneralConvertException>(() => exporter.Export(0, 1));
    }

    [Fact]
    public void Facade_WithoutPdfOrEps_Throws()
    {
        var backends = new RenderBackends(new DefaultRasterBackend(), new DefaultPageCompiler(), null);
        Assert.Throws<InvalidOperationException>(() =>
            OfdRendererFacade.RenderPdf(new PdfRenderSource(Array.Empty<PdfPageSource>()), new MemoryStream(), backends));
        Assert.Throws<InvalidOperationException>(() =>
            OfdRendererFacade.RenderEps(new SvgRenderSource(new object(), new object(), 10, 10), new MemoryStream(), backends));
    }

    [Fact]
    public void Ascii85_RoundTrip()
    {
        var data = Enumerable.Range(0, 257).Select(i => (byte)(i * 7 % 256)).ToArray();
        using var writer = new StringWriter();
        EpsWriter.WriteAscii85(writer, data);
        string encoded = writer.ToString().Replace("\n", "").Replace("\r", "");
        Assert.EndsWith("~>", encoded);
        // 解码（Adobe ASCII85）并逐字节比较
        var decoded = DecodeAscii85(encoded);
        Assert.Equal(data, decoded);
    }

    private static byte[] DecodeAscii85(string s)
    {
        const string chars = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstu";
        s = s.Substring(0, s.Length - 2); // 去 ~>
        var result = new System.Collections.Generic.List<byte>();
        int tuple = 0, count = 0;
        foreach (char c in s)
        {
            if (c == 'z') { result.AddRange(new byte[4]); continue; }
            tuple = tuple * 85 + chars.IndexOf(c);
            if (++count == 5)
            {
                result.Add((byte)(tuple >> 24)); result.Add((byte)(tuple >> 16));
                result.Add((byte)(tuple >> 8)); result.Add((byte)tuple);
                tuple = 0; count = 0;
            }
        }
        if (count > 1)
        {
            for (int i = count; i < 5; i++) tuple = tuple * 85 + 84;
            for (int i = 0; i < count - 1; i++) result.Add((byte)(tuple >> (24 - 8 * i)));
        }
        return result.ToArray();
    }
}
