using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>
/// OFDReader 便捷查询 API 测试（对齐 ofdgo Reader 的查询入口）。
/// 用 ofdrw-reader 官方测试样本做跨语言可用的真实数据验证。
/// </summary>
public class OFDReaderConvenienceTest
{
    private const string Res = "E:/电子病历/ofdrw-master/ofdrw-reader/src/test/resources";
    private static string ResFile(string name) => Path.Combine(Res, name);
    private static OFDReader Open(string name) => new(ResFile(name));

    [Fact]
    public void DocStructure_ShouldReturnDocument()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        var doc = reader.DocStructure();
        Assert.NotNull(doc);
        Assert.Same(doc, reader.GetDocument());
        Assert.NotNull(reader.CommonData());
    }

    [Fact]
    public void DocInfo_And_Versions_ShouldNotThrow()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        var info = reader.DocInfo();
        Assert.NotNull(info);
        Assert.NotNull(info!.DocID);
        Assert.NotNull(reader.Versions());
    }

    [Fact]
    public void Permissions_ShouldReturnDefaultsWhenAbsent()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        var p = reader.Permissions();
        Assert.NotNull(p);
        Assert.False(p.Declared);
        Assert.True(p.Printable);
        Assert.True(p.Edit);
    }

    [Fact]
    public void Collections_ShouldReturnEmptyRatherThanNull()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        Assert.NotNull(reader.Outlines());
        Assert.NotNull(reader.Actions());
        Assert.NotNull(reader.Bookmarks());
        Assert.NotNull(reader.CustomTags());
        Assert.NotNull(reader.CustomDatas());
        Assert.NotNull(reader.Extensions());
        Assert.NotNull(reader.Attachments());
        Assert.NotNull(reader.Fonts());
    }

    [Fact]
    public void Fonts_ShouldContainAtLeastOneFont()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        var fonts = reader.Fonts();
        Assert.NotEmpty(fonts);
        var first = fonts.First();
        Assert.NotNull(reader.Font(first.Key));
        // 返回副本：修改不应污染内部缓存
        fonts.Clear();
        Assert.NotEmpty(reader.Fonts());
    }

    [Fact]
    public void PageAreas_ShouldMatchPageCount()
    {
        if (!File.Exists(ResFile("helloworld.ofd"))) return;
        using var reader = Open("helloworld.ofd");
        int count = reader.GetPageCount();
        var areas = reader.PageAreas();
        Assert.Equal(count, areas.Count);
        Assert.All(areas, a => Assert.NotNull(a.PhysicalBox));
        var entries = reader.PageAreaEntries().ToList();
        Assert.Equal(count, entries.Count);
        Assert.Equal(1, entries[0].Page);
    }

    [Fact]
    public void Attachments_ShouldReadRealSamples()
    {
        if (!File.Exists(ResFile("AddAttachment.ofd"))) return;
        using var reader = Open("AddAttachment.ofd");
        var list = reader.Attachments();
        Assert.NotEmpty(list);
        var byName = reader.GetAttachment(list[0].Name);
        Assert.NotNull(byName);
        var byId = reader.AttachmentById(list[0].ID);
        Assert.NotNull(byId);
        var data = reader.AttachmentData(list[0].ID);
        Assert.NotNull(data);
        Assert.NotEmpty(data!);
    }

    [Fact]
    public void CustomTags_ShouldReadInvoiceSample()
    {
        if (!File.Exists(ResFile("发票示例.ofd"))) return;
        using var reader = Open("发票示例.ofd");
        var tags = reader.CustomTags();
        Assert.NotEmpty(tags);
        Assert.All(tags, t => Assert.False(string.IsNullOrEmpty(t.TypeID)));
    }

    [Fact]
    public void MultiDoc_DocInfo_ShouldFollowCdDoc()
    {
        if (!File.Exists(ResFile("chineseDir.ofd"))) return;
        using var reader = Open("chineseDir.ofd");
        var first = reader.DocInfo();
        Assert.NotNull(first);
        // 单文档样本切回默认后仍可正常查询
        reader.CdDefaultDoc();
        Assert.NotNull(reader.DocInfo());
    }
}
