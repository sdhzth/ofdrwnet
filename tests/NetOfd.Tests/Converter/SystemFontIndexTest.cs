using NetOfd.Font;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 跨平台字体递归索引回归：覆盖「按文件名定位」「按字体内部族名定位」
/// 以及 <c>OwnPdfFontRegistry.LoadSystemFont</c> 在 CI/容器字体名不一致时的回退。
/// </summary>
public sealed class SystemFontIndexTest
{
    [Fact]
    public void FindByFileName_ShouldLocateSystemFont()
    {
        var path = SystemFontIndex.FindByFileName("simhei.ttf");
        Assert.NotNull(path);
        Assert.True(File.Exists(path));
        Assert.Equal("simhei.ttf", Path.GetFileName(path), ignoreCase: true);
    }

    [Fact]
    public void FindByFileName_ShouldAcceptStemWithoutExtension()
    {
        var withExt = SystemFontIndex.FindByFileName("simhei.ttf");
        var stem = SystemFontIndex.FindByFileName("simhei");
        Assert.NotNull(withExt);
        Assert.Equal(withExt, stem);
    }

    [Fact]
    public void FindByFileName_MissingFont_ShouldReturnNull()
    {
        Assert.Null(SystemFontIndex.FindByFileName("netofd-nonexistent-font-9f3e2a.ttf"));
    }

    [Theory]
    [InlineData("SimHei")]
    [InlineData("黑体")]
    public void FindByFamily_ShouldMatchLocalizedAndEnglishNames(string family)
    {
        var path = SystemFontIndex.FindByFamily(family);
        Assert.NotNull(path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void LoadSystemFont_ShouldFindFontEvenWhenMappedFileNameIsAbsent()
    {
        // CI/精简容器中的中文字体文件名可能不是 simhei.ttf（如 FZ...TTF），
        // LoadSystemFont 应在文件名未命中后回退到字体内部 name 表族名匹配。
        var bytes = OwnPdfFontRegistry.LoadSystemFont("SimSun");
        Assert.NotNull(bytes);
        Assert.True(bytes.Length > 1024);
    }
}
