using System.Buffers.Binary;
using System.Text;
using NetOfd.Font.Managed;

namespace NetOfd.PdfWriter;

/// <summary>
/// CFF（OTTO 字体内嵌的 CFF 表）PDF 支持：解析 CID-keyed 判定与 charset(GID→CID) 映射，
/// 并提供字形轮廓（三次贝塞尔）读取，供 text-as-path 与 CIDFontType0 嵌入使用。
/// <para>
/// 轮廓解释复用 <see cref="NetOfd.Font.Managed.CffOutliner"/>（纯托管 Type2 解释器），
/// 本类只做 PDF 侧所需的少量 CFF 头部解析（Top DICT、CharStrings INDEX、charset）。
/// </para>
/// </summary>
internal static class CffSupport
{
    /// <summary>CFF DICT 解析：返回 op → 操作数列表（12 x 组合成 1200+x）。</summary>
    internal static Dictionary<int, List<double>> ReadDict(byte[] data, int start, int end)
    {
        var r = new Dictionary<int, List<double>>();
        var stack = new List<double>();
        int i = start;
        end = Math.Min(end, data.Length);
        while (i < end)
        {
            byte b = data[i++];
            if (b == 28)
            {
                if (i + 2 <= end) { stack.Add(BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(i, 2))); i += 2; }
            }
            else if (b == 29)
            {
                if (i + 4 <= end) { stack.Add(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i, 4))); i += 4; }
            }
            else if (b == 30)
            {
                var sb = new StringBuilder();
                bool done = false;
                while (i < end && !done)
                {
                    byte v = data[i++];
                    for (int k = 0; k < 2 && !done; k++)
                    {
                        int nib = (k == 0 ? v >> 4 : v) & 0xF;
                        if (nib == 0xF) { done = true; break; }
                        if (nib == 0xA) sb.Append('.');
                        else if (nib == 0xB) sb.Append('E');
                        else if (nib == 0xC) sb.Append("E-");
                        else if (nib == 0xE) sb.Append('-');
                        else if (nib < 10) sb.Append((char)('0' + nib));
                    }
                }
                stack.Add(double.TryParse(sb.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var dv) ? dv : 0);
            }
            else if (b <= 21)
            {
                int op = b;
                if (b == 12)
                {
                    if (i >= end) break;
                    op = 1200 + data[i++];
                }
                if (stack.Count > 0) r[op] = new List<double>(stack);
                stack.Clear();
            }
            else if (b < 247) stack.Add(b - 139);
            else if (b < 251) { if (i < end) stack.Add((b - 247) * 256 + data[i++] + 108); }
            else if (b < 255) { if (i < end) stack.Add(-(b - 251) * 256 - data[i++] - 108); }
            else if (i + 4 <= end) { stack.Add(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i, 4)) / 65536.0); i += 4; }
        }
        return r;
    }

    /// <summary>跳过 CFF INDEX，返回 (条目数, 结束位置)。</summary>
    internal static (int Count, int End) ReadIndex(byte[] d, int p, bool skipData = true)
    {
        if (p + 2 > d.Length) return (0, d.Length);
        int count = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(p, 2));
        p += 2;
        if (count == 0) return (0, p);
        int offSize = d[p++];
        if (offSize is < 1 or > 4) return (0, d.Length);
        if (p + (count + 1) * offSize > d.Length) return (0, d.Length);
        int lastOff = ReadOff(d, p + count * offSize, offSize);
        int start = p + (count + 1) * offSize;
        int end = start + lastOff - 1;
        if (!skipData) return (count, start);
        return (count, Math.Min(end, d.Length));
    }

    private static int ReadOff(byte[] d, int p, int offSize)
    {
        int v = 0;
        for (int i = 0; i < offSize; i++) v = (v << 8) | d[p + i];
        return v;
    }

    /// <summary>解析 CFF 表头/Top DICT，返回 PDF 嵌入所需信息。</summary>
    internal static CffInfo Parse(byte[] cff)
    {
        var info = new CffInfo();
        if (cff.Length < 4 || cff[0] != 1) throw new InvalidDataException("不是 CFF 1.x 数据");
        int hdrSize = cff[2];
        int p = hdrSize;
        var (_, p1) = ReadIndex(cff, p); p = p1;                      // Name INDEX
        int topOff = p;
        var (topCount, p2) = ReadIndex(cff, p, skipData: false); p = p2;
        if (topCount < 1) throw new InvalidDataException("CFF 缺少 Top DICT");
        // Top DICT 首条目的区间（ReadIndex 的 dataStart 指向偏移数组之后）
        int idxPos = topOff + 2;
        int os = cff[idxPos];
        idxPos++;
        int o0 = ReadOff(cff, idxPos, os);
        int o1 = ReadOff(cff, idxPos + os, os);
        int dataStart = idxPos + (topCount + 1) * os;
        int dictStart = dataStart + o0 - 1;
        int dictEnd = dataStart + o1 - 1;
        var top = ReadDict(cff, dictStart, dictEnd);
        p = dictStart + (o1 - o0);
        // 跳过 String INDEX、Global Subr INDEX
        p = ReadIndex(cff, p).End;
        p = ReadIndex(cff, p).End;

        int csOff = DictInt(top, 17, 0);
        if (csOff <= 0 || csOff >= cff.Length) throw new InvalidDataException("CFF 缺少 CharStrings");
        var (numGlyphs, _) = ReadIndex(cff, csOff);
        info.NumGlyphs = numGlyphs;
        info.IsCidKeyed = top.ContainsKey(1200 + 30); // ROS 操作符 (12 30)
        info.CharsetOffset = DictInt(top, 15, 0);
        info.GidToCid = info.IsCidKeyed ? ParseCharset(cff, info.CharsetOffset, numGlyphs) : null;
        return info;
    }

    private static Dictionary<int, int>? ParseCharset(byte[] cff, int off, int numGlyphs)
    {
        var map = new Dictionary<int, int>(numGlyphs);
        map[0] = 0;
        if (numGlyphs <= 1) return map;
        if (off == 0)
        {
            // ISOAdobe 预定义 charset：GID == SID(CID)
            for (int g = 0; g < numGlyphs; g++) map[g] = g;
            return map;
        }
        if (off == 1 || off == 2)
        {
            // Expert 预定义 charset：CID-keyed CFF 不允许使用预定义 charset，保守退化
            for (int g = 0; g < numGlyphs; g++) map[g] = g;
            return map;
        }
        if (off < 0 || off >= cff.Length) return null;
        int q = off;
        int fmt = cff[q++];
        int gid = 1;
        try
        {
            if (fmt == 0)
            {
                while (gid < numGlyphs && q + 2 <= cff.Length)
                {
                    map[gid++] = BinaryPrimitives.ReadUInt16BigEndian(cff.AsSpan(q, 2));
                    q += 2;
                }
            }
            else if (fmt == 1 || fmt == 2)
            {
                while (gid < numGlyphs && q < cff.Length)
                {
                    int first = BinaryPrimitives.ReadUInt16BigEndian(cff.AsSpan(q, 2));
                    q += 2;
                    int nLeft;
                    if (fmt == 1) { nLeft = cff[q++]; }
                    else { nLeft = BinaryPrimitives.ReadUInt16BigEndian(cff.AsSpan(q, 2)); q += 2; }
                    for (int k = 0; k <= nLeft && gid < numGlyphs; k++) map[gid++] = first + k;
                }
            }
            else return null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
        return gid == numGlyphs ? map : null;
    }

    private static int DictInt(Dictionary<int, List<double>> dict, int op, int def)
        => dict.TryGetValue(op, out var l) && l.Count > 0 ? (int)l[0] : def;
}

public sealed class CffInfo
{
    public int NumGlyphs { get; set; }
    public bool IsCidKeyed { get; set; }
    public int CharsetOffset { get; set; }
    public Dictionary<int, int>? GidToCid { get; set; }
}
