using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using NetOfd.PdfWriter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// CFF（OTTO）字体 PDF 嵌入与相关渲染保真（2026-12-31 第四轮）：
/// 1) OTTO/CFF 字体不再回退系统字体，而是以 FontFile3(CIDFontType0C) + CIDFontType0 嵌入；
/// 2) CID-keyed CFF 按 charset 映射 GID→CID（内容流 / ToUnicode / /W 同口径）；
/// 3) CGTransform 显式字形映射（pdf2ofd 类文档）在文本/路径模式均按 GID 取字；
/// 4) 无系统字体环境（内置思源 OTF 兜底）PDF 文字不丢失。
/// </summary>
public class CffFontPdfTest
{
    private readonly ITestOutputHelper _out;
    public CffFontPdfTest(ITestOutputHelper output) => _out = output;

    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_cff_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] NotoOtf()
    {
        var asm = typeof(NetOfd.Font.EmbeddedFonts).Assembly;
        using var s = asm.GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");
        Assert.NotNull(s);
        using var ms = new MemoryStream();
        s!.CopyTo(ms);
        return ms.ToArray();
    }

    private static string BuildOfd(byte[]? embeddedFont, string contentXml,
        string fontName = "NotoTest", string cgExtra = "")
    {
        var path = Path.Combine(OutDir(), "cff_" + Guid.NewGuid().ToString("N") + ".ofd");
        string ofdXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        string documentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document><CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 120 60</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>";
        string fontXml = embeddedFont is null
            ? "<Font ID=\"5\" FontName=\"SimSun\" FamilyName=\"SimSun\"/>"
            : "<Font ID=\"5\" FontName=\"" + fontName + "\"><FontFile>font_5.otf</FontFile></Font>";
        string publicResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res><Fonts>" + fontXml + "</Fonts></Res>";
        string documentResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        string pageXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 120 60</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" + contentXml + "</Layer></Content></Page>";

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes(publicResXml),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes(documentResXml),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(pageXml),
        };
        if (embeddedFont is not null) map["Doc_0/font_5.otf"] = embeddedFont;
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return path;
    }

    private static byte[] ExportPdf(string ofdPath, bool asPath = false)
    {
        using var ms = new MemoryStream();
        using (var exp = new NativePdfExporter(ofdPath))
        {
            exp.Options.PdfTextAsPath = asPath;
            exp.Export(ms);
        }
        return ms.ToArray();
    }

    /// <summary>把 PDF 中所有 FlateDecode 流解开并拼接为 Latin1 文本（内容流是压缩的，无法直接搜指令）。</summary>
    private static string InflatedStreams(byte[] pdf)
    {
        var latin = Encoding.Latin1.GetString(pdf);
        var sb = new StringBuilder();
        int pos = 0;
        while (true)
        {
            int s = latin.IndexOf("stream", pos, StringComparison.Ordinal);
            if (s < 0) break;
            if (s >= 3 && latin.AsSpan(s - 3, 3).SequenceEqual("end")) { pos = s + 6; continue; }
            int dataStart = s + 6;
            if (dataStart < latin.Length && latin[dataStart] == '\r') dataStart++;
            if (dataStart < latin.Length && latin[dataStart] == '\n') dataStart++;
            int e = latin.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (e < 0) break;
            try
            {
                using var ms = new MemoryStream(pdf, dataStart, e - dataStart);
                using var zs = new System.IO.Compression.ZLibStream(ms, System.IO.Compression.CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                zs.CopyTo(outMs);
                sb.Append(Encoding.Latin1.GetString(outMs.ToArray())).Append('\n');
            }
            catch { /* 非 Flate 流忽略 */ }
            pos = e + 9;
        }
        return sb.ToString();
    }

    [Fact]
    public void TrueTypeReader_CffOtto_ExposesCidKeyedCharsetAndCubicContours()
    {
        var otf = NotoOtf();
        var reader = TrueTypeReader.Parse(otf);
        Assert.True(reader.IsCff);
        Assert.True(reader.IsCffUsable);
        Assert.False(reader.IsSubsettable);
        var info = reader.CffInfo;
        Assert.NotNull(info);
        Assert.True(info!.IsCidKeyed, "思源黑体 OTF 为 CID-keyed CFF");
        Assert.NotNull(info.GidToCid);
        Assert.Equal(0, reader.GetPdfCid(0));

        Assert.True(reader.TryGetGlyph('中', out int gid));
        Assert.True(gid > 0);
        int cid = reader.GetPdfCid(gid);
        Assert.True(cid > 0);
        // charset 映射是单射：GID→CID 一一对应（CID 未必等于 GID）
        Assert.Equal(cid, info.GidToCid![gid]);
        Assert.Single(info.GidToCid, kv => kv.Value == cid);
        Assert.True(reader.GetAdvanceWidth1000(gid) > 500, "中字宽应接近 1em");
        var contours = reader.GetCffGlyphContours(gid);
        Assert.NotEmpty(contours); // 「中」为纯直线轮廓
        Assert.Contains(contours.SelectMany(c => c), p => p.OnCurve);
        // 「文」含撇捺曲线：三次贝塞尔的两个 off-curve 控制点必须被解释出来
        Assert.True(reader.TryGetGlyph('文', out int wenGid));
        var wen = reader.GetCffGlyphContours(wenGid);
        Assert.NotEmpty(wen);
        Assert.Contains(wen.SelectMany(c => c), p => !p.OnCurve);
    }

    [Fact]
    public void NativePdf_CffOttoFont_EmbedsFontFile3_AndTextExtractable()
    {
        var otf = NotoOtf();
        var ofd = BuildOfd(otf,
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<TextCode X=\"10\" Y=\"35\">中文测试ABC</TextCode></TextObject>");

        var pdf = ExportPdf(ofd);
        var raw = Encoding.ASCII.GetString(pdf);
        _out.WriteLine($"CFF PDF size={pdf.Length / 1024.0:F1}KB");
        Assert.Contains("/FontFile3", raw);
        Assert.Contains("/CIDFontType0C", raw);
        Assert.Contains("/CIDFontType0", raw);
        Assert.DoesNotContain("/FontFile2", raw);

        var pdfPath = Path.Combine(OutDir(), "cff_out.pdf");
        File.WriteAllBytes(pdfPath, pdf);
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
            var text = string.Concat(doc.GetPages().First().Letters.Select(l => l.Value));
            Assert.Contains("中文测试", text);
            Assert.Contains("ABC", text);
        }
        finally { File.Delete(pdfPath); }
    }

    [Fact]
    public void NativePdf_CffOttoFont_TextAsPath_UsesCubicContours()
    {
        var otf = NotoOtf();
        var ofd = BuildOfd(otf,
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<TextCode X=\"10\" Y=\"35\">中文字</TextCode></TextObject>");

        var pdf = ExportPdf(ofd, asPath: true);
        var raw = Encoding.ASCII.GetString(pdf);
        // 路径模式不嵌入字体，但有轮廓内容（c 三次曲线指令）且非空
        Assert.DoesNotContain("/FontFile3", raw);
        var content = InflatedStreams(pdf);
        Assert.Contains(" c\n", content);
        Assert.Contains("\nf\n", content); // 每个字形路径以 ClosePath + Fill 结束
        Assert.True(content.Length > 2000, $"路径模式内容过小：{content.Length}");
    }

    [Fact]
    public void NativePdf_CgTransform_ExplicitGid_OverridesTextUnicode()
    {
        // 原文 TextCode 故意写错（'X'）但 CGTransform 指向「文」的字形：应画出「文」而非「X」。
        // 选「文」是因为其轮廓含三次曲线，可同时验证路径模式的 CFF 曲线指令。
        var otf = NotoOtf();
        var reader = TrueTypeReader.Parse(otf);
        Assert.True(reader.TryGetGlyph('文', out int gid));
        var ofd = BuildOfd(otf,
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<CGTransform CodePosition=\"0\" CodeCount=\"1\" GlyphCount=\"1\"><Glyphs>" + gid + "</Glyphs></CGTransform>" +
            "<TextCode X=\"10\" Y=\"35\">X</TextCode></TextObject>");

        var pdfText = ExportPdf(ofd);
        var pdfPath = Path.Combine(OutDir(), "cff_cg.pdf");
        File.WriteAllBytes(pdfPath, pdfText);
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
            var content = InflatedStreams(pdfText);
            // 字形 CID 应为「文」的 CID 而非 'X' 的 CID
            int cidOfWen = reader.GetPdfCid(gid);
            string hex = $"<{cidOfWen:X4}>";
            Assert.Contains(hex, content);
            Assert.True(reader.TryGetGlyph('X', out int xGid));
            int cidOfX = reader.GetPdfCid(xGid);
            if (cidOfX != cidOfWen) Assert.DoesNotContain($"<{cidOfX:X4}>", content);
            // 提取文字仍是 OFD 声明的 Unicode（CGTransform 不改变 ToUnicode 口径）
            var text = string.Concat(doc.GetPages().First().Letters.Select(l => l.Value));
            Assert.Contains("X", text);
        }
        finally { File.Delete(pdfPath); }

        // 路径模式同样按显式 GID 绘制（与文本模式字形一致）：能画出「文」的三次曲线轮廓
        var pdfPath2 = ExportPdf(ofd, asPath: true);
        var pathContent = InflatedStreams(pdfPath2);
        Assert.Contains(" c\n", pathContent);
        Assert.Contains("\nf\n", pathContent);
    }

    [Fact]
    public void NativePdf_NoSystemFont_FallsBackToBuiltinCffFont()
    {
        var ofd = BuildOfd(null,
            "<TextObject ID=\"4\" Boundary=\"0 0 120 60\" Font=\"5\" Size=\"10\">" +
            "<TextCode X=\"10\" Y=\"35\">中文测试</TextCode></TextObject>");

        byte[] pdf;
        var previous = OwnPdfFontRegistry.SystemFontLoaderOverride;
        try
        {
            OwnPdfFontRegistry.SystemFontLoaderOverride = _ => null; // 模拟无系统字体（精简容器/离线）
            pdf = ExportPdf(ofd);
        }
        finally { OwnPdfFontRegistry.SystemFontLoaderOverride = previous; }

        var raw = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/FontFile3", raw);
        var pdfPath = Path.Combine(OutDir(), "fallback_builtin.pdf");
        File.WriteAllBytes(pdfPath, pdf);
        try
        {
            using var doc = UglyToad.PdfPig.PdfDocument.Open(pdfPath);
            var text = string.Concat(doc.GetPages().First().Letters.Select(l => l.Value));
            Assert.Contains("中文测试", text);
        }
        finally { File.Delete(pdfPath); }
    }
}
