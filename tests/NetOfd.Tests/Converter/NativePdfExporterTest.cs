using System;
using System.IO;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using Xunit;
using Xunit.Abstractions;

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
