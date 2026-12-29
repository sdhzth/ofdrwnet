using System.Buffers.Binary;
using System.Reflection;
using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>字体健壮性回归：损坏 cmap 子表跳过、抹除占位 CFF 字形规范化。</summary>
public class FontRobustnessTest
{
    private static byte[] BuildMinimalSfnt(byte[] cmap)
    {
        const int headLen = 54, maxpLen = 6;
        int cmapOff = 12 + 3 * 16;
        int headOff = cmapOff + cmap.Length;
        int maxpOff = headOff + headLen;
        var d = new byte[maxpOff + maxpLen];

        void U16(int p, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(p), v);
        void U32(int p, uint v) => BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(p), v);
        void Tag(int p, string s)
        {
            for (int i = 0; i < 4; i++) d[p + i] = (byte)s[i];
        }

        U32(0, 0x00010000); U16(4, 3);
        Tag(12, "cmap"); U32(12 + 8, (uint)cmapOff); U32(12 + 12, (uint)cmap.Length);
        Tag(28, "head"); U32(28 + 8, (uint)headOff); U32(28 + 12, headLen);
        Tag(44, "maxp"); U32(44 + 8, (uint)maxpOff); U32(44 + 12, maxpLen);
        Buffer.BlockCopy(cmap, 0, d, cmapOff, cmap.Length);
        U16(headOff + 18, 1000); // unitsPerEm
        U16(maxpOff + 4, 2);     // numGlyphs
        return d;
    }

    /// <summary>构造含一条合法 format 4 子表（'A' → GID 66）的 cmap，可指定第一条记录是否为损坏子表。</summary>
    private static byte[] BuildCmap(bool corruptFirst, ushort firstPlatform, ushort secondPlatform)
    {
        const int goodOff = 32;
        var cmap = new byte[64];
        void U16(int p, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(p), v);
        U16(0, 0); U16(2, 2);

        // record 0：offset 20
        U16(4, firstPlatform); U16(6, 1); BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), corruptFirst ? 20u : goodOff);
        // record 1：offset 32（合法）
        U16(12, secondPlatform); U16(14, 3); BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(16), goodOff);

        if (corruptFirst)
        {
            U16(20, 4); U16(22, 0); // format 4，length=0、segCountX2=0 → 非法
        }
        U16(goodOff, 4);        // format
        U16(goodOff + 2, 32);   // length = 16 + 8 * 2
        U16(goodOff + 6, 4);    // segCountX2 = 4 (2 段)
        U16(goodOff + 14, 0x0041); U16(goodOff + 16, 0xFFFF); // endCode[2]
        U16(goodOff + 20, 0x0041); U16(goodOff + 22, 0xFFFF); // startCode[2]
        U16(goodOff + 24, 1);      U16(goodOff + 26, 1);      // idDelta[2] → 'A' + 1 = 66
        return cmap;
    }

    [Fact]
    public void CmapTable_SkipsCorruptSubtable_AndDetectsUnicode()
    {
        var font = SfntFont.Parse(BuildMinimalSfnt(BuildCmap(true, 3, 0)));
        var cmap = CmapTable.Parse(font);
        Assert.Equal(66, cmap.GlyphIndex('A'));
        Assert.True(cmap.HasUnicodeCmap);
    }

    [Fact]
    public void CmapTable_NonUnicodeOnly_HasNoUnicodeCmap()
    {
        var font = SfntFont.Parse(BuildMinimalSfnt(BuildCmap(false, 1, 1)));
        var cmap = CmapTable.Parse(font);
        Assert.Equal(66, cmap.GlyphIndex('A'));
        Assert.False(cmap.HasUnicodeCmap);
    }

    private static byte[] BuildSingleSubtableCmap(ushort platform, ushort encoding, int subLen, Action<byte[], int> fill)
    {
        int off = 12;
        var cmap = new byte[off + subLen];
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(0), 0);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(4), platform);
        BinaryPrimitives.WriteUInt16BigEndian(cmap.AsSpan(6), encoding);
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(8), (uint)off);
        fill(cmap, off);
        return cmap;
    }

    [Fact]
    public void CmapTable_Format0_ByteEncoding()
    {
        var cmap = BuildSingleSubtableCmap(3, 1, 262, (d, s) =>
        {
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s), 0);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 2), 262);
            d[s + 6 + 'A'] = 7;
            d[s + 6 + 'B'] = 9;
        });
        var parsed = CmapTable.Parse(SfntFont.Parse(BuildMinimalSfnt(cmap)));
        Assert.True(parsed.HasUnicodeCmap);
        Assert.Equal(7, parsed.GlyphIndex('A'));
        Assert.Equal(9, parsed.GlyphIndex('B'));
        Assert.Equal(0, parsed.GlyphIndex('C'));
    }

    [Fact]
    public void CmapTable_Format6_TrimmedTable()
    {
        var cmap = BuildSingleSubtableCmap(3, 1, 16, (d, s) =>
        {
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s), 6);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 2), 16);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 4), 0x0041);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 6), 3);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 10), 11);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 12), 12);
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s + 14), 13);
        });
        var parsed = CmapTable.Parse(SfntFont.Parse(BuildMinimalSfnt(cmap)));
        Assert.Equal(11, parsed.GlyphIndex('A'));
        Assert.Equal(13, parsed.GlyphIndex('C'));
        Assert.Equal(0, parsed.GlyphIndex('D'));
    }

    [Fact]
    public void CmapTable_Format13_ManyToOneGroups_AndCorruptRejected()
    {
        var cmap = BuildSingleSubtableCmap(3, 10, 28, (d, s) =>
        {
            BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(s), 13);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(s + 4), 28);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(s + 12), 1);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(s + 16), 0x4E00);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(s + 20), 0x4E02);
            BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(s + 24), 55);
        });
        var parsed = CmapTable.Parse(SfntFont.Parse(BuildMinimalSfnt(cmap)));
        Assert.True(parsed.HasUnicodeCmap);
        // format 13 为 many-to-one：组内所有字符同一 GID，不随字符递增
        Assert.Equal(55, parsed.GlyphIndex(0x4E00));
        Assert.Equal(55, parsed.GlyphIndex(0x4E01));
        Assert.Equal(55, parsed.GlyphIndex(0x4E02));
        Assert.Equal(0, parsed.GlyphIndex(0x4E03));

        // start > end 的非法 format 13 子表必须被拒绝
        BinaryPrimitives.WriteUInt32BigEndian(cmap.AsSpan(12 + 20), 0x4DFF);
        var bad = CmapTable.Parse(SfntFont.Parse(BuildMinimalSfnt(cmap)));
        Assert.Equal(0, bad.GlyphIndex(0x4E00));
        Assert.False(bad.HasUnicodeCmap);
    }

    [Fact]
    public void CffOutliner_ScrubbedCharstring_ProducesEmptyOutline()
    {
        using var s = typeof(NetOfd.Font.EmbeddedFonts).Assembly
            .GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");
        Assert.NotNull(s);
        using var ms = new MemoryStream();
        s!.CopyTo(ms);
        var outliner = new CffOutliner(SfntFont.Parse(ms.ToArray()));
        const ushort gid = 100;
        var normal = outliner.GetGlyph(gid);
        Assert.NotEmpty(normal.Points);

        var field = typeof(CffOutliner).GetField("_charStrings", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var charStrings = (List<byte[]>)field.GetValue(outliner)!;
        foreach (byte fill in new byte[] { 0x00, 0x01 })
        {
            charStrings[gid] = Enumerable.Repeat(fill, 64).ToArray();
            var glyph = outliner.GetGlyph(gid);
            Assert.Empty(glyph.Points);
            Assert.Empty(glyph.ContourEnds);
            Assert.Equal(normal.Advance, glyph.Advance);
        }
    }
}
