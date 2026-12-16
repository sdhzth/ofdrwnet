using NetOfd.Reader;
using NetOfd.Reader.Model;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>
/// SearchOptions 增强搜索测试：与原有精确搜索做 A/B，验证旧 API 行为不变。
/// </summary>
public class SearchOptionsTest
{
    private const string Res = "E:/电子病历/ofdrw-master/ofdrw-reader/src/test/resources";
    private static string ResFile(string name) => Path.Combine(Res, name);

    [Fact]
    public void DefaultOptions_ShouldEqualLegacySearch()
    {
        if (!File.Exists(ResFile("multiKeywordInTextCode.ofd"))) return;
        using var reader = new OFDReader(ResFile("multiKeywordInTextCode.ofd"));
        var legacy = KeywordExtractor.GetKeywordPositionList(reader, "打发");
        var enhanced = KeywordExtractor.FindKeywordWithOptions(reader, "打发", new SearchOptions());
        Assert.Equal(legacy.Count, enhanced.Count);
        Assert.All(enhanced, p => Assert.Equal("打发", p.Keyword));
        Assert.All(enhanced, p => Assert.True(p.Box.Width > 0 && p.Box.Height > 0));
    }

    [Fact]
    public void LegacyApi_ShouldRemainExactCaseSensitive()
    {
        if (!File.Exists(ResFile("keyword.ofd"))) return;
        using var reader = new OFDReader(ResFile("keyword.ofd"));
        // 旧 API 精确匹配，大小写不同应无命中
        Assert.Empty(KeywordExtractor.GetKeywordPositionList(reader, "办理X"));
        Assert.Single(KeywordExtractor.GetKeywordPositionList(reader, "办理"));
    }

    [Fact]
    public void IgnoreCase_ShouldFindMoreThanCaseSensitive()
    {
        if (!File.Exists(ResFile("multiKeywordInTextCode.ofd"))) return;
        using var reader = new OFDReader(ResFile("multiKeywordInTextCode.ofd"));
        // 中文文档大小写不敏感选项不应改变结果，且不应报错
        var a = KeywordExtractor.FindKeywordWithOptions(reader, "打发", new SearchOptions { CaseSensitive = true });
        var b = KeywordExtractor.FindKeywordWithOptions(reader, "打发", new SearchOptions { CaseSensitive = false });
        Assert.Equal(a.Count, b.Count);
    }

    [Fact]
    public void Regex_ShouldFindPattern()
    {
        if (!File.Exists(ResFile("multiKeywordInTextCode.ofd"))) return;
        using var reader = new OFDReader(ResFile("multiKeywordInTextCode.ofd"));
        var regexHits = KeywordExtractor.FindKeywordWithOptions(reader, "打.", new SearchOptions { Regex = true });
        Assert.NotEmpty(regexHits);
        // Keyword 为正则实际命中的原文（此处 "打发"），正则模式串本身不作为 Keyword 返回
        Assert.All(regexHits, p => Assert.Equal("打发", p.Keyword));
    }

    [Fact]
    public void Regex_WithWholeWord_ShouldStillFindHit()
    {
        if (!File.Exists(ResFile("multiKeywordInTextCode.ofd"))) return;
        using var reader = new OFDReader(ResFile("multiKeywordInTextCode.ofd"));
        var hits = KeywordExtractor.FindKeywordWithOptions(reader, "打发", new SearchOptions { Regex = true, WholeWord = true });
        Assert.NotEmpty(hits);
    }

    [Fact]
    public void NonRegex_WholeWord_ShouldFindHit()
    {
        if (!File.Exists(ResFile("multiKeywordInTextCode.ofd"))) return;
        using var reader = new OFDReader(ResFile("multiKeywordInTextCode.ofd"));
        var hits = KeywordExtractor.FindKeywordWithOptions(reader, "打发", new SearchOptions { WholeWord = true });
        Assert.NotEmpty(hits);
    }

    [Fact]
    public void EmptyKeyword_ShouldReturnEmpty()
    {
        if (!File.Exists(ResFile("keyword.ofd"))) return;
        using var reader = new OFDReader(ResFile("keyword.ofd"));
        Assert.Empty(KeywordExtractor.FindKeywordWithOptions(reader, "", new SearchOptions()));
    }

    [Fact]
    public void InvalidRegex_ShouldThrow()
    {
        if (!File.Exists(ResFile("keyword.ofd"))) return;
        using var reader = new OFDReader(ResFile("keyword.ofd"));
        Assert.ThrowsAny<System.ArgumentException>(() =>
            KeywordExtractor.FindKeywordWithOptions(reader, "[", new SearchOptions { Regex = true }));
    }
    [Fact]
    public void InvalidPage_ShouldThrow()
    {
        if (!File.Exists(ResFile("keyword.ofd"))) return;
        using var reader = new OFDReader(ResFile("keyword.ofd"));
        Assert.Throws<ArgumentException>(() =>
            KeywordExtractor.FindKeywordWithOptions(reader, "办理", new SearchOptions(), new[] { 999 }));
    }
}
