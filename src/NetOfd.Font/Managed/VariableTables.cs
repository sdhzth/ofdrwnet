using System.Collections.Generic;

namespace NetOfd.Font.Managed;

/// <summary>
/// OpenType Item Variation Store（HVAR/VVAR/MVAR 共用）纯托管解析与求值。
/// 与 fontTools otTables.VarStore / varLib.models.supportScalar 语义对齐。
/// </summary>
internal sealed class VariationStore
{
    private readonly (double Start, double Peak, double End)[][] _regions;
    private readonly VarData[] _data;

    private sealed record VarData(int[] RegionIndices, short[][] Deltas);

    private VariationStore((double, double, double)[][] regions, VarData[] data)
    { _regions = regions; _data = data; }

    public int RegionCount => _regions.Length;
    public int DataCount => _data.Length;

    /// <summary>storeOffset 为相对所属表起点的 VarStore 偏移。</summary>
    public static VariationStore? Parse(SfntFont font, string tableTag, int storeOffset)
    {
        var (d, o, len) = font.Table(tableTag);
        int p = o + storeOffset;
        if (p + 8 > o + len || SfntFont.U16(d, p) != 1) return null; // format 1
        int regionListOffset = (int)SfntFont.U32(d, p + 2);
        int dataCount = SfntFont.U16(d, p + 6);
        return ParseCore(d, p, o + len, regionListOffset, dataCount, 8);
    }

    /// <summary>CFF2 VarStore：外层 U16 length，内部为标准 OT VarStore（含 minorVersion）。</summary>
    public static VariationStore? ParseCff2(byte[] d, int tableBase, int tableEnd, int storeOffset)
    {
        int p = tableBase + storeOffset;
        if (p + 2 > tableEnd) return null;
        int length = SfntFont.U16(d, p);
        int inner = p + 2, end = length == 0xFFFF ? tableEnd : Math.Min(tableEnd, inner + length);
        if (inner + 10 > end || SfntFont.U16(d, inner) != 1) return null;
        int regionListOffset = (int)SfntFont.U32(d, inner + 2); // CFF2: 无 minorVersion
        int dataCount = SfntFont.U16(d, inner + 6);
        var result = ParseCore(d, inner, end, regionListOffset, dataCount, 8);
        return result;
    }

    private static VariationStore? ParseCore(byte[] d, int p, int end, int regionListOffset, int dataCount, int headerSize)
    {
        if (dataCount == 0 || dataCount > 4096 || regionListOffset > end - p - headerSize) return null;

        int r = p + regionListOffset;
        if (r + 4 > end) return null;
        int axisCount = SfntFont.U16(d, r), regionCount = SfntFont.U16(d, r + 2);
        if (axisCount == 0 || axisCount > 64 || regionCount > 65535) return null;
        var regions = new (double, double, double)[regionCount][];
        int rp = r + 4;
        for (int i = 0; i < regionCount; i++)
        {
            if (rp + axisCount * 6 > end) return null;
            var rr = new (double, double, double)[axisCount];
            for (int a = 0; a < axisCount; a++)
            {
                rr[a] = (F2Dot14(d, rp), F2Dot14(d, rp + 2), F2Dot14(d, rp + 4));
                rp += 6;
            }
            regions[i] = rr;
        }

        var data = new VarData[dataCount];
        for (int i = 0; i < dataCount; i++)
        {
            int off = (int)SfntFont.U32(d, p + headerSize + i * 4);
            int q = p + off;
            if (q + 6 > end) return null;
            int itemCount = SfntFont.U16(d, q);
            int shorts = SfntFont.U16(d, q + 2) & 0x0FFF;
            int regionIndicesCount = SfntFont.U16(d, q + 4);
            if (itemCount > 65535 || regionIndicesCount > regionCount + 1) return null;
            q += 6;
            var indices = new int[regionIndicesCount];
            for (int k = 0; k < regionIndicesCount; k++)
            {
                indices[k] = SfntFont.U16(d, q); q += 2;
                if (indices[k] >= 0xFF00) indices[k] &= 0x0FFF; // outer mask：简化映射
                if (indices[k] >= regionCount) return null;
            }
            var deltas = new short[itemCount][];
            for (int item = 0; item < itemCount; item++)
            {
                deltas[item] = new short[regionIndicesCount];
                for (int k = 0; k < regionIndicesCount; k++)
                {
                    if (k < shorts)
                    {
                        if (q + 2 > end) return null;
                        deltas[item][k] = SfntFont.I16(d, q); q += 2;
                    }
                    else
                    {
                        if (q >= end) return null;
                        deltas[item][k] = (sbyte)d[q++];
                    }
                }
            }
            data[i] = new VarData(indices, deltas);
        }
        return new VariationStore(regions, data);
    }

