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
}
