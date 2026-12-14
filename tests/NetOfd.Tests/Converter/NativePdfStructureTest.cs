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

        return Rewrite(original, new Dictionary<string, byte[]>
        {
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml)
        }, new Dictionary<string, byte[]>
        {
            ["Doc_0/Attachments.xml"] = Encoding.UTF8.GetBytes(attachments),
            ["Doc_0/Attachs/Attach_1.txt"] = Encoding.ASCII.GetBytes("attachment payload")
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
    }

    [Fact]
    public void BookmarkForwardReference_ResolvesToSameDestination()
    {
        byte[] pdf = Export(BuildStructuredOfd());
        string raw = Encoding.ASCII.GetString(pdf);
        // 两条书签目标应按标题前向引用落到同一 Dest 数组；PDF 中恰好出现两次 /XYZ
        int xyzCount = 0, index = 0;
        while ((index = raw.IndexOf("/XYZ", index, StringComparison.Ordinal)) >= 0)
        {
            xyzCount++;
            index += 4;
        }
        Assert.Equal(2, xyzCount);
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