    /// <summary>对 outer/inner index 指定的 deltaSet 求值；coords 为归一化轴坐标。</summary>
    public int GetDelta(int outer, int inner, double[] coords)
    {
        if (outer < 0 || outer >= _data.Length) return 0;
        var vd = _data[outer];
        if (inner < 0 || inner >= vd.Deltas.Length) return 0;
        short[] deltas = vd.Deltas[inner];
        double sum = 0;
        for (int k = 0; k < vd.RegionIndices.Length && k < deltas.Length; k++)
        {
            double s = Scalar(_regions[vd.RegionIndices[k]], coords);
            if (s != 0) sum += deltas[k] * s;
        }
        return (int)Math.Round(sum);
    }

    private static double Scalar((double Start, double Peak, double End)[] region, double[] coords)
    {
        double scalar = 1;
        for (int a = 0; a < region.Length && a < coords.Length; a++)
        {
            var (lower, peak, upper) = region[a];
            if (peak == 0 || lower > peak || peak > upper || (lower < 0 && upper > 0)) continue;
            double v = coords[a];
            if (v == peak) continue;
            if (v <= lower || upper <= v) return 0;
            scalar *= v < peak ? (v - lower) / (peak - lower) : (v - upper) / (peak - upper);
        }
        return scalar;
    }

    private static double F2Dot14(byte[] d, int p) => SfntFont.I16(d, p) / 16384.0;
}

/// <summary>DeltaSetIndexMap：按 entryFormat 打包 inner/outer 索引。</summary>
internal sealed class DeltaSetIndexMap
{
    private readonly byte[] _data;
    private readonly int _offset, _innerBytes, _outerBytes, _count;
    private DeltaSetIndexMap(byte[] d, int o, int inner, int outer, int count)
    { _data = d; _offset = o; _innerBytes = inner; _outerBytes = outer; _count = count; }

    public static DeltaSetIndexMap? Parse(byte[] d, int offset, int tableEnd)
    {
        if (offset + 1 > tableEnd) return null;
        int p = offset, format = d[p++];
        int count;
        if (format == 0)
        {
            if (p + 2 > tableEnd) return null;
            count = SfntFont.U16(d, p); p += 2;
        }
        else if (format == 1)
        {
            if (p + 4 > tableEnd) return null;
            count = (int)SfntFont.U32(d, p); p += 4;
        }
        else return null;
        int ef = d[p++];
        int inner = (ef & 0x0F) + 1;
        int outer = (ef / 16 & 0x0F) + 1;
        if (p + (long)count * (inner + outer) > tableEnd) return null;
        return new DeltaSetIndexMap(d, p, inner, outer, count);
    }

    public (int Outer, int Inner) this[int index]
    {
        get
        {
            if (index < 0 || index >= _count) return (0, 0);
            int p = _offset + index * (_innerBytes + _outerBytes);
            return (Read(p + _innerBytes, _outerBytes), Read(p, _innerBytes));
        }
    }
    private int Read(int p, int n)
    {
        int v = 0;
        for (int i = 0; i < n; i++) v = (v << 8) | _data[p + i];
        return v;
    }
}

/// <summary>HVAR 表：advance/lsb/rsb 变体映射（HVAR v1.0 header 20 字节）。</summary>
internal sealed class HvarTable
{
    private readonly VariationStore? _store;
    private readonly DeltaSetIndexMap?[] _maps;
    private HvarTable(VariationStore? store, DeltaSetIndexMap?[] maps) { _store = store; _maps = maps; }
    public bool IsValid => _store is not null;
    public string Debug => $"store={_store?.DataCount ?? -1}/{_store?.RegionCount ?? -1}, maps={_maps.Count(m => m is not null)}";

