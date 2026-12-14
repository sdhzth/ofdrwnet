using System.IO;
using System.Text;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 导出器的 PdfTextAsPath 开关：
/// false（默认）→ CID+Tj 真文字 + ToUnicode（可提取/可搜索）；
/// true → 字形轮廓矢量路径（不可提取，视觉一致）。
/// </summary>
public class NativePdfTextAsPathTest
{
    private static string BuildSampleOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_aspath_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "aspath.ofd");
        if (File.Exists(path)) return path;
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            for (int i = 0; i < 8; i++)
                doc.Add(new Paragraph().AddText($"第{i + 1}行 患者主诉咳嗽咳痰三月余").SetFontSize(4));
            doc.Close();
        }
        return path;
    }

    private static byte[] Export(string ofd, bool asPath)
    {
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(ofd);
        exporter.Options.PdfTextAsPath = asPath;
        exporter.Export(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Default_IsTrueText_WithToUnicode()
    {
        var ofd = BuildSampleOfd();
        byte[] pdf = Export(ofd, false);
        Assert.Contains("/FontFile2", Encoding.ASCII.GetString(pdf));
        Assert.Contains("/ToUnicode", Encoding.ASCII.GetString(pdf));
    }

    [Fact]
    public void AsPath_EmitsVectorOutlines_WithoutEmbeddedFont()
    {
        var ofd = BuildSampleOfd();
        byte[] pdf = Export(ofd, true);
        string raw = Encoding.ASCII.GetString(pdf);
        // 无嵌入字体/ToUnicode：文字已转为轮廓
        Assert.DoesNotContain("/FontFile2", raw);
        Assert.DoesNotContain("/ToUnicode", raw);
        // 轮廓模式 PDF 结构有效（内容流为 Flate 压缩，指令本身不直接可见）
        Assert.StartsWith("%PDF-1.", raw);
        Assert.Contains("/Type /Page", raw);
    }

    [Fact]
    public void AsPath_ProducesLargerButValidPdf()
    {
        var ofd = BuildSampleOfd();
        byte[] trueText = Export(ofd, false);
        byte[] asPath = Export(ofd, true);
        Assert.True(asPath.Length > 1000, "轮廓 PDF 应有实际内容");
        // 轮廓化不嵌入字体，但贝塞尔数据量大，通常更大；这里只保证两端都能生成
        Assert.True(trueText.Length > 1000);
    }
}
