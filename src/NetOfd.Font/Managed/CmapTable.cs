using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>cmap 表：字符 → 字形索引。支持 format 4 (BMP) 与 format 12 (UCS-4)。</summary>
public sealed class CmapTable
{
    private readonly Dictionary<uint, ushort> _map = new();

    private CmapTable() { }

    public static CmapTable Parse(SfntFont font)
    {
        var result = new CmapTable();
        if (!font.Has("cmap")) return result;
        var (data, off, _) = font.Table("cmap");
        int version = SfntFont.U16(data, off);
        if (version != 0) return result;
        int n = SfntFont.U16(data, off + 2);
        // 优先 Unicode 子表（platform 3 的 1/10 编码，或 platform 0）
        int best = -1, bestScore = -1;
        for (int i = 0; i < n; i++)
        {
            int p = off + 4 + i * 8;
            ushort platform = SfntFont.U16(data, p), encoding = SfntFont.U16(data, p + 2);
            uint sub = SfntFont.U32(data, p + 4);
            int score = platform switch
            {
                3 when encoding == 10 => 100, // UCS-4
                3 when encoding == 1 => 90,  // BMP
                0 => 80,
                _ => 10,
            };
            if (score > bestScore) { bestScore = score; best = (int)sub; }
        }
        if (best < 0) return result;
        int s = off + best;
        ushort fmt = SfntFont.U16(data, s);
        switch (fmt)
        {
            case 4: Parse4(data, s, result._map); break;
            case 12: Parse12(data, s, result._map); break;
        }
        return result;
    }

    /// <summary>返回字符的 GID；0 表示缺失（.notdef）。</summary>
    public ushort GlyphIndex(char c) => GlyphIndex((uint)c);
    public ushort GlyphIndex(uint codepoint)
    {
        return _map.TryGetValue(codepoint, out var g) ? g : (ushort)0;
    }

    private static void Parse4(byte[] d, int s, Dictionary<uint, ushort> map)
    {
        int segX2 = SfntFont.U16(d, s + 6);
        int segs = segX2 / 2;
        int endBase = s + 14, startBase = endBase + segX2 + 2, deltaBase = startBase + segX2, rangeBase = deltaBase + segX2;
        for (int i = 0; i < segs; i++)
        {
            ushort end = SfntFont.U16(d, endBase + i * 2);
            ushort start = SfntFont.U16(d, startBase + i * 2);
            short delta = SfntFont.I16(d, deltaBase + i * 2);
            ushort ro = SfntFont.U16(d, rangeBase + i * 2);
            if (start == 0xFFFF && end == 0xFFFF) continue;
            for (uint c = start; c <= end && c != 0xFFFF; c++)
            {
                ushort gid;
                if (ro == 0) gid = unchecked((ushort)(c + delta));
                else
                {
                    int p = rangeBase + i * 2 + ro + (int)(c - start) * 2;
                    if (p + 2 > d.Length) continue;
                    ushort g = SfntFont.U16(d, p);
                    gid = g == 0 ? (ushort)0 : unchecked((ushort)(g + delta));
                }
                map[c] = gid;
            }
        }
    }

    private static void Parse12(byte[] d, int s, Dictionary<uint, ushort> map)
    {
        uint n = SfntFont.U32(d, s + 12);
        for (uint i = 0; i < n; i++)
        {
            int p = s + 16 + (int)i * 12;
            if (p + 12 > d.Length) break;
            uint start = SfntFont.U32(d, p), end = SfntFont.U32(d, p + 4);
            uint gid = SfntFont.U32(d, p + 8);
            for (uint c = start; c <= end && c - start < 0x10000; c++)
                map[c] = unchecked((ushort)(gid + (c - start)));
        }
    }
}
