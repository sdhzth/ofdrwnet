using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace NetOfd.Font.Managed;

/// <summary>
/// WOFF/WOFF2 → sfnt 解码器（纯 BCL：zlib 用 ZLibStream，Brotli 用 BrotliStream）。
/// <para>
/// WOFF1：完整实现（表数据解压 + 重组 sfnt + 边界/校验）。参考 Go internal/base/font/woff.go
/// DecodeWOFF 的校验项（长度、4 字节对齐、表不重叠、padding 为零）。
/// </para>
/// <para>
/// WOFF2：实现未变换表（Brotli 压缩流 + base128 目录 + 已知 tag 表）；
/// 对 glyf/loca/hmtx 的 transform version!=0 明确抛异常（变换算法属独立工作量），
/// 不做静默降级，避免输出错误字形。
/// </para>
/// </summary>
public static class WoffDecoder
{
    private const uint Woff1 = 0x774F4646u; // 'wOFF'
    private const uint Woff2 = 0x774F4632u; // 'wOF2'

    /// <summary>是否为 WOFF/WOFF2 数据。</summary>
    public static bool IsWoff(byte[] data)
        => data.Length >= 4 && (SfntFont.U32(data, 0) == Woff1 || SfntFont.U32(data, 0) == Woff2);

    /// <summary>解码 WOFF/WOFF2 为 OpenType sfnt 字节（可直接交给 SfntFont.Parse）。</summary>
    public static byte[] Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length < 4) throw new InvalidDataException("字体数据太短");
        return SfntFont.U32(data, 0) switch
        {
            Woff1 => DecodeWoff1(data),
            Woff2 => DecodeWoff2(data),
            _ => throw new InvalidDataException("非 WOFF/WOFF2 数据")
        };
    }

    // ---------------- WOFF 1.0 ----------------

    private static byte[] DecodeWoff1(byte[] d)
    {
        if (d.Length < 44 || SfntFont.U32(d, 8) != (uint)d.Length || SfntFont.U16(d, 14) != 0)
            throw new InvalidDataException("非法 WOFF 头");
        int count = SfntFont.U16(d, 12);
        if (count == 0 || count > (d.Length - 44) / 20) throw new InvalidDataException("非法 WOFF 表数量");
        uint declaredSfntSize = SfntFont.U32(d, 16);
        uint flavor = SfntFont.U32(d, 4);
        if (flavor != 0x00010000u && flavor != 0x4F54544Fu && flavor != 0x74727565u)
            throw new InvalidDataException($"未知 WOFF flavor 0x{flavor:X8}");

        var tables = new List<(string Tag, int Offset, int Comp, int Orig, uint Checksum)>(count);
        var ranges = new List<(int Start, int End)>(count);
        long total = 12L + 16L * count;
        for (int i = 0; i < count; i++)
        {
            int p = 44 + i * 20;
            string tag = SfntFont.Ascii(d, p, 4);
            uint off = SfntFont.U32(d, p + 4), comp = SfntFont.U32(d, p + 8), orig = SfntFont.U32(d, p + 12);
            uint checksum = SfntFont.U32(d, p + 16);
            total += (orig + 3) & ~3u;
            if (off < 44 + 20 * count || off % 4 != 0 || comp > orig || (long)off + comp > d.Length || total > int.MaxValue)
                throw new InvalidDataException($"非法 WOFF 表 {tag}");
            if (tables.Exists(t => t.Tag == tag)) throw new InvalidDataException($"重复 WOFF 表 {tag}");
            tables.Add((tag, (int)off, (int)comp, (int)orig, checksum));
            ranges.Add(((int)off, (int)(off + comp)));
        }
        if (total != declaredSfntSize) throw new InvalidDataException("WOFF totalSfntSize 不匹配");

        // 表数据区必须紧邻目录、4 字节对齐、无空隙
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        int expect = 44 + 20 * count;
        foreach (var r in ranges)
        {
            if (r.Start != ((expect + 3) & ~3)) throw new InvalidDataException("WOFF 表区间不连续");
            expect = r.End;
        }
        ValidateOptionalBlocks(d, expect, 24);

        // 解压表并按 tag 排序写入 sfnt
        var decoded = new List<(string Tag, byte[] Data)>(count);
        foreach (var t in tables)
        {
            byte[] body;
            if (t.Comp == t.Orig)
            {
                body = new byte[t.Orig];
                Buffer.BlockCopy(d, t.Offset, body, 0, t.Orig);
            }
            else
            {
                try
                {
                    using var input = new MemoryStream(d, t.Offset, t.Comp, writable: false);
                    using var z = new ZLibStream(input, CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    z.CopyTo(output);
                    body = output.ToArray();
                }
                catch (InvalidDataException ex) { throw new InvalidDataException($"WOFF 表 {t.Tag} 解压失败", ex); }
                if (body.Length != t.Orig) throw new InvalidDataException($"WOFF 表 {t.Tag} 解压长度不符");
            }
            decoded.Add((t.Tag, body));
        }
        return SerializeSfnt(flavor, decoded);
    }

    private static void ValidateOptionalBlocks(byte[] d, int end, int fields, int stride = 12)
    {
        // WOFF1: meta@20, priv@32（12 字节间隔）；WOFF2: meta@28, priv@44（16 字节间隔）
        for (int i = 0; i < 2; i++)
        {
            int pos = fields + i * stride;
            if (pos + 8 > d.Length) return;
            uint off = SfntFont.U32(d, pos), len = SfntFont.U32(d, pos + 4);
            if (off == 0)
            {
                if (len != 0) throw new InvalidDataException("WOFF 可选块偏移为 0 但长度非 0");
                continue;
            }
            if (len == 0 || off != (uint)((end + 3) & ~3) || (long)off + len > d.Length)
                throw new InvalidDataException("WOFF 可选块越界");
            for (long p = end; p < off; p++) if (d[p] != 0) throw new InvalidDataException("WOFF 块间 padding 非零");
            end = (int)(off + len);
        }
    }

    // ---------------- WOFF 2.0 ----------------

    // WOFF2 已知标签表（规范 Appendix A），索引 0..62；63 表示后跟 4 字节自定义 tag。
    private static readonly string[] KnownTags =
    [
        "cmap", "head", "hhea", "hmtx", "maxp", "name", "OS/2", "post", "cvt ", "fpgm",
        "glyf", "loca", "prep", "CFF ", "VORG", "EBDT", "EBLC", "gasp", "hdmx", "kern",
        "LTSH", "PCLT", "VDMX", "vhea", "vmtx", "BASE", "GDEF", "GPOS", "GSUB", "EBSC",
        "JSTF", "MATH", "CBDT", "CBLC", "COLR", "CPAL", "SVG ", "sbix", "acnt", "avar",
        "bdat", "bloc", "bsln", "cvar", "fdsc", "feat", "fmtx", "fvar", "gvar", "hsty",
        "just", "lcar", "mort", "morx", "opbd", "prop", "trak", "Zapf", "Silf", "Glat",
        "Gloc", "Feat", "Sill"
    ];

    private static byte[] DecodeWoff2(byte[] d)
    {
        if (d.Length < 48 || SfntFont.U32(d, 0) != Woff2 || SfntFont.U32(d, 8) != (uint)d.Length)
            throw new InvalidDataException("非法 WOFF2 头");
        uint flavor = SfntFont.U32(d, 4);
        if (SfntFont.Ascii(d, 4, 4) == "ttcf") throw new InvalidDataException("WOFF2 字体集合暂不支持");
        int count = SfntFont.U16(d, 12);
        if (count == 0 || count > (d.Length - 48) / 2) throw new InvalidDataException("非法 WOFF2 表数量");

        var tags = new List<string>(count);
        var sizes = new List<int>(count);
        var originalSizes = new List<int>(count);
        var transformed = new HashSet<string>(StringComparer.Ordinal);
        int pos = 48;
        long total = 0;
        for (int i = 0; i < count; i++)
        {
            if (pos >= d.Length) throw new InvalidDataException("WOFF2 目录截断");
            byte flags = d[pos++];
            string tag;
            int index = flags & 63;
            if (index == 63)
            {
                if (pos + 4 > d.Length) throw new InvalidDataException("WOFF2 tag 截断");
                tag = SfntFont.Ascii(d, pos, 4); pos += 4;
            }
            else tag = KnownTags[index];
            if (tags.Contains(tag)) throw new InvalidDataException($"重复 WOFF2 表 {tag}");
            int orig = (int)ReadBase128(d, ref pos);
            int version = flags >> 6;
            bool changed = version != 0;
            if (tag == "glyf" || tag == "loca")
            {
                if (version != 0 && version != 3) throw new InvalidDataException($"非法 WOFF2 {tag} 变换版本 {version}");
                changed = version == 0; // glyf/loca 的 version 3 表示"未变换"（规范约定）
            }
            else if (version != 0 && !(tag == "hmtx" && version == 1))
                throw new InvalidDataException($"WOFF2 表 {tag} 变换版本 {version} 暂不支持");
            // 目录顺序：origLength，随后（仅变换表）transformLength。
            // 压缩流中按 transformLength 排列，解码后重建为 origLength。
            int size = changed ? (int)ReadBase128(d, ref pos) : orig;
            if (changed)
            {
                transformed.Add(tag);
                if (tag == "loca" && size != 0) throw new InvalidDataException("WOFF2 loca 变换长度非 0");
            }
            originalSizes.Add(orig);
            total += size;
            tags.Add(tag); sizes.Add(size);
        }
        uint compressedLen = SfntFont.U32(d, 20);
        long end = (long)pos + compressedLen;
        if (end > d.Length) throw new InvalidDataException("WOFF2 压缩数据越界");
        ValidateOptionalBlocks(d, (int)end, 28); // WOFF2: meta@28, priv@40（均 12 字节间隔）

        byte[] body;
        try
        {
            using var input = new MemoryStream(d, pos, (int)compressedLen, writable: false);
            using var br = new BrotliStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            br.CopyTo(output);
            body = output.ToArray();
        }
        catch (InvalidDataException ex) { throw new InvalidDataException("WOFF2 Brotli 解压失败", ex); }
        if (body.Length != total) throw new InvalidDataException($"WOFF2 解压长度不符（期望 {total}，实际 {body.Length}）");

        var decoded = new List<(string, byte[])>(count);
        int p = 0;
        for (int i = 0; i < count; i++)
        {
            int len = sizes[i];
            if (p + len > body.Length) throw new InvalidDataException("WOFF2 表数据越界");
            var bytes = new byte[len];
            Buffer.BlockCopy(body, p, bytes, 0, len);
            p += len;
            decoded.Add((tags[i], bytes));
        }
        if (transformed.Count > 0) ApplyWoff2Transforms(decoded, transformed);
        return SerializeSfnt(flavor, decoded);
    }

    /// <summary>应用 WOFF2 表变换：glyf/loca 成对解码；hmtx 依赖 glyf 的 xMin。</summary>
    private static void ApplyWoff2Transforms(List<(string Tag, byte[] Data)> tables, HashSet<string> transformed)
    {
        int gi = tables.FindIndex(t => t.Tag == "glyf");
        int li = tables.FindIndex(t => t.Tag == "loca");
        int hi = tables.FindIndex(t => t.Tag == "hmtx");
        if (gi < 0 || li < 0) throw new InvalidDataException("WOFF2 变换缺少 glyf/loca 表");
        var head = tables.Find(t => t.Tag == "head");
        var maxp = tables.Find(t => t.Tag == "maxp");
        var hhea = tables.Find(t => t.Tag == "hhea");
        if (head.Data is null || maxp.Data is null) throw new InvalidDataException("WOFF2 变换缺少 head/maxp 表");
        int indexFormat = SfntFont.I16(head.Data, 50);
        int numGlyphs = SfntFont.U16(maxp.Data, 4);
        var (glyf, loca) = Woff2Transforms.DecodeGlyf(tables[gi].Data, numGlyphs);
        tables[gi] = ("glyf", glyf);
        tables[li] = ("loca", loca);
        // head.indexToLocFormat 与 transform 中的 indexFormat 保持一致（通常已一致）
        BinaryPrimitives.WriteInt16BigEndian(head.Data.AsSpan(50), (short)indexFormat);
        if (transformed.Contains("hmtx") && hi >= 0 && hhea.Data is not null)
        {
            int nhm = SfntFont.U16(hhea.Data, 34);
            int[] xmins = new int[numGlyphs];
            int pos = 0;
            for (int gid = 0; gid < numGlyphs; gid++)
            {
                int start = indexFormat == 0 ? SfntFont.U16(loca, gid * 2) * 2 : (int)SfntFont.U32(loca, gid * 4);
                int end = indexFormat == 0 ? SfntFont.U16(loca, gid * 2 + 2) * 2 : (int)SfntFont.U32(loca, gid * 4 + 4);
                if (end > start + 10 && start + 2 <= glyf.Length)
                    xmins[gid] = SfntFont.I16(glyf, start + 2);
                pos = end;
            }
            _ = pos;
            tables[hi] = ("hmtx", Woff2Transforms.DecodeHmtx(tables[hi].Data, numGlyphs, nhm, xmins));
        }
    }

    private static uint ReadBase128(byte[] d, ref int pos)
    {
        uint value = 0;
        for (int i = 0; i < 5; i++)
        {
            if (pos >= d.Length) throw new InvalidDataException("WOFF2 变长整数截断");
            byte b = d[pos++];
            if (i == 0 && b == 0x80 || value > 0x1FFFFFFF) throw new InvalidDataException("非法 WOFF2 变长整数");
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) return value;
        }
        throw new InvalidDataException("WOFF2 变长整数过长");
    }

    // ---------------- sfnt 重组 ----------------

    /// <summary>按 OpenType 规范把表集合序列化为 sfnt（目录按 tag 字典序，表数据 4 字节对齐）。</summary>
    internal static byte[] SerializeSfnt(uint flavor, IReadOnlyList<(string Tag, byte[] Data)> tables)
    {
        var sorted = new List<(string Tag, byte[] Data)>(tables);
        sorted.Sort((a, b) => string.CompareOrdinal(a.Tag, b.Tag));
        int n = sorted.Count;
        int offset = 12 + 16 * n;
        var placed = new List<(string Tag, byte[] Data, int Offset)>(n);
        foreach (var t in sorted)
        {
            int aligned = (offset + 3) & ~3;
            placed.Add((t.Tag, t.Data, aligned));
            offset = aligned + t.Data.Length;
        }
        byte[] result = new byte[offset];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0), flavor);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)n);
        ushort entrySelector = 0;
        while ((1u << (entrySelector + 1)) <= (uint)n) entrySelector++;
        ushort searchRange = (ushort)((1u << entrySelector) * 16);
        ushort rangeShift = (ushort)(n * 16 - searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6), searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8), entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10), rangeShift);
        for (int i = 0; i < n; i++)
        {
            int p = 12 + i * 16;
            Encoding.ASCII.GetBytes(placed[i].Tag).CopyTo(result, p);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 4), Checksum(placed[i].Data));
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 8), (uint)placed[i].Offset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 12), (uint)placed[i].Data.Length);
            Buffer.BlockCopy(placed[i].Data, 0, result, placed[i].Offset, placed[i].Data.Length);
        }
        return result;
    }

    private static uint Checksum(byte[] data)
    {
        uint sum = 0;
        int i = 0;
        for (; i + 4 <= data.Length; i += 4) sum += SfntFont.U32(data, i);
        if (i < data.Length)
        {
            uint last = 0;
            for (int k = i; k < data.Length; k++) last |= (uint)data[k] << (24 - 8 * (k - i));
            sum += last;
        }
        return sum;
    }
}
