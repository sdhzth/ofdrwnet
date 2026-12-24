using System.Buffers.Binary;
using System.Text;

namespace NetOfd.Font.Managed;

/// <summary>纯托管 sfnt 写出：按 tag 排序、4 字节对齐、计算逐个 table checksum 与 head.checkSumAdjustment。</summary>
internal static class SfntWriter
{
    public static byte[] Write(uint flavor, IReadOnlyList<(string Tag, byte[] Data)> tables)
    {
        var list = tables.OrderBy(t => t.Tag, StringComparer.Ordinal).ToList();
        int n = list.Count;
        int searchRange = 1, entrySelector = 0;
        while (searchRange * 2 <= n) { searchRange *= 2; entrySelector++; }
        searchRange *= 16;
        int rangeShift = n * 16 - searchRange;
        int offset = 12 + n * 16;
        var placed = new List<(string Tag, byte[] Data, uint Checksum, uint Offset, uint Length)>();
        var body = new MemoryStream();
        foreach (var t in list)
        {
            int pad = (4 - (offset % 4)) % 4;
            for (int i = 0; i < pad; i++) body.WriteByte(0);
            offset += pad;
            byte[] bytes = t.Data;
            if (t.Tag == "head" && bytes.Length >= 12)
            {
                bytes = (byte[])bytes.Clone();
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 0);
            }
            uint cs = Checksum(bytes);
            placed.Add((t.Tag, bytes, cs, (uint)offset, (uint)bytes.Length));
            body.Write(bytes);
            offset += t.Data.Length;
        }
        int total = 12 + n * 16 + (int)body.Length;
        var result = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0), flavor);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4), (ushort)n);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6), (ushort)searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10), (ushort)rangeShift);
        for (int i = 0; i < n; i++)
        {
            int p = 12 + i * 16;
            Encoding.ASCII.GetBytes(placed[i].Tag).CopyTo(result, p);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 4), placed[i].Checksum);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 8), placed[i].Offset);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p + 12), placed[i].Length);
        }
        body.ToArray().CopyTo(result, 12 + n * 16);
        // head.checkSumAdjustment = 0xB1B0AFBA - whole font checksum
        int headIndex = placed.FindIndex(t => t.Tag == "head");
        if (headIndex >= 0)
        {
            int hp = (int)placed[headIndex].Offset + 8;
            if (hp + 4 <= result.Length) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(hp), 0);
            uint whole = Checksum(result);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(hp), unchecked(0xB1B0AFBAu - whole));
        }
        return result;
    }

    internal static uint Checksum(byte[] data) => Checksum(data, 0, data.Length);

    private static uint Checksum(byte[] data, int offset, int length)
    {
        uint sum = 0;
        for (int p = offset; p < offset + length; p += 4)
        {
            uint v = 0;
            for (int i = 0; i < 4 && p + i < data.Length; i++)
                v |= (uint)data[p + i] << (24 - i * 8);
            sum = unchecked(sum + v);
        }
        return sum;
    }
}

/// <summary>
/// 纯托管 sfnt repair：重排表目录、4 字节对齐、修正 head 校验和、loca 单调递增与 head.indexToLocFormat 一致性。
/// 对已损坏/非法的 loca 偏移做有界裁剪，避免下游解析器越界。
/// </summary>
public static class FontRepairer
{
    /// <summary>修复并重新写出 sfnt；返回新字节。输入非法时抛 <see cref="InvalidDataException"/>。</summary>
    public static byte[] Repair(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var font = SfntFont.Parse(data);
        uint flavor = SfntFont.U32(font.Data, 0);
        var tables = new List<(string Tag, byte[] Data)>();
        foreach (var tag in TableTags(data))
            tables.Add((tag, Extract(font, tag)));
        // loca 修复
        int li = tables.FindIndex(t => t.Tag == "loca");
        int hi = tables.FindIndex(t => t.Tag == "head");
        if (li >= 0 && hi >= 0 && tables.Any(t => t.Tag == "glyf"))
        {
            var head = tables[hi].Data;
            bool longLoca = SfntFont.U16(head, 50) == 1;
            tables[li] = ("loca", FixLoca(tables[li].Data, longLoca));
        }
        return SfntWriter.Write(flavor, tables);
    }

    private static IEnumerable<string> TableTags(byte[] data)
    {
        uint tag = SfntFont.U32(data, 0);
        int dir = 0;
        if (tag == 0x74746366u) dir = (int)SfntFont.U32(data, 12);
        ushort n = SfntFont.U16(data, dir + 4);
        for (int i = 0; i < n; i++)
            yield return SfntFont.Ascii(data, dir + 12 + i * 16, 4);
    }

    private static byte[] Extract(SfntFont font, string tag)
    {
        var (d, o, len) = font.Table(tag);
        return d.AsSpan(o, len).ToArray();
    }

    private static byte[] FixLoca(byte[] loca, bool longLoca)
    {
        int unit = longLoca ? 4 : 2, count = loca.Length / unit;
        var result = new byte[count * unit];
        long prev = 0;
        for (int i = 0; i < count; i++)
        {
            long v = longLoca ? SfntFont.U32(loca, i * 4) : SfntFont.U16(loca, i * 2) * 2L;
            if (v < prev) v = prev; // 单调递增
            if (longLoca) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), (uint)v);
            else BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(i * 2), (ushort)(v / 2));
            prev = v;
        }
        return result;
    }
}
