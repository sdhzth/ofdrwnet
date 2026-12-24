using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>纯托管 CFF/OTF 解析器验证：内置思源黑体（CID-keyed CFF）。</summary>
public class ManagedCffFontTest
{
    private static byte[] LoadEmbedded(string name)
    {
        using var s = typeof(NetOfd.Font.EmbeddedFonts).Assembly.GetManifestResourceStream(name);
        Assert.NotNull(s);
        using var ms = new MemoryStream();
        s!.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] Sans => LoadEmbedded("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");

    [Fact]
    public void SfntFont_EmbeddedOtf_IsCff()
    {
        var font = SfntFont.Parse(Sans);
        Assert.False(font.IsTrueType);
        Assert.True(font.Has("CFF "));
        Assert.True(font.NumGlyphs > 10000);
        Assert.Equal(1000, font.UnitsPerEm);
    }

    [Fact]
    public void CmapTable_ChineseChars_MapToNonZeroGid()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        foreach (char c in "中文电子病历字体轮廓解析")
        {
            ushort gid = cmap.GlyphIndex(c);
            Assert.True(gid != 0, $"字符 '{c}' 应有非零 GID");
        }
    }

    [Fact]
    public void CffOutliner_ChineseAndAscii_HaveContours()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        var cff = new CffOutliner(font, cmap);
        foreach (char c in "中文电子病历字体轮廓解析")
        {
            ushort gid = cmap.GlyphIndex(c);
            var glyph = cff.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"字符 '{c}' (gid={gid}) 应有 CFF 轮廓");
            Assert.NotEmpty(glyph.Points);
            Assert.NotEmpty(glyph.ContourEnds);
            Assert.True(glyph.Advance > 0);
        }
        // ASCII 字形通过 LocalSubrs + callsubr 组装轮廓，覆盖 CFF 缺陷回归：
        // Private DICT Subrs=op19、SubrBias(<1240)=107、GlobalSubr 默认位置。
        foreach (char c in "ABabc8")
        {
            ushort gid = cmap.GlyphIndex(c);
            Assert.True(gid != 0, $"字符 '{c}' 应有非零 GID");
            var glyph = cff.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"字符 '{c}' (gid={gid}) 依赖 callsubr，应有 CFF 轮廓");
            Assert.True(glyph.Points.Count >= 8, $"'{c}' 轮廓点数过少：{glyph.Points.Count}");
            Assert.True(glyph.Advance > 0);
        }
    }

    /// <summary>
    /// CFF 根因回归：Private DICT 的 Subrs 必须是 op19（曾误读为 op51 导致 local subrs 全空），
    /// 且 SubrBias 首档为 107（曾写成 0 导致 callsubr 索引越界）。
    /// </summary>
    [Fact]
    public void CffOutliner_SubrBiasThreeTiers()
    {
        // SubrBias 已提升为 CffOutliner.internal static（InternalsVisibleTo），无需反射嵌套类。
        // op19（LocalSubrs）的正确性由 CffOutliner_ChineseAndAscii_HaveContours 的 ABabc8 断言覆盖。
        Assert.Equal(107, CffOutliner.SubrBias(158)); // 思源 OTF FD11 有 158 个 local subr
        Assert.Equal(107, CffOutliner.SubrBias(1239));
        Assert.Equal(1131, CffOutliner.SubrBias(2000));
        Assert.Equal(1131, CffOutliner.SubrBias(33899));
        Assert.Equal(32768, CffOutliner.SubrBias(40000));
    }

    /// <summary>
    /// Type2 charstring 回归：op29 = callgsubr（调用全局子例程），28 = 16-bit 有符号整数。
    /// 此前误把 29 当 32-bit 整数读取，导致 '!'/'N'/'m'/'n' 及大量中文（含 callgsubr）轮廓丢失。
    /// '!' 字节码含 0x1D(callgsubr)，'8' 同时含 0x1C(28) 与 0x1D(callgsubr)，二者均有可见轮廓。
    /// </summary>
    [Fact]
    public void CffOutliner_CallgsubrAndShortInt_ProduceContours()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        var cff = new CffOutliner(font, cmap);
        // 用 fontTools 核实：'!' 的 bytecode 含 0x1D(callgsubr)，'8' 同时含 0x1C(28) 与 0x1D(callgsubr)。
        foreach (char c in "!8")
        {
            ushort gid = cmap.GlyphIndex(c);
            var glyph = cff.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"'{c}' 的 charstring 含 callgsubr/28 数字编码，应解析出轮廓");
            Assert.True(glyph.Points.Count >= 8, $"'{c}' 轮廓点数过少：{glyph.Points.Count}");
        }
    }

    /// <summary>
    /// 全 BMP 普查回归（fontTools 交叉验证）：这些字的 charstring 走 callgsubr(op29)，
    /// 修复前 C# 把 op29 当 32-bit int 读，导致 118 个字形轮廓全空（真实丢字）。
    /// </summary>
    [Fact]
    public void CffOutliner_CallgsubrGlyphs_HaveContours()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        var cff = new CffOutliner(font, cmap);
        foreach (char c in "Nmn他招箱羊")
        {
            ushort gid = cmap.GlyphIndex(c);
            Assert.True(gid != 0, $"'{c}' 应有非零 GID");
            var glyph = cff.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"'{c}' (gid={gid}) 依赖 callgsubr，修复后应有轮廓");
            Assert.True(glyph.Points.Count >= 8, $"'{c}' 轮廓点数过少：{glyph.Points.Count}");
        }
    }

    /// <summary>
    /// 全 BMP 普查最后的 5 个残留丢字：FD9 深层 subr + 多 hintmask。
    /// 根因：hintmask 宽度应按「stem 对数 + mask 前栈上剩余操作数对数」求 ceil(/8)，
    /// 此前只算 stem 对数，mask 少读 1 字节 → 后续字节码错位 → 轮廓全空。
    /// </summary>
    [Fact]
    public void CffOutliner_HintmaskWidth_ComplexGlyphsHaveContours()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        var cff = new CffOutliner(font, cmap);
        foreach (char c in "嘞幛磺陶额")
        {
            ushort gid = cmap.GlyphIndex(c);
            Assert.True(gid != 0, $"'{c}' 应有非零 GID");
            var glyph = cff.GetGlyph(gid);
            Assert.False(glyph.IsEmpty, $"'{c}' (gid={gid}) 依赖正确 hintmask 宽度，修复后应有轮廓");
            Assert.True(glyph.Points.Count >= 8, $"'{c}' 轮廓点数过少：{glyph.Points.Count}");
        }
    }

    /// <summary>
    /// Type2 vh/hvcurveto 操作数可为 4n+1：末尾多出的 1 个参数是末段曲线的
    /// dxc/dyc（原本隐含为 0 的分量）。此前用 Count - Count%4 丢弃该参数，
    /// 导致数字 '5' 等多条曲线终点偏移、轮廓畸变（心电图参数行数字乱码）。
    /// 真值来自 fontTools 对思源黑体 cid00022 的解析：
    /// M262 -13 C385 -13 502 78 502 238 C502 400 402 472 281 472 ...
    /// </summary>
    [Fact]
    public void CffOutliner_HvCurvetoTrailingOperand_MatchesFontTools()
    {
        var font = SfntFont.Parse(Sans);
        var cmap = CmapTable.Parse(font);
        var cff = new CffOutliner(font, cmap);
        var glyph = cff.GetGlyph(cmap.GlyphIndex('5'));

        // 前 7 个点必须与 fontTools 真值逐点一致（含 2 个 off-curve 控制点）。
        var expected = new (int X, int Y, bool On)[]
        {
            (262, -13, true), (385, -13, false), (502, 78, false), (502, 238, true),
            (502, 400, false), (402, 472, false), (281, 472, true),
        };
        Assert.True(glyph.Points.Count >= expected.Length,
            $"'5' 轮廓点数过少：{glyph.Points.Count}");
        for (int i = 0; i < expected.Length; i++)
        {
            var p = glyph.Points[i];
            Assert.Equal(expected[i].X, p.X);
            Assert.Equal(expected[i].Y, p.Y);
            Assert.Equal(expected[i].On, p.OnCurve);
        }
        // 修复前为 33 点（末段重复），修复后为 32 点。
        Assert.Equal(32, glyph.Points.Count);
    }

    [Fact]
    public void CffOutliner_Notdef_ParsesWithoutCrash()
    {
        var font = SfntFont.Parse(Sans);
        var cff = new CffOutliner(font);
        var glyph = cff.GetGlyph(0);
        // 思源 .notdef 是可见方框，不要求为空；只验证解析不崩溃且轮廓数据合理。
        Assert.True(glyph.ContourEnds.Count == 0 || glyph.ContourEnds[^1] < glyph.Points.Count);
    }
}