    public static HvarTable? Parse(SfntFont font)
    {
        if (!font.Has("HVAR")) return null;
        var (d, o, len) = font.Table("HVAR");
        if (len < 20) return null;
        int storeOffset = (int)SfntFont.U32(d, o + 4);
        var store = VariationStore.Parse(font, "HVAR", storeOffset);
        var maps = new DeltaSetIndexMap?[3];
        for (int i = 0; i < 3; i++)
        {
            int rel = (int)SfntFont.U32(d, o + 8 + i * 4);
            if (rel != 0) maps[i] = DeltaSetIndexMap.Parse(d, o + rel, o + len);
        }
        return new HvarTable(store, maps);
    }

    public int GetDelta(ushort gid, int kind, double[] coords)
    {
        if (_store is null || kind < 0 || kind >= _maps.Length) return 0;
        int outer, inner;
        if (_maps[kind] is null)
        {
            // 规范：无映射表时 advance 以 outer=0 / inner=glyphId 隐式索引
            if (kind != 0) return 0;
            outer = 0; inner = gid;
        }
        else (outer, inner) = _maps[kind]![gid];
        return _store.GetDelta(outer, inner, coords);
    }
}

/// <summary>MVAR/VVAR 表：ValueRecord (ValueTag, VarIdx) 求度量 delta。</summary>
internal sealed class MetricVariationTable
{
    private readonly VariationStore? _store;
    private readonly (string Tag, int Outer, int Inner)[] _records;
    private MetricVariationTable(VariationStore? store, (string, int, int)[] records)
    { _store = store; _records = records; }
    public bool IsValid => _store is not null;
    public IReadOnlyList<(string Tag, int Outer, int Inner)> Records => _records;

    public static MetricVariationTable? Parse(SfntFont font, string tag)
    {
        if (!font.Has(tag)) return null;
        var (d, o, len) = font.Table(tag);
        if (len < 16) return null;
        int valueRecordSize = SfntFont.U16(d, o + 6), valueRecordCount = SfntFont.U16(d, o + 8);
        int storeOffset = (int)SfntFont.U32(d, o + 10);
        if (valueRecordSize < 8 || valueRecordCount == 0 || valueRecordCount > 4096) return null;
        var records = new (string, int, int)[valueRecordCount];
        int q = o + 14;
        for (int i = 0; i < valueRecordCount; i++)
        {
            if (q + 8 > o + len) return null;
            uint idx = SfntFont.U32(d, q + 4);
            records[i] = (SfntFont.Ascii(d, q, 4), (int)((idx >> 16) & 0x0FFF), (int)(idx & 0xFFFF));
            q += valueRecordSize;
        }
        return new MetricVariationTable(VariationStore.Parse(font, tag, storeOffset), records);
    }

    public int GetDelta(string tag, double[] coords)
    {
        foreach (var r in _records)
            if (r.Tag == tag) return _store?.GetDelta(r.Outer, r.Inner, coords) ?? 0;
        return 0;
    }
}

/// <summary>cvar 表：TrueType CVT 变体 delta（tupleVariationStore，peak 全部内嵌）。</summary>
internal sealed class CvarTable
{
    private readonly SfntFont _font;
    private readonly int _axisCount, _tupleCount, _dataOffset;
    private CvarTable(SfntFont font, int axes, int count, int dataOffset)
    { _font = font; _axisCount = axes; _tupleCount = count; _dataOffset = dataOffset; }
    public bool IsValid => _tupleCount > 0;

    public static CvarTable? Parse(SfntFont font)
    {
        if (!font.Has("cvar")) return null;
        var (d, o, len) = font.Table("cvar");
        if (len < 8 || SfntFont.U16(d, o) != 1) return null;
        int axes = 0;
        if (font.Has("fvar"))
        {
            var (fd, fo, _) = font.Table("fvar");
            axes = SfntFont.U16(fd, fo + 8);
        }
        if (axes == 0) return null;
        int count = SfntFont.U16(d, o + 4) & 0x0FFF;
        return new CvarTable(font, axes, count, SfntFont.U16(d, o + 6));
    }

