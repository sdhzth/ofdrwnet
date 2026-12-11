using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Layout;
using NetOfd.PdfWriter;
using Xunit;
using Xunit.Abstractions;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 路径图形状态三特性（v1.10.1，借鉴 Java ofdrw 2.5.x）：
/// ExtGState 透明度（ca/CA）、Clip 裁剪（W n）、渐变底纹（Shading Pattern + Stitching Function）。
/// </summary>
[Collection("PdfSerial")]
public class OwnPdfGraphicsStateTest
{
    private readonly ITestOutputHelper _out;
    public OwnPdfGraphicsStateTest(ITestOutputHelper output) => _out = output;

    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_gs_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>解压 PDF 中全部 FlateDecode 内容流并拼接为 ASCII（内容流指令断言用）。</summary>
    private static string ExtractContent(byte[] pdf)
    {
        var result = new StringBuilder();
        var raw = pdf;
        for (int i = 0; i < raw.Length - 10; i++)
        {
            if (raw[i] != 's' || raw[i + 1] != 't' || raw[i + 2] != 'r' || raw[i + 3] != 'e' ||
                raw[i + 4] != 'a' || raw[i + 5] != 'm') continue;
            int start = i + 6;
            if (raw[start] == '\r') start++;
            if (raw[start] == '\n') start++;
            int end = raw.AsSpan(start).IndexOf("endstream"u8);
            if (end < 0) continue;
            try
            {
                using var input = new MemoryStream(raw, start, end);
                using var z = new System.IO.Compression.ZLibStream(input, System.IO.Compression.CompressionMode.Decompress);
                using var ms = new MemoryStream();
                z.CopyTo(ms);
                result.Append(Encoding.ASCII.GetString(ms.ToArray()));
            }
            catch { /* 非压缩流（如 DCTDecode）跳过 */ }
        }
        return result.ToString();
    }

    /// <summary>
    /// 端到端：渐变填充 + 半透明 + 裁剪同时出现的 OFD，经原生导出后内容流与
    /// 资源字典应包含 ExtGState（/ca 0.5）、W n、/PatternType 2 + /ShadingType 2
    /// 与三段渐变的 FunctionType 3 Stitching。
    /// </summary>
    [Fact]
    public void AlphaClipGradient_NativePdf_MarkersPresent()
    {
        var ofdPath = Path.Combine(OutDir(), "gs_alpha_clip_gradient.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.AddPage();
            var ctx = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
            var g = ctx.CreateLinearGradient(10, 10, 100, 10)
                .AddColorStop(0, "#ff0000")
                .AddColorStop(0.5, "#00ff00")
                .AddColorStop(1, "#0000ff");
            ctx.FillStyle = g;
            ctx.GlobalAlpha = 0.5;
            ctx.ClipRect(5, 5, 150, 80);
            ctx.FillRect(0, 0, 210, 297);
        }

        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using (var exporter = new NativePdfExporter(ofdPath))
                exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var raw = Encoding.ASCII.GetString(pdf);
        var content = ExtractContent(pdf); // 内容流经 FlateDecode 压缩，指令断言用解压文本
        _out.WriteLine($"pdf size={pdf.Length}B");

        // P1：裁剪
        Assert.Matches(@"\bW n\b", content);
        // P0：透明度（0.5 → /CA 0.5 /ca 0.5）
        Assert.Contains("/ExtGState", raw);
        Assert.Contains("/ca 0.5", raw);
        Assert.Contains("/CA 0.5", raw);
        Assert.Matches(@"\bgs\b", content);
        // P2：渐变底纹（轴向 ShadingType 2 + 三段 Stitching FunctionType 3）
        Assert.Contains("/PatternType 2", raw);
        Assert.Contains("/ShadingType 2", raw);
        Assert.Contains("/FunctionType 3", raw);
        Assert.Contains("/Pattern cs", content);
        Assert.Contains(" scn", content);
    }

    /// <summary>径向渐变映射 ShadingType 3（双圆不同圆心精确对应 OFD 起始/结束椭圆）。</summary>
    [Fact]
    public void RadialGradient_NativePdf_ShadingType3()
    {
        var ofdPath = Path.Combine(OutDir(), "gs_radial.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.AddPage();
            var ctx = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
            var g = ctx.CreateRadialGradient(50, 40, 0, 50, 40, 30)
                .AddColorStop(0, "#ffffff")
                .AddColorStop(1, "#0000ff");
            ctx.FillStyle = g;
            ctx.FillRect(10, 10, 90, 70);
        }

        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using (var exporter = new NativePdfExporter(ofdPath))
                exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var raw = Encoding.ASCII.GetString(pdf);

        Assert.Contains("/ShadingType 3", raw);
        Assert.Contains("/Coords", raw);
        // 两段渐变无需 Stitching，直接指数函数
        Assert.Contains("/FunctionType 2", raw);
        Assert.DoesNotContain("/FunctionType 3", raw);
    }

    /// <summary>
    /// SetAlpha 去重语义：同值只登记一个 ExtGState；不透明（≥0.999）不写 gs；
    /// 不同值各自登记（对齐 Java ofdrw 2.5.x「显式声明才写 ca/CA」）。
    /// </summary>
    [Fact]
    public void SetAlpha_Dedup_AndOpaqueNoop()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage(100, 100);
        var canvas = new NativePdfCanvas(doc, page, new PdfFontManager(doc), pageHeightPt: 100, ppm: 1.0);

        canvas.SetAlpha(0.5);
        canvas.SetAlpha(0.5);   // 同值去重
        canvas.SetAlpha(1.0);   // 不透明：no-op
        canvas.SetAlpha(0.25);  // 新值：GS1

        var content = canvas.ToBytes();
        var raw = Encoding.ASCII.GetString(content);
        int gsCount = Regex.Matches(raw, @"\bgs\b").Count;
        Assert.Equal(3, gsCount);           // 0.5 / 0.5 / 0.25 各写一次 gs（操作符不去重）
        Assert.Equal(2, Regex.Matches(raw, "/GS0 gs").Count);  // 同值复用 GS0
        Assert.Single(Regex.Matches(raw, "/GS1 gs"));
        Assert.DoesNotContain("/GS2", raw); // 1.0（不透明）未产生新资源

        var pdf = new MemoryStream();
        page.AddContent(content);
        pdf.Write(doc.Save());
        var docRaw = Encoding.ASCII.GetString(pdf.ToArray());
        Assert.Single(Regex.Matches(docRaw, "/ca 0\\.5"));
        Assert.Single(Regex.Matches(docRaw, "/ca 0\\.25"));
    }
}
