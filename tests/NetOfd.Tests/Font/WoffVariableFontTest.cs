using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>WOFF/WOFF2 解码与可变字体实例生成验证（使用真实字体样本）。</summary>
public class WoffVariableFontTest
{
    [Fact]
    public void Woff2_RealSample_TransformedGlyfDecodes()
    {
        string path = @"E:\电子病历\EasyRAG-main\frontend\boxicons.woff2";
        if (!File.Exists(path)) return; // 样本随环境提供
        byte[] data = File.ReadAllBytes(path);
        Assert.True(WoffDecoder.IsWoff(data));
        byte[] sfnt = WoffDecoder.Decode(data);
        var font = SfntFont.Parse(sfnt);
        Assert.True(font.NumGlyphs > 0);
        Assert.True(font.Has("head"));
        Assert.True(font.Has("glyf"));
        Assert.True(font.Has("loca"));
        var outliner = new GlyfOutliner(font);
        int nonEmpty = 0;
        for (ushort gid = 1; gid < Math.Min(font.NumGlyphs, (ushort)64); gid++)
            if (!outliner.GetGlyph(gid).IsEmpty) nonEmpty++;
        Assert.True(nonEmpty > 8, $"变换后应有大量非空字形（实际 {nonEmpty}）");
        // fontTools 交叉验证：boxicons gid=4 前 3 点 (85,832) (171,832) (171,64)
        var g4 = outliner.GetGlyph(4);
        Assert.False(g4.IsEmpty);
        Assert.Equal(85, g4.Points[0].X);
        Assert.Equal(832, g4.Points[0].Y);
        Assert.Equal(171, g4.Points[1].X);
        Assert.Equal(64, g4.Points[2].Y);
    }

    [Fact]
    public void WoffDecoder_RejectsNonWoff()
    {
        Assert.False(WoffDecoder.IsWoff(new byte[64]));
        Assert.Throws<InvalidDataException>(() => WoffDecoder.Decode(new byte[64]));
    }

    [Fact]
    public void VariableFont_NotoSansSCVF_HasAxesAndGeneratesDistinctInstances()
    {
        string path = @"C:\Windows\Fonts\NotoSansSC-VF.ttf";
        if (!File.Exists(path)) return;
        var font = SfntFont.Parse(File.ReadAllBytes(path));
        var vf = VariableFont.Parse(font);
        Assert.True(vf.IsVariable, "NotoSansSC-VF 应为可变字体");
        Assert.Contains(vf.Axes, a => a.Tag == "wght");

        var cmap = CmapTable.Parse(font);
        ushort gid = cmap.GlyphIndex('中');
        Assert.True(gid != 0);
        var light = new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 300 }).GetGlyph(gid);
        var bold = new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 900 }).GetGlyph(gid);
        Assert.False(light.IsEmpty);
        Assert.False(bold.IsEmpty);
        Assert.Equal(light.Points.Count, bold.Points.Count);
        // 极端字重下轮廓点必须发生变化（否则 variation 未生效）
        var normal = new GlyfOutliner(font).GetGlyph(gid);
        int diff = 0;
        for (int i = 0; i < light.Points.Count; i++)
            if (light.Points[i].X != bold.Points[i].X || light.Points[i].Y != bold.Points[i].Y) diff++;
        Assert.True(diff > 0, $"不同 wght 应产生不同轮廓点（实际差异 {diff}）");
        // fontTools 交叉验证：'中' 的 wght peak=1.0，点 1 delta=(31,37)，点 3 delta=(-93,-44)
        Assert.Equal(normal.Points[1].X + 31, bold.Points[1].X);
        Assert.Equal(normal.Points[1].Y + 37, bold.Points[1].Y);
        Assert.Equal(normal.Points[3].X - 93, bold.Points[3].X);
    }

    [Fact]
    public void VariableFont_StaticFont_IsNotVariable()
    {
        string path = @"C:\Windows\Fonts\candara.ttf";
        if (!File.Exists(path)) return;
        var vf = VariableFont.Parse(SfntFont.Parse(File.ReadAllBytes(path)));
        Assert.False(vf.IsVariable);
        Assert.Empty(vf.Axes);
    }
}
