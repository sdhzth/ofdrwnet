using System;
using System.IO;
using System.IO.Compression;
using System.Collections.Generic;
using System.Text;
using NetOfd.Converter;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-R2 回归：纯文本导出的段落/换行判定。
/// <para>
/// 修复前 <see cref="TextExporter"/> 把每个 TextCode 单独 WriteLine，
/// 同一行被拆成两段时丢失段落结构；本测试验证基于几何的 textRunSeparator 移植。
/// </para>
/// </summary>
public class TextLayoutTest
{
    private static string Dir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_text_layout_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>构造一个页面：在 (x,y) 处以 8mm 字号放一个 TextCode。</summary>
    private static string BuildOfd(params (double X, double Y, string Text)[] runs)
    {
        var dir = Dir();
        var path = Path.Combine(dir, "layout_" + Guid.NewGuid().ToString("N") + ".ofd");
        var codes = new StringBuilder();
        foreach (var r in runs)
            codes.Append($"<ofd:TextCode X=\"{r.X}\" Y=\"{r.Y}\">{r.Text}</ofd:TextCode>");

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<ofd:OFD xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:DocBody>" +
                "<ofd:DocInfo><ofd:DocID>layout-test</ofd:DocID></ofd:DocInfo>" +
                "<ofd:DocRoot>Doc_0/Document.xml</ofd:DocRoot></ofd:DocBody></ofd:OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:CommonData>" +
                "<ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea>" +
                "<ofd:PublicRes>PublicRes.xml</ofd:PublicRes><ofd:MaxUnitID>5</ofd:MaxUnitID>" +
                "</ofd:CommonData><ofd:Pages><ofd:Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/>" +
                "</ofd:Pages></ofd:Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><ofd:Res xmlns:ofd=\"http://www.ofdspec.org/2016\" BaseLoc=\"Res\"/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<ofd:Page xmlns:ofd=\"http://www.ofdspec.org/2016\"><ofd:Content>" +
                "<ofd:Layer Type=\"Body\" ID=\"2\">" +
                "<ofd:TextObject ID=\"3\" Boundary=\"0 0 210 297\" Size=\"8\">" +
                codes + "</ofd:TextObject></ofd:Layer></ofd:Content></ofd:Page>"),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                var b = kv.Value;
                s.Write(b, 0, b.Length);
            }
        return path;
    }

    [Fact]
    public void SameLineAdjacentChinese_ShouldConcatWithoutSpace()
    {
        // 同一行、紧邻（间距约等于字宽 8mm），中文之间不应插空格
        var ofd = BuildOfd((10, 50, "中文"), (26, 50, "内容"));
        using var reader = new OFDReader(ofd);
        var text = ContentExtractor.ExtractPageLines(reader.GetPage(0));
        Assert.Equal("中文内容", text);
    }

    [Fact]
    public void SameLineLargeGap_ShouldInsertSpace()
    {
        // 同一行但间距很大（> 2.5×字高 = 20mm）应判定换行；
        // 适中间距（0.32~2.5×字高）插空格
        var ofd = BuildOfd((10, 50, "Hello"), (10 + 8 * 8, 50, "World")); // 间距 64mm ≈ 8×高
        using var reader = new OFDReader(ofd);
        var text = ContentExtractor.ExtractPageLines(reader.GetPage(0));
        Assert.Contains("\n", text);
    }

    [Fact]
    public void DifferentBaseline_ShouldInsertNewline()
    {
        // 垂直距离远超行高 → 换行
        var ofd = BuildOfd((10, 50, "第一行"), (10, 100, "第二行"));
        using var reader = new OFDReader(ofd);
        var text = ContentExtractor.ExtractPageLines(reader.GetPage(0));
        Assert.Equal("第一行\n第二行", text);
    }

    [Fact]
    public void TextExporter_WithLayout_ShouldPreserveParagraphs()
    {
        var ofd = BuildOfd((10, 50, "第一行"), (10, 100, "第二行"));
        using var ms = new MemoryStream();
        using (var exporter = new TextExporter(File.OpenRead(ofd), ms))
        {
            exporter.Layout = TextLayoutOptions.Default;
            exporter.Export();
        }
        string text = Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n");
        Assert.Contains("第一行\n第二行", text);
    }

    [Fact]
    public void TextExporter_WithoutLayout_ShouldKeepLegacyOneLinePerCode()
    {
        var ofd = BuildOfd((10, 50, "第一行"), (10, 100, "第二行"));
        using var ms = new MemoryStream();
        using (var exporter = new TextExporter(File.OpenRead(ofd), ms))
            exporter.Export(); // Layout 默认 null → 旧行为
        string text = Encoding.UTF8.GetString(ms.ToArray()).Replace("\r\n", "\n");
        Assert.Equal("第一行\n第二行\n", text); // 旧行为也是每条一行，但无几何合并
    }
}
