using System.Buffers.Binary;
using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// TrueType 子集化：按 GID 集合裁剪 glyf/loca，保留其余表，重建可嵌入 PDF 的 sfnt 字体。
/// <para>
/// 关键约定：子集后的 GID **保持不变**（未使用的字形位置写入空轮廓），因此
/// cmap / hmtx / loca 的索引语义与源字体一致，PDF 侧 Identity-H 的 CID == GID 天然成立，
/// 无需重建 cmap 或维护 GID 重映射表——这是比「紧凑重编号」更稳健的做法。
/// </para>
/// <para>体积：glyf 通常是 TTF 的主体（SimHei 9.5MB / 总 9.7MB），裁剪后字体通常降到几十 KB。</para>
/// </summary>
public static class TrueTypeSubsetter
{
    /// <summary>
    /// 生成只包含指定 GID 的子集字体。
    /// </summary>
    /// <param name="reader">源字体读取器</param>
    /// <param name="glyphIds">需要保留的 GID（0 号 .notdef 始终保留）</param>
    /// <returns>可嵌入 PDF 的 TTF 字节</returns>
    public static byte[] Subset(TrueTypeReader reader, IEnumerable<int> glyphIds)
    {
        var keep = new SortedSet<int> { 0 };
        foreach (int gid in glyphIds) if (gid > 0 && gid < reader.NumGlyphs) keep.Add(gid);

        var source = reader.Data;
        var sourceLoca = reader.GetTable("loca");
        var sourceGlyf = reader.GetTable("glyf");

        // 收集每个保留字形的原始轮廓（空轮廓视为长度 0）
        var outline = new Dictionary<int, byte[]>();
        foreach (int gid in keep)
        {
            var (start, end) = reader.GetGlyfRange(gid);
            int len = Math.Max(0, end - start);
            if (len > 0 && start + len <= sourceGlyf.Offset + sourceGlyf.Length)
                outline[gid] = source.AsSpan(sourceGlyf.Offset + start, len).ToArray();
            else
                outline[gid] = Array.Empty<byte>();
        }

        // 递归展开复合字形的组件：复合字形引用了其他字形，组件必须一并保留
        bool added;
        do
        {
            added = false;
            foreach (int gid in keep.ToList())
            {
                if (!outline.TryGetValue(gid, out var data) || data.Length < 10) continue;
                short numberOfContours = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(0, 2));
                if (numberOfContours >= 0) continue; // 简单字形
                int p = 10;
                while (p + 4 <= data.Length)
                {
                    short flags = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(p, 2));
                    short componentGid = BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(p + 2, 2));
                    p += 4;
                    // ARG_1_AND_2_ARE_WORDS(0x0001), ARGS_ARE_XY_VALUES(0x0002)
                    p += (flags & 0x0001) != 0 ? 4 : 2;
                    if ((flags & 0x0008) != 0) p += 2;      // WE_HAVE_A_SCALE
                    else if ((flags & 0x0040) != 0) p += 4; // WE_HAVE_AN_X_AND_Y_SCALE
                    else if ((flags & 0x0080) != 0) p += 8; // WE_HAVE_A_TWO_BY_TWO
                    if (componentGid > 0 && componentGid < reader.NumGlyphs && !keep.Contains(componentGid))
                    {
                        var (s, e) = reader.GetGlyfRange(componentGid);
                        int l = Math.Max(0, e - s);
                        outline[componentGid] = l > 0 && s + l <= sourceGlyf.Offset + sourceGlyf.Length
                            ? source.AsSpan(sourceGlyf.Offset + s, l).ToArray() : Array.Empty<byte>();
                        keep.Add(componentGid);
                        added = true;
                    }
                    if ((flags & 0x0020) == 0) break; // MORE_COMPONENTS
                }
            }
        } while (added);

        // 按源字体表目录顺序重建，保持表结构完整
        int numTables = CountTables(source);
        int headerSize = 12 + numTables * 16;
        int cursor = headerSize;

        var pieces = new List<(string Tag, byte[] Data)>();
        // 用反射式遍历表目录（TrueTypeReader 内部表集合不暴露，这里直接读 sfnt 头）
        int tableDir = 0;
        for (int i = 0; i < numTables; i++)
        {
            int p = tableDir + 12 + i * 16;
            string tag = Encoding.ASCII.GetString(source, p, 4);
            int off = (int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(p + 8, 4));
            int len = (int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(p + 12, 4));
            if (off + len > source.Length) continue;

            byte[] tableData;
            switch (tag)
            {
                case "glyf":
                    tableData = BuildGlyf(reader, keep, outline);
                    break;
                case "loca":
                    tableData = BuildLoca(reader, keep, outline);
                    break;
                case "head":
                    tableData = source.AsSpan(off, len).ToArray();
                    // 修正 checksumAdjustment（PDF 嵌入不依赖 TTF 校验和）
                    if (tableData.Length >= 12) Array.Clear(tableData, 8, 4);
                    // 强制 long loca 格式：short 格式要求轮廓长度为 2 的倍数，
                    // 子集化后轮廓长度任意，用 long 无对齐风险（loca 多占几十 KB，可接受）
                    if (tableData.Length >= 52)
                        BinaryPrimitives.WriteInt16BigEndian(tableData.AsSpan(50, 2), 1);
                    break;
                case "maxp":
                    tableData = source.AsSpan(off, len).ToArray();
                    break;
                default:
                    tableData = source.AsSpan(off, len).ToArray();
                    break;
            }
            pieces.Add((tag, tableData));
        }

        // 汇总大小
        int total = cursor;
        foreach (var piece in pieces) total = Align4(total + piece.Data.Length);
        var result = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), (ushort)pieces.Count);
        int searchRange = 1, entrySelector = 0;
        while (searchRange * 2 <= pieces.Count) { searchRange *= 2; entrySelector++; }
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6, 2), (ushort)(searchRange * 16));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8, 2), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10, 2), (ushort)(pieces.Count * 16 - searchRange * 16));

        // 表目录按 tag 字典序排列（sfnt 规范要求）
        var sorted = pieces.OrderBy(p => p.Tag, StringComparer.Ordinal).ToList();
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        cursor = headerSize;
        foreach (var piece in sorted)
        {
            offsets[piece.Tag] = cursor;
            cursor = Align4(cursor + piece.Data.Length);
        }
        for (int i = 0; i < sorted.Count; i++)
        {
            int p = 12 + i * 16;
            Encoding.ASCII.GetBytes(sorted[i].Tag).CopyTo(result, p);
            // 简化：校验和写 0（PDF 嵌入的字体不依赖 TTF 校验和）
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 4, 4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 8, 4), (uint)offsets[sorted[i].Tag]);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 12, 4), (uint)sorted[i].Data.Length);
        }
        foreach (var piece in sorted)
            piece.Data.CopyTo(result, offsets[piece.Tag]);

        return result;
    }

    private static int CountTables(byte[] sfnt)
    {
        if (sfnt.Length < 12) return 0;
        return BinaryPrimitives.ReadUInt16BigEndian(sfnt.AsSpan(4, 2));
    }

    /// <summary>重建 glyf：按 GID 顺序紧密拼接保留字形的轮廓，空字形跳过。</summary>
    private static byte[] BuildGlyf(TrueTypeReader reader, SortedSet<int> keep, Dictionary<int, byte[]> outline)
    {
        // 用 loca 的原布局：为每个 GID 写入轮廓，未保留的为空（长度 0）
        using var ms = new MemoryStream();
        for (int gid = 0; gid < reader.NumGlyphs; gid++)
        {
            if (keep.Contains(gid) && outline.TryGetValue(gid, out var data) && data.Length > 0)
                ms.Write(data, 0, data.Length);
        }
        return ms.ToArray();
    }

    /// <summary>重建 loca：统一 long 格式（4 字节偏移），与 head.indexToLocFormat=1 对应。</summary>
    private static byte[] BuildLoca(TrueTypeReader reader, SortedSet<int> keep,
        Dictionary<int, byte[]> outline)
    {
        int n = reader.NumGlyphs + 1;
        var result = new byte[n * 4];
        int cursor = 0;
        for (int gid = 0; gid < n; gid++)
        {
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(gid * 4, 4), cursor);
            if (gid < reader.NumGlyphs && keep.Contains(gid) &&
                outline.TryGetValue(gid, out var data))
                cursor += data.Length;
        }
        return result;
    }

    private static int Align4(int v) => (v + 3) & ~3;
}
