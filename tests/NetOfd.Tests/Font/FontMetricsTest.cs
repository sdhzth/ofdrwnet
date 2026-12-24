using NetOfd.Font;
using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>
/// 纯托管字体度量（cmap + hmtx）回归：与 fontTools 对思源黑体 OTF 的实测值逐字符一致。
/// 零 SkiaSharp / 零平台 API。
/// </summary>
public class FontMetricsTest
{
    [Theory]
    [InlineData('A', 0.608)]
    [InlineData('g', 0.564)]
    [InlineData('中', 1.0)]
    [InlineData('文', 1.0)]
    [InlineData('字', 1.0)]
    public void Sans_ManagedAdvance_MatchesFontTools(char c, double expected)
    {
        var bytes = EmbeddedFonts.SansBytes;
        Assert.NotNull(bytes);
        var font = SfntFont.Parse(bytes!);
        var metrics = FontMetrics.TryCreate(font);
        Assert.NotNull(metrics);
        Assert.Equal(expected, metrics!.GetAdvanceRatio(c), 6);
    }

    [Fact]
    public void Serif_ManagedAdvance_CjkIsFullWidth()
    {
        var bytes = EmbeddedFonts.SerifBytes;
        Assert.NotNull(bytes);
        var metrics = FontMetrics.TryCreate(SfntFont.Parse(bytes!));
        Assert.NotNull(metrics);
        Assert.Equal(1.0, metrics!.GetAdvanceRatio('中'), 6);
    }

    [Fact]
    public void OfdFont_MeasureCharWidth_UsesManagedMetrics()
    {
        using var font = new OFDFont("Noto Sans CJK SC", "Noto Sans CJK SC");
        // 该字体名在系统中通常不存在；应回退内置思源黑体，中文按全宽、A 按 0.608。
        Assert.Equal(1.0f, font.GetCharWidthScale('中'), 3);
        Assert.Equal(0.608f, font.GetCharWidthScale('A'), 3);
    }
}
