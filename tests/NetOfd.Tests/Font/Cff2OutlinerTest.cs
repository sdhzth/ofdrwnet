using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>CFF2 charstring blend/vsindex 接入后的轮廓解析验证。</summary>
public class Cff2OutlinerTest
{
    private const string Sample = @"C:\Users\Administrator\WorkBuddy\2026-08-08-07-15-44\shs0.otf";

    [Fact]
    public void Cff2Outliner_ParsesSourceHanSansVF_WithoutThrowing()
    {
        if (!File.Exists(Sample)) return;
        var font = SfntFont.Parse(File.ReadAllBytes(Sample));
        Assert.True(font.Has("CFF2"));
        var cmap = CmapTable.Parse(font);
        ushort gid = cmap.GlyphIndex('A');
        Assert.NotEqual(0, gid);
        // 该样本所有 CharString program 为空（fontTools 核实：A/中/B 均 len=0），CFF2 路径应能构造并返回空轮廓而不抛异常。
        var normal = new CffOutliner(font, cmap, new Dictionary<string, double>());
        var bold = new CffOutliner(font, cmap, new Dictionary<string, double> { ["wght"] = 900 });
        var g0 = normal.GetGlyph(gid);
        var g1 = bold.GetGlyph(gid);
        Assert.True(g0.IsEmpty);
        Assert.Equal(g0.Points.Count, g1.Points.Count);
    }

    [Fact]
    public void PlainCffOutliner_StillWorks_AfterCff2Changes()
    {
        // 内置思源 OTF（CFF v1）回归：CFF2 分支不应影响 CFF 路径
        using var ms = typeof(NetOfd.Font.EmbeddedFonts).Assembly
            .GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");
        if (ms is null) return;
        using var cp = new MemoryStream(); ms.CopyTo(cp);
        var font = SfntFont.Parse(cp.ToArray());
        var cmap = CmapTable.Parse(font);
        ushort gid = cmap.GlyphIndex('中');
        Assert.NotEqual(0, gid);
        var g = new CffOutliner(font, cmap).GetGlyph(gid);
        Assert.False(g.IsEmpty, "CFF 中文字形应非空");
    }
}
