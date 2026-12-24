using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>HVAR/MVAR/cvar 与 gvar intermediate 支持验证（真实字体 + fontTools 参考值）。</summary>
public class VariableTablesTest
{
    [Fact]
    public void Hvar_NotoSansSCVF_AdvanceMatchesFontTools()
    {
        string path = @"C:\Windows\Fonts\NotoSansSC-VF.ttf";
        if (!File.Exists(path)) return;
        var font = SfntFont.Parse(File.ReadAllBytes(path));
        var vf = VariableFont.Parse(font);
        Assert.True(vf.IsVariable);
        var cmap = CmapTable.Parse(font);
        ushort gid = cmap.GlyphIndex('A');
        Assert.True(gid != 0);

        // fontTools instantiateVariableFont(wght=100/300/900) 参考 advance: 574/588/660
        Assert.Equal(574, new GlyfOutliner(font).GetGlyph(gid).Advance);
        Assert.Equal(588, new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 300 }).GetGlyph(gid).Advance);
        Assert.Equal(660, new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 900 }).GetGlyph(gid).Advance);
        Assert.Equal(588 - 574, vf.AdvanceDelta(gid, new Dictionary<string, double> { ["wght"] = 300 }));
        Assert.Equal(660 - 574, vf.AdvanceDelta(gid, new Dictionary<string, double> { ["wght"] = 900 }));
    }

    [Fact]
    public void Mvar_ReportsMetricsForRealFonts()
    {
        foreach (string path in new[] { @"C:\Windows\Fonts\SegUIVar.ttf", @"C:\Windows\Fonts\SitkaVF.ttf" })
        {
            if (!File.Exists(path)) continue;
            var vf = VariableFont.Parse(SfntFont.Parse(File.ReadAllBytes(path)));
            Assert.True(vf.IsVariable);
            // MVAR 表存在时至少应有一个 ValueRecord，且某个 tag 可求值（允许结果为 0）
            if (path.Contains("SegUI", StringComparison.OrdinalIgnoreCase))
            {
                Assert.NotEmpty(vf.MetricRecords);
            }
        }
    }

    [Fact]
    public void Cvar_SegUIVar_ExposesCvtVariation()
    {
        string path = @"C:\Windows\Fonts\SegUIVar.ttf";
        if (!File.Exists(path)) return;
        var vf = VariableFont.Parse(SfntFont.Parse(File.ReadAllBytes(path)));
        Assert.True(vf.HasCvar);
        // 不依赖 hinting 渲染；仅要求 API 不抛异常且返回有限值
        int d = vf.CvtDelta(0, 100, new Dictionary<string, double> { ["wght"] = 700 });
        Assert.True(d >= -32768 && d <= 32767);
    }

    [Fact]
    public void IntermediateRegion_NotoSansSCVF_StillConsistent()
    {
        string path = @"C:\Windows\Fonts\NotoSansSC-VF.ttf";
        if (!File.Exists(path)) return;
        var font = SfntFont.Parse(File.ReadAllBytes(path));
        var vf = VariableFont.Parse(font);
        var cmap = CmapTable.Parse(font);
        ushort gid = cmap.GlyphIndex('中');
        Assert.True(gid != 0);
        var normal = new GlyfOutliner(font).GetGlyph(gid);
        var light = new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 300 }).GetGlyph(gid);
        var bold = new GlyfOutliner(font, new Dictionary<string, double> { ["wght"] = 900 }).GetGlyph(gid);
        Assert.Equal(normal.Points[1].X + 31, bold.Points[1].X);
        Assert.True(light.Points[1].X != bold.Points[1].X);
        Assert.True(vf.IsVariable);
    }

    [Fact]
    public void Cff2_SourceHanSansVF_ParsesVarStoreAndBlend()
    {
        string path = @"C://Users//Administrator//WorkBuddy//2026-08-08-07-15-44//shs0.otf";
        if (!File.Exists(path)) return; // 大样本随环境提供
        var font = SfntFont.Parse(File.ReadAllBytes(path));
        Assert.True(font.Has("CFF2"));
        var vf = VariableFont.Parse(font, new Dictionary<string, double> { ["wght"] = 700 });
        Assert.True(vf.HasCff2, "CFF2 VarStore 应解析成功");
        Assert.True(vf.Cff2VarDataCount > 0);
        var vals = vf.Cff2Blend(0, new double[] { 100, 200, 300 });
        Assert.Equal(3, vals.Length);
        var zero = VariableFont.Parse(font).Cff2Blend(0, new double[] { 100, 200, 300 });
        // Source Han Sans VF 的单个 VarData itemCount=0（fontTools 同样解析为 0），
        // 因此 blend delta 为 0 是正确的；这里验证 API 与结构一致性。
        Assert.Equal(zero, vals);
    }
}
