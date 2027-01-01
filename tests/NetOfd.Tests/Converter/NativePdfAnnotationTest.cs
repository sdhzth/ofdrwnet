using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 链路（NativePdfExporter / OwnPdfRenderer）注释外观回归（2027-01-01）：
/// <list type="bullet">
/// <item>修复前 <c>OwnPdfRenderer.RenderPage</c> 只画模板/图层/印章贴图，完全忽略
/// <c>Annotation.Appearance</c> —— 导出 PDF 丢水印/电子印章（ano.ofd 参考 PDF 有水印而输出无水印）。</item>
/// <item>水印组透明度须以透明组 Form XObject + /ca 一次性合成（对齐参考 PDF），
/// 逐图元 /ca 会在图元交叠处 α 叠乘偏深。</item>
/// <item>修复前 <c>DrawBlockChildren</c> 先乘一遍图元 Alpha 再调 <c>DrawGraphicUnit</c>
/// （后者又乘一遍）→ 复合对象/注释内部图元 α 被平方（128/255 变 0.25）。</item>
/// </list>
/// </summary>
[Collection("PdfSerial")]
public class NativePdfAnnotationTest
{
    private const string OfdXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";

    private const string DocumentXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:CommonData><ofd:MaxUnitID>100</ofd:MaxUnitID><ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea>" +
        "<ofd:PublicRes>PublicRes.xml</ofd:PublicRes>" +
        "<ofd:DocumentRes>DocumentRes.xml</ofd:DocumentRes>" +
        "</ofd:CommonData><ofd:Pages>" +
        "<ofd:Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/>" +
        "<ofd:Page ID=\"2\" BaseLoc=\"Pages/Page_1/Content.xml\"/>" +
        "</ofd:Pages>" +
        "<ofd:Annotations>Annotations.xml</ofd:Annotations></ofd:Document>";

    private const string PageContentXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
        "<Content><Layer ID=\"2\"/></Content></Page>";

    private const string AnnotationsXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:Annotations xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:Page PageID=\"1\"><ofd:FileLoc>/Doc_0/Pages/Page_0/Annotation.xml</ofd:FileLoc></ofd:Page>" +
        "</ofd:Annotations>";

    // 外观内两个 PathObject 共享同一 Alpha=51（0.2 水印）：应作为一个透明组一次性以 /ca 0.2 合成
    private const string AnnotXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:PageAnnot xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:Annot Type=\"Stamp\" ID=\"10\"><ofd:Appearance Boundary=\"0 0 210 297\">" +
        "<ofd:PathObject ID=\"11\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\" Alpha=\"51\">" +
        "<ofd:FillColor Value=\"170 160 165\"/>" +
        "<ofd:AbbreviatedData>M 40 40 L 120 40 L 120 120 L 40 120 C</ofd:AbbreviatedData></ofd:PathObject>" +
        "<ofd:PathObject ID=\"12\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\" Alpha=\"51\">" +
        "<ofd:FillColor Value=\"170 160 165\"/>" +
        "<ofd:AbbreviatedData>M 60 60 L 140 60 L 140 140 L 60 140 C</ofd:AbbreviatedData></ofd:PathObject>" +
        "</ofd:Appearance></ofd:Annot></ofd:PageAnnot>";