    /// <summary>返回指定 CVT 索引在当前坐标下的 delta；cvtCount 为 cvt 表条目数。</summary>
    public int GetDelta(int cvtIndex, double[] coords, int cvtCount)
    {
        if (cvtIndex < 0 || cvtIndex >= cvtCount) return 0;
        var (d, o, len) = _font.Table("cvar");
        int hp = o + 8, dp = o + _dataOffset;
        double sum = 0;
        int peakBytes = (_axisCount + 1) * 2;
        for (int t = 0; t < _tupleCount; t++)
        {
            if (hp + 4 > o + len) break;
            int dataSize = SfntFont.U16(d, hp), flags = SfntFont.U16(d, hp + 2);
            bool embeddedPeak = (flags & 0x8000) != 0, intermediate = (flags & 0x4000) != 0, privatePoints = (flags & 0x2000) != 0;
            int peak = hp + 4;
            int start = intermediate ? peak + (embeddedPeak ? peakBytes : 0) : -1;
            int end = intermediate ? start + peakBytes : -1;
            hp += 4 + (embeddedPeak ? peakBytes : 0) + (intermediate ? peakBytes * 2 : 0);
            double scalar = Scalar(d, o, peak, start, end, coords);
            if (scalar == 0) { dp += dataSize; continue; }
            int[] points;
            if (privatePoints)
            {
                if (!ReadPoints(d, ref dp, cvtCount, out points)) break;
            }
            else
            {
                points = new int[cvtCount];
                for (int i = 0; i < cvtCount; i++) points[i] = i;
            }
            int n = points.Length;
            int[]? values = ReadDeltas(d, ref dp, n * 2);
            if (values is null) break;
            for (int k = 0; k < n; k++)
                if (points[k] == cvtIndex) sum += values[k] * scalar;
            dp += dataSize;
        }
        return (int)Math.Round(sum);
    }

    private double Scalar(byte[] d, int o, int peak, int start, int end, double[] coords)
    {
        double scalar = 1;
        for (int a = 0; a < _axisCount; a++)
        {
            double p = F2Dot14(d, o + peak + a * 2);
            if (p == 0) continue;
            double lo = start >= 0 ? F2Dot14(d, o + start + a * 2) : Math.Min(p, 0);
            double hi = end >= 0 ? F2Dot14(d, o + end + a * 2) : Math.Max(p, 0);
            if (lo > p || p > hi || (lo < 0 && hi > 0)) continue;
            double v = coords[a];
            if (v == p) continue;
            if (v <= lo || hi <= v) return 0;
            scalar *= v < p ? (v - lo) / (p - lo) : (v - hi) / (p - hi);
        }
        return scalar;
    }

    private static bool ReadPoints(byte[] d, ref int p, int count, out int[] result)
    {
        result = [];
        if (p >= d.Length) return false;
        int b = d[p++];
        int n = (b & 0x80) != 0 ? (((b & 0x7F) << 8) | d[p++]) : b;
        if (n == 0) { result = new int[count]; for (int i = 0; i < count; i++) result[i] = i; return true; }
        result = new int[n];
        int idx = 0, cur = 0;
        while (idx < n && p < d.Length)
        {
            byte h = d[p++]; int cnt = (h & 0x7F) + 1; bool words = (h & 0x80) != 0;
            for (int k = 0; k < cnt && idx < n; k++)
            {
                int delta;
                if (words) { if (p + 2 > d.Length) return false; delta = SfntFont.U16(d, p); p += 2; }
                else { if (p >= d.Length) return false; delta = d[p++]; }
                cur += delta; result[idx++] = cur;
            }
        }
        return idx == n;
    }

    private static int[]? ReadDeltas(byte[] d, ref int p, int expected)
    {
        var list = new List<int>(expected);
        while (list.Count < expected && p < d.Length)
        {
            byte c = d[p++]; int cnt = (c & 0x3F) + 1;
            if ((c & 0x80) != 0) { for (int i = 0; i < cnt && list.Count < expected; i++) list.Add(0); continue; }
            bool words = (c & 0x40) != 0;
            for (int i = 0; i < cnt && list.Count < expected; i++)
            {
                if (words) { if (p + 2 > d.Length) return null; list.Add(SfntFont.I16(d, p)); p += 2; }
                else { if (p >= d.Length) return null; list.Add((sbyte)d[p++]); }
            }
        }
        return list.Count == expected ? list.ToArray() : null;
    }

    private static double F2Dot14(byte[] d, int p) => SfntFont.I16(d, p) / 16384.0;
}
