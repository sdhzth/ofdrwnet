using System.Security.Cryptography;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 导出器页面 XML 并行预热（P0 性能）：
/// 预热把「每页 Content.xml 的 XElement.Load」并行化，导出阶段 GetPage 命中缓存。
/// 核心保证：开/关预热输出字节完全一致（同一 XElement 解析结果），页数正确，幂等。
/// </summary>
public class ParallelPageWarmupTest
{
    private const string OfdNs = "http://www.ofdspec.org/2016";

    private static string BuildMultiPageOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_page_warmup_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "multi.ofd");
        if (File.Exists(path)) return path;

        using var doc = new OFDDoc(path);
        for (int i = 0; i < 10; i++)
        {
            if (i > 0) doc.AddPage();
            doc.Add(new Paragraph().AddText($"第 {i} 页 并行预热验证").SetFontSize(5));
        }
        doc.Close();
        return path;
    }

    private static byte[] Export(string ofd, bool warm)
    {
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(ofd);
        exporter.Options.PdfParallelPageWarmup = warm;
        exporter.Export(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Warmup_OnOff_ProduceIdenticalBytes()
    {
        string ofd = BuildMultiPageOfd();
        byte[] off = Export(ofd, warm: false);
        byte[] on = Export(ofd, warm: true);
        Assert.Equal(SHA256.HashData(off), SHA256.HashData(on));
    }

    [Fact]
    public void WarmUpPageXml_ReportsAllPages_AndIsIdempotent()
    {
        string ofd = BuildMultiPageOfd();
        using var reader = new OFDReader(ofd);
        int count = reader.GetPageCount();
        int warmed = reader.WarmUpPageXml();
        Assert.Equal(count, warmed);
        // 幂等：第二次调用返回同样的页数，不重复解析
        Assert.Equal(count, reader.WarmUpPageXml());
        // 预热后 GetPage 仍可读到正文
        var page = reader.GetPage(0);
        Assert.NotNull(page);
        Assert.NotNull(page.ObtainContent());
    }

    [Fact]
    public void DefaultOption_IsEnabled()
    {
        Assert.True(new ConverterOptions().PdfParallelPageWarmup);
    }
}