    private static string WriteOfd(string fileName, string documentResXml, string page0Xml)
    {
        string path = Path.Combine(Path.GetTempPath(), fileName);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string entry, string xml)
            {
                using var s = zip.CreateEntry(entry).Open();
                var b = Encoding.UTF8.GetBytes(xml);
                s.Write(b, 0, b.Length);
            }
            Add("OFD.xml", OfdXml);
            Add("Doc_0/Document.xml", DocumentXml);
            Add("Doc_0/PublicRes.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>");
            Add("Doc_0/DocumentRes.xml", documentResXml);
            Add("Doc_0/Annotations.xml", AnnotationsXml);
            Add("Doc_0/Pages/Page_0/Content.xml", page0Xml);
            Add("Doc_0/Pages/Page_1/Content.xml", PageContentXml);
            Add("Doc_0/Pages/Page_0/Annotation.xml", AnnotXml);
        }
        return path;
    }

    private static byte[] ExportNativePdf(string ofdPath)
    {
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(ofdPath);
        exporter.Export(ms);
        return ms.ToArray();
    }

    /// <summary>解压 PDF 内所有 FlateDecode 流并返回文本（内容流 / 对象流等）。</summary>
    private static List<string> DecompressedStreams(byte[] pdf)
    {
        var list = new List<string>();
        var marker = Encoding.ASCII.GetBytes("stream");
        for (int i = 0; i + 6 <= pdf.Length; i++)
        {
            if (pdf[i] != marker[0] || pdf[i + 1] != marker[1] || pdf[i + 2] != marker[2] ||
                pdf[i + 3] != marker[3] || pdf[i + 4] != marker[4] || pdf[i + 5] != marker[5]) continue;
            int start = i + 6;
            if (start < pdf.Length && pdf[start] == '\r') start++;
            if (start < pdf.Length && pdf[start] == '\n') start++;
            int end = -1;
            for (int k = start; k + 9 <= pdf.Length; k++)
            {
                if (pdf[k] == 'e' && pdf[k + 1] == 'n' && pdf[k + 2] == 'd' &&
                    pdf[k + 3] == 's' && pdf[k + 4] == 't' && pdf[k + 5] == 'r' &&
                    pdf[k + 6] == 'e' && pdf[k + 7] == 'a' && pdf[k + 8] == 'm')
                {
                    end = k;
                    break;
                }
            }
            if (end < 0) continue;
            // 流数据末尾规范上带一个 EOL 字节
            int len = end - start;
            if (len > 0 && pdf[end - 1] == '\n') len--;
            if (len > 0 && pdf[end - 1] == '\r') len--;
            try
            {
                using var input = new MemoryStream(pdf, start, len);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                list.Add(Encoding.ASCII.GetString(output.ToArray()));
            }
            catch { /* 非 Flate 流（如 DCTDecode 图像）跳过 */ }
            i = end + 8;
        }
        return list;
    }

    [Fact]
    public void NativePdf_AnnotationAppearance_ShouldBeDrawnAsTransparencyGroupOnOwnPageOnly()
    {
        var ofd = WriteOfd("netofd_native_pdf_annot.ofd",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>", PageContentXml);
        var pdf = ExportNativePdf(ofd);
        var raw = Encoding.ASCII.GetString(pdf);

        // 外观被写成透明组 Form XObject（/Group /S /Transparency），并以 /ca 0.2 一次性合成
        Assert.Contains("/Subtype /Form", raw);
        Assert.Contains("/S /Transparency", raw);
        Assert.Contains("/ca 0.2", raw);

        var streams = DecompressedStreams(pdf);
        int doPages = 0;
        bool hasGsBeforeDo = false;
        foreach (var text in streams)
        {
            if (!text.Contains(" Do")) continue;
            doPages++;
            if (text.Contains(" gs") && text.Contains("/Fm0 Do")) hasGsBeforeDo = true;
        }
        // 注释只挂 Page_0：两页文档里恰有 1 页内容流出现 Form XObject 绘制指令
        Assert.Equal(1, doPages);
        Assert.True(hasGsBeforeDo, "注释透明组应先设 ExtGState（/ca）再 /Fm0 Do，组内图元本身不再带 gs");
    }

    [Fact]
    public void NativePdf_CompositeChildAlpha_ShouldBeAppliedOnce()
    {
        const string documentResXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res>" +
            "<CompositeGraphicUnits><CompositeGraphicUnit ID=\"20\" Width=\"40\" Height=\"30\">" +
            "<Content ID=\"21\"><PathObject ID=\"22\" Boundary=\"0 0 40 30\" Fill=\"true\" Stroke=\"false\" Alpha=\"128\">" +
            "<FillColor Value=\"255 0 0\"/>" +
            "<AbbreviatedData>M 0 0 L 40 0 L 40 30 L 0 30 C</AbbreviatedData></PathObject>" +
            "</Content></CompositeGraphicUnit></CompositeGraphicUnits></Res>";
        const string pageXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" +
            "<CompositeObject ID=\"30\" Boundary=\"10 10 40 30\" ResourceID=\"20\"/>" +
            "</Layer></Content></Page>";

        var ofd = WriteOfd("netofd_native_pdf_composite_alpha.ofd", documentResXml, pageXml);
        var pdf = ExportNativePdf(ofd);
        var raw = Encoding.ASCII.GetString(pdf);

        // 子图元 Alpha=128 → 0.501961（一次）；修复前双乘得 0.251961
        Assert.Contains("/ca 0.501961", raw);
        Assert.DoesNotContain("/ca 0.251961", raw);
    }
}
