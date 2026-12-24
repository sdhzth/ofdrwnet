using System.Reflection;
using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>纯托管整形器：方向、GID 映射、连字与 kern 验证。</summary>
public class HarfbuzzShaperTest
{
    private static byte[] Load(string path) => File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();

    [Fact]
    public void Bidi_DetectsArabicAndLatin()
    {
        Assert.Equal(TextDirection.RightToLeft, HarfbuzzShaper.DetectDirection("مرحبا"));
        Assert.Equal(TextDirection.LeftToRight, HarfbuzzShaper.DetectDirection("Hello 中文"));
    }

    [Fact]
    public void Shape_Latin_ProducesGlyphsInLogicalOrder()
    {
        byte[] src = Load(@"C:\Windows\Fonts\candara.ttf");
        if (src.Length == 0) return;
        var font = SfntFont.Parse(src);
        var result = HarfbuzzShaper.Shape(font, "AB");
        Assert.Equal(TextDirection.LeftToRight, result.Direction);
        Assert.Equal(2, result.Glyphs.Count);
        var cmap = CmapTable.Parse(font);
        Assert.Equal(cmap.GlyphIndex('A'), result.Glyphs[0].GlyphId);
        Assert.Equal(cmap.GlyphIndex('B'), result.Glyphs[1].GlyphId);
        Assert.True(result.Glyphs[0].XAdvance > 0);
    }

    [Fact]
    public void Shape_Arabic_ReversesVisualOrder()
    {
        byte[] src = Load(@"C:\Windows\Fonts\candara.ttf");
        if (src.Length == 0) return;
        var result = HarfbuzzShaper.Shape(SfntFont.Parse(src), "اب");
        Assert.Equal(TextDirection.RightToLeft, result.Direction);
        Assert.Equal(2, result.Glyphs.Count);
        Assert.Equal(1, result.Glyphs[0].Cluster); // 视觉顺序：第二个字符在前
    }

    [Fact]
    public void OpenTypeLayout_ParsesGsubGposFeaturesFromRealFont()
    {
        byte[] src = Load(@"C:\Windows\Fonts\segoeui.ttf");
        if (src.Length == 0) return;
        var font = SfntFont.Parse(src);
        var asm = typeof(SfntFont).Assembly;
        var type = asm.GetType("NetOfd.Font.Managed.OpenTypeLayout")!;
        var parse = type.GetMethod("Parse", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        foreach (bool gpos in new[] { false, true })
        {
            var layout = parse.Invoke(null, new object[] { font, gpos })!;
            bool valid = (bool)type.GetProperty("IsValid")!.GetValue(layout)!;
            Assert.True(valid, (gpos ? "GPOS" : "GSUB") + " 应解析成功");
            var features = (System.Collections.IDictionary)type.GetProperty("FeatureIndices")!.GetValue(layout)!;
            Assert.True(features.Contains(gpos ? "kern" : "liga") || features.Count > 0);
        }
    }

    [Fact]
    public void OpenTypeLayout_ScriptSelection_DiffersByScript()
    {
        byte[] src = Load(@"C:\Windows\Fonts\segoeui.ttf");
        if (src.Length == 0) return;
        var font = SfntFont.Parse(src);
        var asm = typeof(SfntFont).Assembly;
        var type = asm.GetType("NetOfd.Font.Managed.OpenTypeLayout")!;
        var parse = type.GetMethod("Parse", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        var select = type.GetMethod("SelectLookups", BindingFlags.Instance | BindingFlags.Public)!;
        foreach (bool gpos in new[] { false, true })
        {
            var layout = parse.Invoke(null, new object[] { font, gpos })!;
            var latn = (System.Collections.Generic.ISet<int>)select.Invoke(layout, new object?[] { "latn", null })!;
            var arab = (System.Collections.Generic.ISet<int>)select.Invoke(layout, new object?[] { "arab", null })!;
            Assert.True(latn.Count > 0 && arab.Count > 0);
            Assert.False(latn.SetEquals(arab), (gpos ? "GPOS" : "GSUB") + " 不同 script 应选中不同 feature/lookup");
        }
    }

    [Fact]
    public void Shape_MarkBase_AppliesAnchorOffsetToCombiningMark()
    {
        byte[] src = Load(@"C:\Windows\Fonts\bahnschrift.ttf");
        if (src.Length == 0) return;
        var font = SfntFont.Parse(src);
        var cmap = CmapTable.Parse(font);
        var result = HarfbuzzShaper.Shape(font, "A\u0300"); // A + combining grave
        Assert.Equal(2, result.Glyphs.Count);
        Assert.Equal(cmap.GlyphIndex('A'), result.Glyphs[0].GlyphId);
        var mark = result.Glyphs[1];
        Assert.NotEqual(0, mark.GlyphId);
        // fontTools 权威：gravecomb anchor(-124,1038) 相对 A anchor(663,1454) → offset (787,416)
        Assert.Equal(787, mark.XOffset);
        Assert.Equal(416, mark.YOffset);
    }

    [Fact]
    public void Shape_FiLigature_UsesPrecomposedGlyphWhenAvailable()
    {
        byte[] src = Load(@"C:\Windows\Fonts\segoeui.ttf");
        if (src.Length == 0) return;
        var font = SfntFont.Parse(src);
        var cmap = CmapTable.Parse(font);
        var result = HarfbuzzShaper.Shape(font, "fi");
        if (cmap.GlyphIndex(0xFB01) != 0)
        {
            Assert.Single(result.Glyphs);
            Assert.Equal(cmap.GlyphIndex(0xFB01), result.Glyphs[0].GlyphId);
        }
        else Assert.Equal(2, result.Glyphs.Count);
    }
}
