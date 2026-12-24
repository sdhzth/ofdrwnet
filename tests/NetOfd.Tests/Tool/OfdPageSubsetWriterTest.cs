using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Reader;
using NetOfd.Tool;
using Xunit;

namespace NetOfd.Tests.Tool;

/// <summary>K6：页子集写出（对齐 Go ofdgo Editor.WritePagesTo）。</summary>
public class OfdPageSubsetWriterTest
{
    private static byte[] GenOfd(int pages)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"subset_src_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var sources = new List<string>();
        for (int i = 0; i < pages; i++)
        {
            var p = Path.Combine(dir, $"p{i}.ofd");
            using (var doc = new OFDDoc(p))
                doc.Add(new Paragraph().AddText($"UNIQUE_PAGE_MARK_{i + 1}"));
            sources.Add(p);
        }
        var merged = Path.Combine(dir, "merged.ofd");
        using (var merger = new OfdMerger(merged))
            foreach (var p in sources) merger.Add(p);
        return File.ReadAllBytes(merged);
    }

    private static XDocument DocumentXml(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var s = zip.GetEntry("Doc_0/Document.xml")!.Open();
        return XDocument.Load(s);
    }

    private static List<string> PageLocs(byte[] ofd) =>
        new Document(DocumentXml(ofd).Root!).Pages!.GetPages()
            .Select(p => p.BaseLoc!.Value).ToList();

    private static string DocId(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        using var s = zip.GetEntry("OFD.xml")!.Open();
        return new OFDRoot(XElement.Load(s)).GetFirstDocBody()!.DocInfo!.DocID!;
    }

    private static string ContentText(byte[] ofd, string loc)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.Entries.FirstOrDefault(e =>
                e.FullName.EndsWith("/" + loc, StringComparison.OrdinalIgnoreCase)
                || e.FullName.Equals(loc, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"缺少页面内容 {loc}，条目: {string.Join(",", zip.Entries.Select(e => e.FullName))}");
        using var s = entry.Open();
        return Encoding.UTF8.GetString(ReadAll(s));
    }

    private static byte[] ReadAll(Stream s)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ZipEntries(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        return string.Join("\n", zip.Entries.Select(e => e.FullName));
    }

    [Fact]
    public void Write_SelectedPagesInGivenOrder_RenamesContentDirs()
    {
        var src = GenOfd(3);
        var bytes = OfdPageSubsetWriter.Write(src, new[] { 2, 0 });

        var locs = PageLocs(bytes);
        Assert.Equal(2, locs.Count);
        Assert.Equal("Pages/Page_0/Content.xml", locs[0]);
        Assert.Equal("Pages/Page_1/Content.xml", locs[1]);
        Assert.Contains("UNIQUE_PAGE_MARK_3", ContentText(bytes, locs[0]));
        Assert.Contains("UNIQUE_PAGE_MARK_1", ContentText(bytes, locs[1]));

        // 未选页目录被移除
        var entries = ZipEntries(bytes);
        Assert.DoesNotContain("Page_2", entries);
        Assert.Contains("Page_0/Content.xml", entries);
        Assert.Contains("Page_1/Content.xml", entries);
    }

    [Fact]
    public void Write_GeneratesNewDocId_AndLeavesSourceUntouched()
    {
        var src = GenOfd(2);
        var srcPages = PageLocs(src).Count;

        var bytes = OfdPageSubsetWriter.Write(src, new[] { 1 });
        var newId = DocId(bytes);
        Assert.False(string.IsNullOrEmpty(newId));
        Assert.Single(PageLocs(bytes));
        Assert.Equal(srcPages, PageLocs(src).Count);
    }

    [Fact]
    public void Write_OutputCanBeOpenedByReader()
    {
        var src = GenOfd(3);
        var bytes = OfdPageSubsetWriter.Write(src, new[] { 0, 2 });
        var path = Path.Combine(Path.GetTempPath(), $"subset_reader_{Guid.NewGuid():N}.ofd");
        File.WriteAllBytes(path, bytes);
        using var reader = new OFDReader(path);
        Assert.Equal(2, reader.GetPages().Count());
    }

    [Fact]
    public void Write_InvalidSelections_Throw()
    {
        var src = GenOfd(2);
        Assert.Throws<ArgumentException>(() => OfdPageSubsetWriter.Write(src, Array.Empty<int>()));
        Assert.Throws<ArgumentException>(() => OfdPageSubsetWriter.Write(src, new[] { 0, 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => OfdPageSubsetWriter.Write(src, new[] { -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => OfdPageSubsetWriter.Write(src, new[] { 5 }));
    }

    [Fact]
    public void Write_PageRangeExpression_SelectsAndOrdersPages()
    {
        var src = GenOfd(5);
        // "2,5,3-4" → 零基 [1,4,2,3] 经排序合并 → [1,2,3,4]（对齐 Go ParsePageRange 的升序去重语义）
        var bytes = OfdPageSubsetWriter.Write(src, "2,5,3-4");
        var locs = PageLocs(bytes);
        Assert.Equal(4, locs.Count);
        Assert.Contains("UNIQUE_PAGE_MARK_2", ContentText(bytes, locs[0]));
        Assert.Contains("UNIQUE_PAGE_MARK_3", ContentText(bytes, locs[1]));
        Assert.Contains("UNIQUE_PAGE_MARK_4", ContentText(bytes, locs[2]));
        Assert.Contains("UNIQUE_PAGE_MARK_5", ContentText(bytes, locs[3]));
    }

    [Fact]
    public void Write_PageRangeExpression_ChineseComma_AndOutOfRange()
    {
        var src = GenOfd(3);
        var bytes = OfdPageSubsetWriter.Write(src, "1，3");
        Assert.Equal(2, PageLocs(bytes).Count);
        Assert.Throws<ArgumentException>(() => OfdPageSubsetWriter.Write(src, "1-4"));
    }
}
