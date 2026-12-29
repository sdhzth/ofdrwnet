using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>cmap 表：字符 → 字形索引。支持 format 0 / 4 / 6 / 12 / 13。</summary>
public sealed class CmapTable
{
    private readonly Dictionary<uint, ushort> _map = new();

    /// <summary>是否含可用的 Unicode cmap 子表（platform 0 或 3，且子表结构合法）。</summary>
    public bool HasUnicodeCmap { get; private set; }

    private CmapTable() { }

    public static CmapTable Parse(SfntFont font)
    {
        var result = new CmapTable();
        if (!font.Has("cmap")) return result;
        var (data, off, _) = font.Table("cmap");
        if (off < 0 || off + 4 > data.Length) return result;
        int version = SfntFont.U16(data, off);
        if (version != 0) return result;
        int n = SfntFont.U16(data, off + 2);
        if (off + 4 + n * 8 > data.Length) return result;
        // 优先 Unicode 子表（platform 3 的 1/10 编码，或 platform 0），跳过越界/损坏子表。
        // 对齐 ofdgo cmapNeedsRebuild：仅接受结构合法的 format 0/4/6/12/13，避免损坏或
        // 非 Unicode 子表（如 format 14、Mac Roman）被误选后返回空映射或越界异常。
        int best = -1, bestScore = -1;
        for (int i = 0; i < n; i++)
        {
            int p = off + 4 + i * 8;
            ushort platform = SfntFont.U16(data, p), encoding = SfntFont.U16(data, p + 2);
            uint sub = SfntFont.U32(data, p + 4);
            if (sub < 4u + 8u * (uint)n) continue;
            long s = (long)off + sub;
            if (s + 2 > data.Length) continue;
            ushort fmt = SfntFont.U16(data, (int)s);
            if (!IsValidSubtable(data, (int)s, fmt)) continue;
            int score = platform switch
            {
                3 when encoding == 10 => 100, // UCS-4
                3 when encoding == 1 => 90,  // BMP
                0 => 80,
                _ => 10,
            };
            if (score > bestScore) { bestScore = score; best = (int)s; }
            if (platform is 0 or 3) result.HasUnicodeCmap = true;
        }
        if (best < 0) return result;
        switch (SfntFont.U16(data, best))
        {
            case 0: Parse0(data, best, result._map); break;
            case 4: Parse4(data, best, result._map); break;
            case 6: Parse6(data, best, result._map); break;
            case 12: Parse12(data, best, result._map); break;
            case 13: Parse13(data, best, result._map); break;
        }
        return result;
    }

    /// <summary>校验 format 0/4/6/12/13 子表的段表与偏移边界，防止损坏 cmap 导致越界或错读。</summary>
    private static bool IsValidSubtable(byte[] d, int s, ushort fmt)
    {
        if (fmt == 0)
        {
            // format(2) + length(2) + language(2) + 256 字节 glyphIdArray
            return s + 6 <= d.Length &&
                   SfntFont.U16(d, s + 2) >= 262 &&
                   SfntFont.U16(d, s + 2) <= d.Length - s;
        }
        if (fmt == 6)
        {
            if (s + 10 > d.Length) return false;
            int length = SfntFont.U16(d, s + 2);
            int entryCount = SfntFont.U16(d, s + 6);
            return length >= 10 && length <= d.Length - s &&
                   entryCount <= (length - 10) / 2;
        }
        if (fmt == 13)
        {
            if (s + 16 > d.Length) return false;
            uint length = SfntFont.U32(d, s + 4);
            uint groups = SfntFont.U32(d, s + 12);
            if (length < 16 || length > (uint)(d.Length - s) || groups > (length - 16) / 12) return false;
            for (uint i = 0; i < groups; i++)
            {
                int p = s + 16 + (int)i * 12;
                if (SfntFont.U32(d, p) > SfntFont.U32(d, p + 4)) return false;
            }
            return true;
        }
        if (fmt == 4)
        {
            if (s + 16 > d.Length) return false;
            int length = SfntFont.U16(d, s + 2);
            int segX2 = SfntFont.U16(d, s + 6);
            int segs = segX2 / 2;
            if (segX2 == 0 || (segX2 & 1) != 0 || (length & 1) != 0 ||
                length > d.Length - s || 16 + 8 * segs > length) return false;
            int endBase = s + 14;
            int startBase = endBase + segX2 + 2;
            int deltaBase = startBase + segX2;
            int rangeBase = deltaBase + segX2;
            int glyphStart = 16 + 8 * segs;
            int previous = -1;
            for (int i = 0; i < segs; i++)
            {
                int end = SfntFont.U16(d, endBase + i * 2);
                int start = SfntFont.U16(d, startBase + i * 2);
                if (end < start || start <= previous ||
                    (i == segs - 1 && (start != 0xFFFF || end != 0xFFFF))) return false;
                previous = end;
                int pos = 16 + 6 * segs + 2 * i;
                int ro = SfntFont.U16(d, rangeBase + i * 2);
                if (ro != 0 && ((ro & 1) != 0 ||
                    pos + ro < glyphStart ||
                    pos + ro + 2 * (end - start + 1) > length)) return false;
            }
            return true;
        }
        if (fmt == 12)
        {
            if (s + 16 > d.Length) return false;
            uint length = SfntFont.U32(d, s + 4);
            uint groups = SfntFont.U32(d, s + 12);
            return length >= 16 && length <= (uint)(d.Length - s) && groups <= (length - 16) / 12;
        }
        return false;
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

    /// <summary>format 0：字节编码表，256 个 GID。</summary>
    private static void Parse0(byte[] d, int s, Dictionary<uint, ushort> map)
    {
        for (uint c = 0; c < 256; c++)
            map[c] = d[s + 6 + (int)c];
    }

    /// <summary>format 6：trimmed 表，连续 firstCode..firstCode+entryCount-1。</summary>
    private static void Parse6(byte[] d, int s, Dictionary<uint, ushort> map)
    {
        uint first = SfntFont.U16(d, s + 4);
        int count = SfntFont.U16(d, s + 6);
        for (int i = 0; i < count; i++)
            map[first + (uint)i] = SfntFont.U16(d, s + 10 + i * 2);
    }

    /// <summary>format 13：many-to-one 组映射，组内所有字符共用同一 GID（非递增）。</summary>
    private static void Parse13(byte[] d, int s, Dictionary<uint, ushort> map)
    {
        uint n = SfntFont.U32(d, s + 12);
        for (uint i = 0; i < n; i++)
        {
            int p = s + 16 + (int)i * 12;
            if (p + 12 > d.Length) break;
            uint start = SfntFont.U32(d, p), end = SfntFont.U32(d, p + 4);
            uint gid = SfntFont.U32(d, p + 8);
            for (uint c = start; c <= end && c - start < 0x10000; c++)
                map[c] = unchecked((ushort)gid);
        }
    }
}
