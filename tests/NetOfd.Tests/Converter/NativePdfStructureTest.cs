using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 原生 PDF 文档级结构写入（对齐 Java ofdrw 2.5.4 PdfStructureWriter.writeAll 的
/// Info / Outlines / EmbeddedFiles 三部分）。
/// </summary>
public class NativePdfStructureTest
{
    private const string OfdNs = "http://www.ofdspec.org/2016";

    private static string BuildBaseOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_pdf_structure_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "base.ofd");
        if (File.Exists(path)) return path;
        using var doc = new OFDDoc(path);
        doc.AddPage();
        doc.Add(new Paragraph().AddText("结构写入验证：患者姓名张三").SetFontSize(5));
        doc.Close();
        return path;
    }

    /// <summary>在基础 OFD 上补 DocInfo / Outlines / Attachments 三个文档级结构。</summary>
    private static byte[] BuildStructuredOfd()
    {
        string basePath = BuildBaseOfd();
        byte[] original = File.ReadAllBytes(basePath);

        string documentXml = ReadEntry(original, "Doc_0/Document.xml");
        var xdoc = XDocument.Parse(documentXml);
        var pageId = xdoc.Descendants().First(e => e.Name.LocalName == "Page").Attribute("ID")?.Value;
        Assert.False(string.IsNullOrWhiteSpace(pageId));

        string outlines = $"""
            <ofd:Outlines xmlns:ofd="{OfdNs}">
              <ofd:OutlineElem ID="90" Title="第一章 入院记录" Expanded="true">
                <ofd:Actions>
                  <ofd:Action Type="Goto">
                    <ofd:Goto><ofd:Dest Type="XYZ" PageID="{pageId}" Left="10" Top="20" Zoom="1.5"/></ofd:Goto>
                  </ofd:Action>
                </ofd:Actions>
              </ofd:OutlineElem>
              <ofd:OutlineElem ID="91" Title="第二章 检查结果">
                <ofd:Actions>
                  <ofd:Action Type="Goto">
                    <ofd:Goto><ofd:Bookmark Name="第一章 入院记录"/></ofd:Goto>
                  </ofd:Action>
                </ofd:Actions>
              </ofd:OutlineElem>
            </ofd:Outlines>
            """;
        documentXml = documentXml.Replace("</ofd:Document>", outlines + "</ofd:Document>");

        // 文档级打开动作（Goto 到首书签）+ 注释入口
        string documentActions = $"""
            <ofd:Actions>
              <ofd:Action Event="DO"><ofd:Goto><ofd:Bookmark Name="第一章 入院记录"/></ofd:Goto></ofd:Action>
            </ofd:Actions>
            """;
        documentXml = documentXml.Replace("<ofd:Outlines", documentActions + "<ofd:Outlines");
        string annotationsLoc = "<ofd:Annotations>Annots/Annotations.xml</ofd:Annotations>";
        if (!documentXml.Contains("<ofd:Annotations"))
            documentXml = documentXml.Replace("</ofd:Document>", annotationsLoc + "</ofd:Document>");
        if (!documentXml.Contains("<ofd:Attachments"))
            documentXml = documentXml.Replace("</ofd:Document>",
                "<ofd:Attachments>/Doc_0/Attachments.xml</ofd:Attachments></ofd:Document>");

        string ofdXml = ReadEntry(original, "OFD.xml");
        string docInfo = $"""
            <ofd:DocInfo>
              <ofd:Title>电子病历结构验证</ofd:Title>
              <ofd:Author>张三</ofd:Author>
              <ofd:Subject>OFD 转 PDF 文档级信息</ofd:Subject>
              <ofd:Keywords><ofd:Keyword>病历</ofd:Keyword><ofd:Keyword>OFD</ofd:Keyword></ofd:Keywords>
              <ofd:Creator>NetOfd</ofd:Creator><ofd:CreatorVersion>1.10</ofd:CreatorVersion>
              <ofd:CreationDate>2026-12-15</ofd:CreationDate>
            </ofd:DocInfo>
            """;
        ofdXml = ofdXml.Replace("</ofd:DocBody>", docInfo + "</ofd:DocBody>");

        string attachments = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ofd:Attachments xmlns:ofd="{OfdNs}">
              <ofd:Attachment ID="92" Name="note.txt" Format="TXT">
                <ofd:FileLoc>Attachs/Attach_1.txt</ofd:FileLoc>
              </ofd:Attachment>
            </ofd:Attachments>
            """;

        string annotationsXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ofd:Annotations xmlns:ofd="{OfdNs}">
              <ofd:Page PageID="{pageId}"><ofd:FileLoc>Annots/Page_0.xml</ofd:FileLoc></ofd:Page>
            </ofd:Annotations>
            """;
        // Link 注释：一条 URI 动作（外观热区），一条 Goto 动作（热区仅由动作 Region 给出）。
        string pageAnnotXml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <ofd:PageAnnot xmlns:ofd="{OfdNs}">
              <ofd:Annot ID="93" Type="Link" Creator="NetOfd" LastModDate="2026-12-15">
                <ofd:Appearance Boundary="5 5 20 10"/>
                <ofd:Actions>
                  <ofd:Action Event="DO"><ofd:URI URI="https://example.com/ofd"/></ofd:Action>
                </ofd:Actions>
              </ofd:Annot>
              <ofd:Annot ID="94" Type="Link" Creator="NetOfd" LastModDate="2026-12-15">
                <ofd:Actions>
                  <ofd:Action Event="DO">
                    <ofd:Goto><ofd:Bookmark Name="第一章 入院记录"/></ofd:Goto>
                    <ofd:Region><ofd:Area Start="100 10"><ofd:Line Point1="120 10"/><ofd:Line Point1="120 25"/></ofd:Area></ofd:Region>
                  </ofd:Action>
                </ofd:Actions>
              </ofd:Annot>
            </ofd:PageAnnot>
            """;

        return Rewrite(original, new Dictionary<string, byte[]>
        {
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml)
        }, new Dictionary<string, byte[]>
        {
            ["Doc_0/Attachments.xml"] = Encoding.UTF8.GetBytes(attachments),
            ["Doc_0/Attachs/Attach_1.txt"] = Encoding.ASCII.GetBytes("attachment payload"),
            ["Doc_0/Annots/Annotations.xml"] = Encoding.UTF8.GetBytes(annotationsXml),
            ["Doc_0/Annots/Page_0.xml"] = Encoding.UTF8.GetBytes(pageAnnotXml)
        });
    }

    private static string ReadEntry(byte[] ofd, string name)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] Rewrite(byte[] source,
        Dictionary<string, byte[]> replace, Dictionary<string, byte[]> add)
    {
        using var input = new MemoryStream(source);
        using var zipIn = new ZipArchive(input, ZipArchiveMode.Read);
        using var output = new MemoryStream();
        using (var zipOut = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in zipIn.Entries)
            {
                var target = zipOut.CreateEntry(entry.FullName);
                using var dest = target.Open();
                if (replace.TryGetValue(entry.FullName, out var bytes))
                    dest.Write(bytes, 0, bytes.Length);
                else if (!entry.FullName.EndsWith('/'))
                {
                    using var src = entry.Open();
                    src.CopyTo(dest);
                }
            }
            foreach (var (name, bytes) in add)
            {
                using var dest = zipOut.CreateEntry(name).Open();
                dest.Write(bytes, 0, bytes.Length);
            }
        }
        return output.ToArray();
    }

    private static byte[] Export(byte[] ofd, bool structure = true)
    {
        using var input = new MemoryStream(ofd);
        using var output = new MemoryStream();
        using var exporter = new NativePdfExporter(input);
        exporter.Options.PdfDocumentStructure = structure;
        exporter.Export(output);
        return output.ToArray();
    }

    [Fact]
    public void Info_Outlines_Attachments_AreWritten()
    {
        byte[] pdf = Export(BuildStructuredOfd());
        string raw = Encoding.ASCII.GetString(pdf);

        // 落盘一份供跨阅读器人工复核（pypdf / pdfinfo 可直接检查元数据/书签/附件）
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "netofd_pdf_structure_tests", "structured.pdf"), pdf);

        Assert.StartsWith("%PDF-1.7", raw);
        Assert.Contains("/Producer", raw);                 // Info 字典
        Assert.Contains(@"\376\377", raw);                // UTF-16BE 中文标题/附件 Unicode 名
        Assert.Contains("/Outlines", raw);
        Assert.Contains("/PageMode /UseOutlines", raw);
        Assert.Contains("/XYZ", raw);                      // Goto 目标
        Assert.Contains("/EmbeddedFiles", raw);
        Assert.Contains("/Filespec", raw);
        Assert.Contains("/EmbeddedFile", raw);
        Assert.Contains("/Params", raw);                   // /Size
        Assert.Contains("/OpenAction", raw);                // 文档级打开动作
        Assert.Contains("/Annots", raw);                      // 页面交互注释
        Assert.Contains("/Subtype /Link", raw);
        Assert.Contains("/URI", raw);
        Assert.Contains("/S /GoTo", raw);
    }

    [Fact]
    public void LinkAnnotations_And_OpenAction_UseCorrectCoordinates()
    {
        byte[] pdf = Export(BuildStructuredOfd());
        string raw = Encoding.ASCII.GetString(pdf);

        // URI 链接注释热区：OFD Boundary "5 5 20 10"mm → PDF [14.173, 799.370, 70.866, 827.717]pt
        // （A4 高 297mm：ury=(297-5)×2.8346，lly=(297-5-10)×2.8346）
        Assert.Contains("/Rect [14.173228 799.370079 70.866142 827.716535]", raw);
        // Region 热区（Start 100 10 → Line 120 25）包围盒换算：[100,10]-[120,25]mm
        Assert.Contains("/Rect [283.464567 771.023622 340.15748 813.543307]", raw);
        // 文档级 OpenAction 走书签前向引用：Top=20mm → (297−20)×2.8346=785.19685pt
        Assert.Contains("/OpenAction [", raw);
        Assert.Contains("/XYZ 28.346457 785.19685 1.5", raw);
    }

    [Fact]
    public void BookmarkForwardReference_ResolvesToSameDestination()
    {
        byte[] pdf = Export(BuildStructuredOfd());
        string raw = Encoding.ASCII.GetString(pdf);
        // 两条书签 + 文档级 OpenAction + Goto 链接注释共享同一 Dest；PDF 中恰好出现四次 /XYZ
        int xyzCount = 0, index = 0;
        while ((index = raw.IndexOf("/XYZ", index, StringComparison.Ordinal)) >= 0)
        {
            xyzCount++;
            index += 4;
        }
        Assert.Equal(4, xyzCount);
    }

    [Fact]
    public void DisableStructure_WritesOnlyPageContent()
    {
        byte[] pdf = Export(BuildStructuredOfd(), structure: false);
        string raw = Encoding.ASCII.GetString(pdf);
        Assert.StartsWith("%PDF-1.7", raw);
        Assert.Contains("/Type /Page", raw);
        Assert.DoesNotContain("/Producer", raw);
        Assert.DoesNotContain("/Outlines", raw);
        Assert.DoesNotContain("/EmbeddedFiles", raw);
        Assert.DoesNotContain("/Info", raw);
        Assert.DoesNotContain("/OpenAction", raw);
        Assert.DoesNotContain("/Annots", raw);
    }

    [Fact]
    public void PlainOfd_StillWritesProducer_ButNoEmptyStructureTrees()
    {
        byte[] pdf = File.ReadAllBytes(BuildBaseOfd()) is { } rawOfd ? Export(rawOfd) : Array.Empty<byte>();
        string raw = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/Producer", raw);
        Assert.DoesNotContain("/Outlines", raw);
        Assert.DoesNotContain("/EmbeddedFiles", raw);
    }
}
