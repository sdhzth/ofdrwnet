using System.Buffers.Binary;
using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>字体 subset 与 repair：纯托管实现验证。</summary>
public class FontSubsetterTest
{
    private static byte[] Load(string path) => File.Exists(path) ? File.ReadAllBytes(path) : Array.Empty<byte>();

    [Fact]
    public void Subset_Candara_KeepsRequestedCharacters()
    {
        byte[] src = Load(@"C:\Windows\Fonts\candara.ttf");
        if (src.Length == 0) return;
        var original = SfntFont.Parse(src);
        var subset = FontSubsetter.Subset(src, new uint[] { 'A', 'B', '中' });
        var font = SfntFont.Parse(subset);
        Assert.True(font.NumGlyphs > 1 && font.NumGlyphs < original.NumGlyphs,
            $"字形数应裁剪（原 {original.NumGlyphs} → 新 {font.NumGlyphs}）");
        var cmap = CmapTable.Parse(font);
        Assert.NotEqual(0, cmap.GlyphIndex('A'));
        Assert.NotEqual(0, cmap.GlyphIndex('B'));
        Assert.Equal(0, cmap.GlyphIndex('Z')); // 未请求的字符应不存在
        var outliner = new GlyfOutliner(font);
        Assert.False(outliner.GetGlyph(cmap.GlyphIndex('A')).IsEmpty);
    }

    [Fact]
    public void Repair_ProducesValidDirectoryAndChecksums()
    {
        byte[] src = Load(@"C:\Windows\Fonts\candara.ttf");
        if (src.Length == 0) return;
        byte[] repaired = FontRepairer.Repair(src);
        var font = SfntFont.Parse(repaired);
        Assert.True(font.Has("head") && font.Has("glyf"));
        // head.checkSumAdjustment 应使整字体 checksum 为 0xB1B0AFBA
        uint whole = 0;
        for (int p = 0; p < repaired.Length; p += 4)
        {
            uint v = 0;
            for (int i = 0; i < 4 && p + i < repaired.Length; i++) v |= (uint)repaired[p + i] << (24 - i * 8);
            whole = unchecked(whole + v);
        }
        Assert.Equal(0xB1B0AFBAu, whole);
        // 目录 offset 4 字节对齐且递增
        ushort n = BinaryPrimitives.ReadUInt16BigEndian(repaired.AsSpan(4));
        uint prev = 0;
        for (int i = 0; i < n; i++)
        {
            int p = 12 + i * 16;
            uint off = BinaryPrimitives.ReadUInt32BigEndian(repaired.AsSpan(p + 8));
            Assert.Equal(0u, off % 4);
            Assert.True(off >= prev);
            prev = off;
        }
    }

    [Fact]
    public void Subset_Then_Repair_RoundTrip()
    {
        byte[] src = Load(@"C:\Windows\Fonts\candara.ttf");
        if (src.Length == 0) return;
        var subset = FontSubsetter.Subset(src, new uint[] { 'A', 'B' });
        byte[] repaired = FontRepairer.Repair(subset);
        var font = SfntFont.Parse(repaired);
        var cmap = CmapTable.Parse(font);
        Assert.NotEqual(0, cmap.GlyphIndex('A'));
        Assert.False(new GlyfOutliner(font).GetGlyph(cmap.GlyphIndex('A')).IsEmpty);
    }
}
