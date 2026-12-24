using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>
/// 纯托管字体 subset：按字符集合裁剪 TTF(sfnt/glyf) 字体，重建 cmap/glyf/loca/hmtx/maxp/hhea。
/// 不依赖 harfbuzz/fontTools/SkiaSharp；跨平台。CFF/可变表引用 GID，裁剪会失配，故显式拒绝。
/// </summary>
public static class FontSubsetter
{
    /// <summary>按 Unicode 码点集合裁剪；返回可直接由 <see cref="SfntFont.Parse"/> 解析的新 sfnt 字节。</summary>
    public static byte[] Subset(byte[] fontData, IEnumerable<uint> codepoints)
    {
        ArgumentNullException.ThrowIfNull(fontData);
        ArgumentNullException.ThrowIfNull(codepoints);
        var font = SfntFont.Parse(fontData);
        if (!font.IsTrueType)
            throw new NotSupportedException("subset 目前仅支持 glyf/loca 轮廓字体；CFF/CFF2 请先用字体工具转换。");
        if (font.Has("fvar") || font.Has("gvar") || font.Has("CFF2"))
            throw new NotSupportedException("subset 暂不支持可变字体；请先生成静态实例。");

        var cmap = CmapTable.Parse(font);
        var wanted = new SortedSet<uint>();
        foreach (var cp in codepoints) if (cp <= 0x10FFFF) wanted.Add(cp);
        if (wanted.Count == 0) throw new ArgumentException("字符集合为空", nameof(codepoints));

        // 字符 -> 原 GID；GID 集合含 0（.notdef），并补齐 composite 依赖闭包
        var cpToOld = new Dictionary<uint, ushort>();
        var gids = new SortedSet<ushort> { 0 };
        foreach (var cp in wanted)
        {
            ushort g = cmap.GlyphIndex(cp);
            if (g != 0) { cpToOld[cp] = g; gids.Add(g); }
        }
        var glyphs = new GlyfOutliner(font); // 触发一次完整性校验（坏 glyf 尽早失败）
        ExpandCompositeClosure(font, gids);

        var oldToNew = new Dictionary<ushort, ushort>();
        ushort next = 0;
        foreach (var g in gids) oldToNew[g] = next++;
        int newCount = oldToNew.Count;
        var cpToNew = new Dictionary<uint, ushort>();
        foreach (var kv in cpToOld) cpToNew[kv.Key] = oldToNew[kv.Value];

        // ---- glyf/loca ----
        var (gData, gOff, _) = font.Table("glyf");
        var (lData, lOff, _) = font.Table("loca");
        bool longLoca = SfntFont.U16(font.Data, FontTableOffset(font, "head") + 50) == 1;
        var glyf = new MemoryStream();
        var loca = new MemoryStream();
        WriteLoca(0);
        foreach (var oldGid in gids)
        {
            int s = LocaOffset(lData, lOff, oldGid, longLoca);
            int e = LocaOffset(lData, lOff, (ushort)(oldGid + 1), longLoca);
            if (e > s && s >= 0 && e <= gData.Length - gOff)
            {
                glyf.Write(gData, gOff + s, e - s);
                while (glyf.Length % 4 != 0) glyf.WriteByte(0);
            }
            WriteLoca((uint)glyf.Length);
        }
        var newGlyf = glyf.ToArray();
        var newLoca = loca.ToArray();

        void WriteLoca(uint v)
        {
            Span<byte> b = stackalloc byte[4];
            if (longLoca) BinaryPrimitives.WriteUInt32BigEndian(b, v);
            else BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)(v / 2));
            loca.Write(b[..(longLoca ? 4 : 2)]);
        }

        // ---- hmtx（全部 GID 均写完整度量）与 hhea ----
        var (hData, hOff, _) = font.Table("hmtx");
        int oldHMetrics = font.Has("hhea") ? SfntFont.U16(font.Data, FontTableOffset(font, "hhea") + 34) : font.NumGlyphs;
        if (oldHMetrics <= 0) oldHMetrics = font.NumGlyphs;
        var hmtx = new MemoryStream();
        foreach (var oldGid in gids)
        {
            int p = hOff + (oldGid < oldHMetrics ? oldGid * 4 : (oldHMetrics - 1) * 4);
            if (p + 4 <= hData.Length) hmtx.Write(hData, p, 4);
            else hmtx.Write(hData, hOff + (oldHMetrics - 1) * 4, 4);
        }
        var newHmtx = hmtx.ToArray();

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("cmap", BuildCmap(cpToNew)),
            ("glyf", newGlyf),
            ("head", CopyTable(font, "head")),
            ("hhea", PatchHhea(font, newCount)),
            ("hmtx", newHmtx),
            ("loca", newLoca),
            ("maxp", PatchMaxp(font, newCount)),
        };
        foreach (var tag in new[] { "name", "post", "OS/2", "gasp" })
            if (font.Has(tag)) tables.Add((tag, CopyTable(font, tag)));
        tables.Sort((a, b) => string.CompareOrdinal(a.Tag, b.Tag));
        return SfntWriter.Write(0x00010000u, tables);
    }

    private static int FontTableOffset(SfntFont font, string tag) => font.Table(tag).Offset;
    private static byte[] CopyTable(SfntFont font, string tag)
    {
        var (d, o, len) = font.Table(tag);
        return d.AsSpan(o, len).ToArray();
    }

    private static int LocaOffset(byte[] d, int off, ushort gid, bool longLoca)
        => longLoca ? (int)SfntFont.U32(d, off + gid * 4) : SfntFont.U16(d, off + gid * 2) * 2;

    private static void ExpandCompositeClosure(SfntFont font, SortedSet<ushort> gids)
    {
        var (d, off, _) = font.Table("glyf");
        var (l, lOff, _) = font.Table("loca");
        bool longLoca = SfntFont.U16(font.Data, FontTableOffset(font, "head") + 50) == 1;
        var queue = new Queue<ushort>(gids);
        while (queue.Count > 0)
        {
            ushort gid = queue.Dequeue();
            int s = LocaOffset(l, lOff, gid, longLoca);
            int e = LocaOffset(l, lOff, (ushort)(gid + 1), longLoca);
            if (e - s < 10) continue;
            int p = off + s;
            if (SfntFont.I16(d, p) >= 0) continue;
            p += 10;
            ushort flags;
            do
            {
                if (p + 4 > d.Length) break;
                flags = SfntFont.U16(d, p);
                ushort comp = SfntFont.U16(d, p + 2);
                p += 4;
                p += (flags & 1) != 0 ? 4 : 2;
                if ((flags & 8) != 0) p += 2;
                else if ((flags & 64) != 0) p += 4;
                else if ((flags & 128) != 0) p += 8;
                if ((flags & 0x100) != 0) p += 2; // USE_MY_METRICS
                if ((flags & 0x200) != 0) p += 2; // OVERLAP_SIMPLE
                if (gids.Add(comp)) queue.Enqueue(comp);
            } while ((flags & 32) != 0);
        }
    }

    /// <summary>重建 cmap：BMP 用 format 4，非 BMP 用 format 12（platform 3/10）。</summary>
    private static byte[] BuildCmap(IReadOnlyDictionary<uint, ushort> cpToNew)
    {
        var bmp = cpToNew.Where(kv => kv.Key <= 0xFFFF).OrderBy(kv => kv.Key).ToArray();
        var full = cpToNew.Where(kv => kv.Key > 0xFFFF).OrderBy(kv => kv.Key).ToArray();
        int sub4Len = bmp.Length == 0 ? 0 : 16 + (bmp.Length + 1) * 8;
        int sub12Len = full.Length == 0 ? 0 : 16 + full.Length * 12;
        int total = 4 + 8 * (bmp.Length == 0 ? 0 : 1) + 8 * (full.Length == 0 ? 0 : 1) + sub4Len + sub12Len;
        var result = new byte[total];
        int p = 0;
        void W16(int pos, int v) => BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(pos), (ushort)v);
        void W32(int pos, uint v) => BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(pos), v);
        W16(p, 0); W16(p + 2, (ushort)((bmp.Length == 0 ? 0 : 1) + (full.Length == 0 ? 0 : 1))); p += 4;
        int sub4 = bmp.Length == 0 ? 0 : p + 8 * (bmp.Length == 0 ? 0 : 1);
        if (bmp.Length != 0)
        {
            W16(p, 3); W16(p + 2, 1); W32(p + 4, (uint)sub4); p += 8;
        }
        int sub12 = full.Length == 0 ? 0 : p;
        if (full.Length != 0)
        {
            W16(p, 3); W16(p + 2, 10); W32(p + 4, (uint)sub12); p += 8;
        }
        if (bmp.Length != 0)
        {
            int s = sub4;
            W16(s, 4); W16(s + 2, sub4Len); W16(s + 4, 0); W16(s + 6, (ushort)((bmp.Length + 1) * 2));
            // endCode[] / startCode[] / idDelta[] / idRangeOffset[]
            for (int i = 0; i < bmp.Length; i++) W16(s + 14 + i * 2, (ushort)bmp[i].Key);
            W16(s + 14 + bmp.Length * 2, 0xFFFF); // 哨兵
            W16(s + 16 + bmp.Length * 2, 0); // reservedPad
            int startBase = s + 16 + (bmp.Length + 1) * 2;
            int deltaBase = startBase + (bmp.Length + 1) * 2;
            int rangeBase = deltaBase + (bmp.Length + 1) * 2;
            for (int i = 0; i < bmp.Length; i++)
            {
                W16(startBase + i * 2, (ushort)bmp[i].Key);
                W16(deltaBase + i * 2, unchecked((ushort)(bmp[i].Value - bmp[i].Key)));
                W16(rangeBase + i * 2, 0);
            }
            W16(startBase + bmp.Length * 2, 0xFFFF);
            W16(deltaBase + bmp.Length * 2, 1);
            W16(rangeBase + bmp.Length * 2, 0);
        }
        if (full.Length != 0)
        {
            int s = sub12;
            W16(s, 12); W16(s + 2, 0); W32(s + 4, (uint)sub12Len);
            W32(s + 8, 0); W32(s + 12, (uint)full.Length);
            for (int i = 0; i < full.Length; i++)
            {
                int q = s + 16 + i * 12;
                W32(q, full[i].Key); W32(q + 4, full[i].Key); W32(q + 8, full[i].Value);
            }
        }
        return result;
    }

    private static byte[] PatchMaxp(SfntFont font, int count)
    {
        var b = CopyTable(font, "maxp");
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4), (ushort)count);
        return b;
    }

    private static byte[] PatchHhea(SfntFont font, int count)
    {
        var b = CopyTable(font, "hhea");
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(34), (ushort)count);
        return b;
    }
}
