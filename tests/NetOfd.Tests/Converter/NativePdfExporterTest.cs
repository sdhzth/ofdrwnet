using System;
using System.IO;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using NetOfd.PdfWriter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 路径（<see cref="NativePdfExporter"/>）测试：Tj 文字 + 子集字体。
/// <para>核心保证：文字可检索、字体确实子集嵌入、体积显著小于 Skia 路径化。</para>
/// </summary>
[Collection("PdfSerial")]
public class NativePdfExporterTest
{
    private readonly ITestOutputHelper _out;
    public NativePdfExporterTest(ITestOutputHelper output) => _out = output;

    [Fact]
    public void NativePdf_ExtractableText_AndSmallSize()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/999.ofd";
        if (!File.Exists(fixture)) return;

        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using (var exporter = new NativePdfExporter(fixture))
                exporter.Export(ms);
            pdf = ms.ToArray();
        }
        _out.WriteLine($"native PDF size={pdf.Length / 1024.0:F1}KB");

        // 子集字体特征：BaseFont 带 6 字母前缀 + FontFile2 嵌入 + ToUnicode
        var raw = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/FontFile2", raw);
        Assert.Contains("/ToUnicode", raw);
        Assert.Contains("/CIDFontType2", raw);

        // 体积远小于 Skia 路径化（999.ofd 5 页约 1.3MB）
        Assert.True(pdf.Length < 500 * 1024,
            $"原生 PDF 体积应远小于 Skia 路径化（实测 {pdf.Length / 1024.0:F1}KB）");

        // 文本可检索（Skia 路径化版本提取不到文字）
        var textPath = Path.Combine(Path.GetTempPath(), "netofd_native_test.pdf");
        File.WriteAllBytes(textPath, pdf);
        try
        {
            var reader = UglyToad.PdfPig.PdfDocument.Open(textPath);
            try
            {
                var text = string.Concat(reader.GetPages().First().Letters.Select(l => l.Value));
                _out.WriteLine($"page0 extracted {text.Length} chars: {text[..Math.Min(40, text.Length)]}");
                Assert.True(text.Length > 30, "原生 PDF 文字应可检索");
                Assert.Contains("发票", text);
            }
            finally { reader.Dispose(); }
        }
        finally { File.Delete(textPath); }
    }

    [Fact]
    public void ConvertHelper_ToPdfBytesNative_Works()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/999.ofd";
        if (!File.Exists(fixture)) return;

        var pdf = ConvertHelper.ToPdfBytesNative(fixture);
        Assert.True(pdf.Length > 1000);
        Assert.Equal(0x25, pdf[0]); // %PDF
    }

    /// <summary>
    /// 发票模板中的「购买方/密码区/销售方/备注」是仅声明 DeltaY、未声明 DeltaX 的竖排标签
    /// （OFD 规范中它们靠 DeltaY 逐字下移，X 恒为 TextCode.X）。
    /// 回归点：原生路径曾把「无 DeltaX」兜底成 emPx*0.5 横推，导致每字右移半个字宽、
    /// 四个标签的 X 各不相同（斜排）。此处断言同一标签内各字 X 对齐。
    /// </summary>
    [Fact]
    public void NativePdf_DeltaYOnlyVerticalLabels_XAligned()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/999.ofd";
        if (!File.Exists(fixture)) return;

        var pdf = ConvertHelper.ToPdfBytesNative(fixture);
        var path = Path.Combine(Path.GetTempPath(), "netofd_native_vlabel_test.pdf");
        File.WriteAllBytes(path, pdf);
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
            var letters = doc.GetPages().First().Letters.ToList();

            AssertPairXAligned(letters, '购', '买', 2.5);
            AssertPairXAligned(letters, '销', '售', 2.5);
            AssertPairXAligned(letters, '密', '码', 2.5);
            AssertPairXAligned(letters, '备', '注', 2.5);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// 内嵌字体优先：PDF 文字模式应使用 OFD 包内 Font/@FontFile 的真实字体（而不是一律回退系统字体），
    /// 且文字仍可检索。
    /// </summary>
    [Fact]
    public void NativePdf_Intro_UsesEmbeddedFonts_NotSystemFallback()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/intro.ofd";
        if (!File.Exists(fixture)) return;

        var pdf = ConvertHelper.ToPdfBytesNative(fixture);
        var raw = Encoding.ASCII.GetString(pdf);
        int fontFileCount = CountOccurrences(raw, "/FontFile2");
        _out.WriteLine($"intro PDF size={pdf.Length / 1024.0:F1}KB FontFile2={fontFileCount}");
        // intro 内嵌多个字体（含 Apple 'true' 版本 TrueType 与裸 CFF），可子集化的应逐个嵌入，
        // 而不是统一回退到 1 份系统字体。
        Assert.True(fontFileCount >= 3, $"应嵌入多个内嵌字体，实测 FontFile2={fontFileCount}");

        var path = Path.Combine(Path.GetTempPath(), "netofd_intro_embed_test.pdf");
        File.WriteAllBytes(path, pdf);
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
            // 封面页（第 0 页）只有矢量图形没有文本对象，故汇总全文字后断言
            var text = string.Concat(doc.GetPages().SelectMany(pg => pg.Letters).Select(l => l.Value));
            Assert.True(text.Length > 1000, $"intro 应可提取大量文字，实测 {text.Length}");
            Assert.Contains("INTRODUCTION", text);
            Assert.Contains("关于", text);
        }
        finally { File.Delete(path); }
    }

    /// <summary>
    /// Apple 'true' 版本标记（0x74727565）的 TrueType 字体必须被 TrueTypeReader 接受；
    /// 此前只识别 0x00010000 / OTTO，导致 intro 等文档大量 'true' 字体被整体忽略。
    /// CFF 轮廓（OTTO）无 glyf/loca，IsSubsettable=false，调用方据此回退系统字体。
    /// </summary>
    [Fact]
    public void TrueTypeReader_AcceptsAppleTrueVersion_AndDetectsCffOutline()
    {
        var simhei = OwnPdfFontRegistry.LoadSystemFont("SimSun");
        Assert.NotNull(simhei);
        // CI 的 SimSun 字体可能是 TTC 集合（ttcf 头），必须先抽成独立 sfnt 再替换版本号，
        // 否则把 ttcf 头改成 "true" 会让表目录解析错位并抛「字体缺少 head 表」。
        var sfnt = simhei!.AsSpan(0, 4).SequenceEqual("ttcf"u8)
            ? TrueTypeReader.ExtractTtcFace(simhei!, 0)
            : simhei!;
        var baseline = TrueTypeReader.Parse(sfnt);
        Assert.True(baseline.IsSubsettable);

        var patched = (byte[])sfnt.Clone();
        "true"u8.CopyTo(patched); // 仅改版本号（表内容不变）
        var fromTrue = TrueTypeReader.Parse(patched);
        Assert.Equal(baseline.NumGlyphs, fromTrue.NumGlyphs);
        Assert.True(fromTrue.IsSubsettable);
        Assert.True(fromTrue.TryGetGlyph('中', out _));

        var asm = typeof(NetOfd.Font.EmbeddedFonts).Assembly;
        using var res = asm.GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");
        Assert.NotNull(res);
        using var ms = new MemoryStream();
        res!.CopyTo(ms);
        var otto = TrueTypeReader.Parse(ms.ToArray());
        Assert.False(otto.IsSubsettable);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0) { count++; idx += needle.Length; }
        return count;
    }

    private static void AssertPairXAligned(
        IReadOnlyList<UglyToad.PdfPig.Content.Letter> letters, char a, char b, double tolerance)
    {
        // 「销」「售」等字在页面中出现两次（左侧竖排标签 + 「销售方名称」正文），
        // 竖排标签位于最左/右边缘列，取 X 最小者即为标签字形。
        var la = letters.Where(l => l.Value == a.ToString()).OrderBy(l => l.Location.X).ToList();
        var lb = letters.Where(l => l.Value == b.ToString()).OrderBy(l => l.Location.X).ToList();
        Assert.True(la.Count >= 1 && lb.Count >= 1,
            $"期望第 0 页有「{a}」「{b}」，实测 {la.Count}/{lb.Count}");
        var dx = Math.Abs(la[0].Location.X - lb[0].Location.X);
        Assert.True(dx < tolerance,
            $"竖排标签「{a}{b}」各字 X 应对齐，实测差 {dx:F2}pt");
    }
}
