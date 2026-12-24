using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>纯托管字体引擎（不依赖 SkiaSharp）解析真实字体的验证。</summary>
public class ManagedFontEngineTest
{
    // 优先 Windows 自带 candara.ttf；跨平台回退到任意系统 TrueType 字体（需 glyf 表）
    private static string CandaraPath
    {
        get
        {
            var candidates = new List<string> { @"C:\Windows\Fonts\candara.ttf" };
            string? env = Environment.GetEnvironmentVariable("NETOFD_FONTS");
            if (!string.IsNullOrEmpty(env) && Directory.Exists(env))
                candidates.AddRange(Directory.GetFiles(env, "*.ttf"));
            foreach (var dir in new[]
            {
                "/usr/share/fonts/truetype/liberation2",
                "/usr/share/fonts/truetype/dejavu",
                "/usr/share/fonts/truetype",
                "/usr/share/fonts",
                "/Library/Fonts",
            })
            {
                if (Directory.Exists(dir))
                    candidates.AddRange(Directory.GetFiles(dir, "*.ttf", SearchOption.AllDirectories));
            }
            return candidates.FirstOrDefault(File.Exists) ?? @"C:\Windows\Fonts\candara.ttf";
        }
    }

    private static byte[] ReadCandara()
    {
        var path = CandaraPath;
        if (!File.Exists(path))
            Assert.Skip("[FONT-SKIP] 本机无 TrueType 字体（需 glyf 表）");
        return File.ReadAllBytes(path);
    }

    [Fact]
    public void SfntFont_ParseTrueType_Header()
    {
        var font = SfntFont.Parse(ReadCandara());
        Assert.True(font.IsTrueType);
        Assert.True(font.UnitsPerEm > 0);
        Assert.True(font.NumGlyphs > 100);
        Assert.True(font.Has("cmap"));
        Assert.True(font.Has("glyf"));
        Assert.True(font.Has("loca"));
        Assert.True(font.Has("hmtx"));
        Assert.True(font.Has("head"));
    }

    [Fact]
    public void CmapTable_AsciiLetters_MapToNonZeroGid()
    {
        var font = SfntFont.Parse(ReadCandara());
        var cmap = CmapTable.Parse(font);
        foreach (char c in "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789")
        {
            ushort gid = cmap.GlyphIndex(c);
            Assert.True(gid != 0, $"字符 '{c}' 应有非零 GID");
        }
        // .notdef 缺失字符
        Assert.Equal((ushort)0, cmap.GlyphIndex(char.MaxValue));
    }

    [Fact]
    public void GlyfOutliner_AsciiGlyphs_HaveContoursAndPoints()
    {
        var font = SfntFont.Parse(ReadCandara());
        var cmap = CmapTable.Parse(font);
        var glyf = new GlyfOutliner(font);
        bool hasOffCurve = false;
        foreach (char c in "Aag0")
        {
            ushort gid = cmap.GlyphIndex(c);
            var glyph = glyf.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"字符 '{c}' (gid={gid}) 应有轮廓");
            Assert.NotEmpty(glyph.ContourEnds);
            Assert.True(glyph.Advance > 0, $"字符 '{c}' advance 应正数");
            Assert.Equal(glyph.ContourEnds[^1] + 1, glyph.Points.Count);
            Assert.Contains(glyph.Points, p => p.OnCurve);
            hasOffCurve |= glyph.Points.Any(p => !p.OnCurve);
        }
        // 纯直线字形（如某些字体的 A/0）可全为 on-curve，只要求整份字体存在二次曲线控制点。
        Assert.True(hasOffCurve, "字体应含至少一个 off-curve 控制点");
    }

    [Fact]
    public void GlyfOutliner_GidsAreDistinct()
    {
        var font = SfntFont.Parse(ReadCandara());
        var cmap = CmapTable.Parse(font);
        var glyf = new GlyfOutliner(font);
        ushort a = cmap.GlyphIndex('a'), b = cmap.GlyphIndex('b');
        Assert.NotEqual(a, b);
        var ga = glyf.GetGlyph(a);
        var gb = glyf.GetGlyph(b);
        Assert.NotEqual(ga.Points.Count, gb.Points.Count);
    }

    [Fact]
    public void SfntFont_TtcCollection_ParsesFirstFont()
    {
        // msyh.ttc 中文场景禁用；仅验证解析器不崩（若系统存在）
        string ttc = @"C:\Windows\Fonts\simsun.ttc";
        if (!File.Exists(ttc)) return;
        var font = SfntFont.Parse(File.ReadAllBytes(ttc));
        Assert.True(font.NumGlyphs > 100);
        Assert.True(font.Has("cmap"));
    }
}
