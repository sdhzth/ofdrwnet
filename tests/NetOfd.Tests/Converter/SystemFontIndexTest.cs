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

    [Fact]
    public void FindByFamily_ShouldMatchFamilyRecordedInFontNameTable()
    {
        // 不假设 CI 一定安装了某个具体族名（如 SimHei）：CI 常用 wqy-zenhei.ttc 充当
        // simhei.ttf，其 name 表族名并不是 "SimHei"。改为取一个实际存在的字体文件，
        // 断言按该字体自身登记的族名能被 FindByFamily 精确索引到。
        string? path = SystemFontIndex.FindByFileName("simhei.ttf")
            ?? SystemFontIndex.FindByFileName("simsun.ttc")
            ?? SystemFontIndex.FindByFileName("arial.ttf");
        Assert.NotNull(path);
        var family = SystemFontIndex.GetPrimaryFamilyName(path!);
        Assert.False(string.IsNullOrWhiteSpace(family));
        var found = SystemFontIndex.FindByFamily(family);
        Assert.NotNull(found);
        Assert.True(File.Exists(found));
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
