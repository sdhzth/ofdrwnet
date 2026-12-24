using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>
/// OpenType 可变字体（TrueType gvar）解析与实例生成（纯托管）。
/// 支持 fvar 轴、avar 轴映射、gvar 字形变体 delta（共享/私有 peak tuple、共享 point numbers、
/// packed deltas）、intermediate region 精确标量、HVAR/MVAR/VVAR/cvar，
/// 以及 CFF2 VarStore 与 blend 求值（CFF2 轮廓通过 CffOutliner 的 CFF2 分支）。
/// </summary>
public sealed class VariableFont
{
    private readonly SfntFont _font;
    private readonly Axis[] _axes;
    private readonly AvarMap[]? _avar;
    private readonly GvarData? _gvar;
    private readonly HvarTable? _hvar;
    private readonly MetricVariationTable? _mvar, _vvar;
    private readonly CvarTable? _cvar;
    private readonly Cff2Table? _cff2;

    public sealed record Axis(string Tag, double Min, double Default, double Max);
    public IReadOnlyList<Axis> Axes => _axes;
    public bool IsVariable => _axes.Length > 0 && _gvar is not null;
    public bool HasCvar => _cvar is { IsValid: true };
    public IReadOnlyList<(string Tag, int Outer, int Inner)> MetricRecords
        => _mvar?.Records ?? Array.Empty<(string, int, int)>();

    private sealed record AvarMap(int SegmentCount, int PairsOffset);
    private sealed record GvarData(int AxisCount, int SharedTuples, int SharedOffset, int[] Offsets, int DataStart);
    private sealed record TupleHeader(int PeakOffset, int StartOffset, int EndOffset,
        int VariationDataSize, bool PrivatePoints);
    private sealed record TupleDelta(TupleHeader Header, (int X, int Y)[] Deltas);

    private VariableFont(SfntFont font, Axis[] axes, AvarMap[]? avar, GvarData? gvar,
        HvarTable? hvar, MetricVariationTable? mvar, MetricVariationTable? vvar, CvarTable? cvar, Cff2Table? cff2)
    { _font = font; _axes = axes; _avar = avar; _gvar = gvar; _hvar = hvar; _mvar = mvar; _vvar = vvar; _cvar = cvar; _cff2 = cff2; }

    public static VariableFont Parse(SfntFont font, IReadOnlyDictionary<string, double>? axisValues = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        Axis[] axes = ParseFvar(font);
        var cff2 = font.Has("CFF2") ? Cff2Table.Parse(font, axisValues) : null;
        if (axes.Length == 0) return new VariableFont(font, axes, null, null, null, null, null, null, cff2);
        return new VariableFont(font, axes, ParseAvar(font, axes.Length), ParseGvar(font, axes.Length),
            HvarTable.Parse(font), MetricVariationTable.Parse(font, "MVAR"), MetricVariationTable.Parse(font, "VVAR"),
            CvarTable.Parse(font), cff2);
    }

    /// <summary>字体含 CFF2 表（可变 CFF）且 VarStore 解析成功。</summary>
    public bool HasCff2 => _cff2 is { IsValid: true };
    /// <summary>CFF2 VarStore 的 VarData 数量。</summary>
    public int Cff2VarDataCount => _cff2?.VarDataCount ?? 0;
    /// <summary>CFF2 blend 求值：对给定 vsindex 与值栈片段叠加区域 delta。</summary>
    public double[] Cff2Blend(int vsindex, IReadOnlyList<double> values)
        => _cff2?.Blend(vsindex, values) ?? values.ToArray();

    /// <summary>advance width delta（HVAR）；axisValues 为设计坐标字典。</summary>
    public int AdvanceDelta(ushort gid, IReadOnlyDictionary<string, double>? axisValues)
        => _hvar is { IsValid: true } ? _hvar.GetDelta(gid, 0, Normalize(axisValues)) : 0;

    /// <summary>lsb/rsb delta；kind: 1=lsb, 2=rsb, 3=vadvance, 4=vlsb, 5=vrsb（v1 表无后三项时返回 0）。</summary>
    public int SideBearingDelta(ushort gid, int kind, IReadOnlyDictionary<string, double>? axisValues)
        => _hvar is { IsValid: true } && kind >= 1 && kind <= 2
            ? _hvar.GetDelta(gid, kind, Normalize(axisValues)) : 0;

    /// <summary>MVAR 字体级度量 delta（如 hhea ascender/descender、OS/2 sTypoAscender）。</summary>
    public int MetricDelta(string valueTag, IReadOnlyDictionary<string, double>? axisValues)
        => _mvar is { IsValid: true } ? _mvar.GetDelta(valueTag, Normalize(axisValues)) : 0;

    /// <summary>cvar CVT delta；cvtCount 为 cvt 表条目数。</summary>
    public int CvtDelta(int cvtIndex, int cvtCount, IReadOnlyDictionary<string, double>? axisValues)
        => _cvar is { IsValid: true } ? _cvar.GetDelta(cvtIndex, Normalize(axisValues), cvtCount) : 0;

    /// <summary>VVAR 垂直 advance delta。</summary>
    public int VerticalAdvanceDelta(ushort gid, IReadOnlyDictionary<string, double>? axisValues)
        => _vvar is { IsValid: true } ? _vvar.GetDelta("vadv", Normalize(axisValues)) : 0;

    // ---------------- 表结构解析 ----------------

    private static Axis[] ParseFvar(SfntFont font)
    {
        if (!font.Has("fvar")) return [];
        var (d, o, len) = font.Table("fvar");
        if (len < 16 || SfntFont.U32(d, o) != 0x00010000u) return [];
        int axesOffset = o + SfntFont.U16(d, o + 4);
        int axisCount = SfntFont.U16(d, o + 8), axisSize = SfntFont.U16(d, o + 10);
        if (axisCount == 0 || axisSize < 20 || axesOffset + axisCount * axisSize > o + len) return [];
        var r = new Axis[axisCount];
        for (int i = 0; i < axisCount; i++)
        {
            int p = axesOffset + i * axisSize;
            r[i] = new Axis(SfntFont.Ascii(d, p, 4), Fixed(d, p + 4), Fixed(d, p + 8), Fixed(d, p + 12));
        }
        return r;
    }

    private static AvarMap[]? ParseAvar(SfntFont font, int axisCount)
    {
        if (!font.Has("avar")) return null;
        var (d, o, len) = font.Table("avar");
        if (len < 8 || SfntFont.U32(d, o) != 0x00010000u) return null;
        int n = SfntFont.U16(d, o + 6);
        if (n != axisCount) return null;
        var r = new AvarMap[n];
        int p = o + 8;
        for (int i = 0; i < n; i++)
        {
            int cnt = SfntFont.U16(d, p);
            r[i] = new AvarMap(cnt, p + 2);
            p += 2 + cnt * 4;
            if (p > o + len) return null;
        }
        return r;
    }

    private static GvarData? ParseGvar(SfntFont font, int axisCount)
    {
        if (!font.Has("gvar")) return null;
        var (d, o, len) = font.Table("gvar");
        if (len < 20 || SfntFont.U32(d, o) != 0x00010000u) return null;
        int axes = SfntFont.U16(d, o + 4), shared = SfntFont.U16(d, o + 6);
        int sharedOffset = (int)SfntFont.U32(d, o + 8), glyphCount = SfntFont.U16(d, o + 12);
        int flags = SfntFont.U16(d, o + 14), dataStart = (int)SfntFont.U32(d, o + 16);
        if (axes != axisCount || glyphCount != font.NumGlyphs) return null;
        int entrySize = (flags & 1) != 0 ? 4 : 2;
        var offsets = new int[glyphCount + 1];
        int p = o + 20;
        for (int i = 0; i <= glyphCount; i++)
        {
            if (p + entrySize > o + len) return null;
            // 规范：Offset16 存的是实际偏移 / 2；Offset32 为实际偏移
            offsets[i] = entrySize == 2 ? SfntFont.U16(d, p) * 2 : (int)SfntFont.U32(d, p);
            p += entrySize;
        }
        return new GvarData(axes, shared, sharedOffset, offsets, dataStart);
    }

    // ---------------- 实例生成 ----------------

    /// <summary>
    /// 把 gvar delta 应用到字形，返回实例轮廓。axisValues key 为 fvar tag（如 "wght"），值为设计坐标。
    /// </summary>
    public ManagedGlyph Apply(ushort gid, ManagedGlyph glyph, IReadOnlyDictionary<string, double>? axisValues)
    {
        if (!IsVariable || glyph.IsEmpty || _gvar is null) return glyph;
        double[] coords = Normalize(axisValues);
        var deltaSets = GlyphDeltas(gid, glyph.Points.Count);
        if (deltaSets is null || deltaSets.Count == 0) return glyph;
        var pts = new GlyphPoint[glyph.Points.Count];
        for (int i = 0; i < pts.Length; i++)
        {
            int dx = 0, dy = 0;
            foreach (var ds in deltaSets)
            {
                if (i >= ds.Deltas.Length) continue;
                double s = TupleScalar(ds.Header, coords);
                if (s == 0) continue;
                dx += (int)Math.Round(ds.Deltas[i].X * s);
                dy += (int)Math.Round(ds.Deltas[i].Y * s);
            }
            pts[i] = new GlyphPoint(glyph.Points[i].X + dx, glyph.Points[i].Y + dy, glyph.Points[i].OnCurve);
        }
        int advance = glyph.Advance + (_hvar is { IsValid: true } ? _hvar.GetDelta(gid, 0, coords) : 0);
        return new ManagedGlyph(pts, glyph.ContourEnds, advance);
    }

    /// <summary>设计坐标 → 归一化 [-1,1]（经 avar 映射）。</summary>
    internal double[] Normalize(IReadOnlyDictionary<string, double>? axisValues)
    {
        var r = new double[_axes.Length];
        for (int i = 0; i < _axes.Length; i++)
        {
            var a = _axes[i];
            // v 为归一化坐标：未提供轴时取默认值 => 0
            double v = 0;
            if (axisValues is not null && axisValues.TryGetValue(a.Tag, out double requested))
            {
                double design = Math.Clamp(requested, a.Min, a.Max);
                if (design < a.Default && a.Default > a.Min) v = -(a.Default - design) / (a.Default - a.Min);
                else if (design > a.Default && a.Max > a.Default) v = (design - a.Default) / (a.Max - a.Default);
                else v = 0;
            }
            if (_avar is not null && i < _avar.Length && _avar[i].SegmentCount > 0)
            {
                var map = _avar[i];
                var (d, _, _) = _font.Table("avar");
                int p = map.PairsOffset;
                double fromPrev = -1, toPrev = -1;
                for (int k = 0; k < map.SegmentCount; k++)
                {
                    double from = F2Dot14(d, p), to = F2Dot14(d, p + 2); p += 4;
                    if (v <= from)
                    {
                        v = from == fromPrev ? to : toPrev + (from == fromPrev ? 0 : (v - fromPrev) / (from - fromPrev)) * (to - toPrev);
                        break;
                    }
                    if (k == map.SegmentCount - 1) v = to;
                    fromPrev = from; toPrev = to;
                }
            }
            r[i] = Math.Clamp(v, -1, 1);
        }
        return r;
    }

    /// <summary>
    /// 计算 tuple 在当前归一化坐标下的插值标量，与 fontTools varLib.models.supportScalar(ot=True) 对齐。
    /// 非 intermediate region 的 start/end 由 peak 推断：start=min(peak,0), end=max(peak,0)；
    /// start&gt;peak 或 peak&gt;end 或 start&lt;0&lt;end 的轴不参与（peak=0 同理）。
    /// </summary>
    private double TupleScalar(TupleHeader h, double[] coords)
    {
        double scalar = 1;
        var (d, o, _) = _font.Table("gvar");
        int axes = _gvar!.AxisCount;
        for (int a = 0; a < axes; a++)
        {
            double peak = F2Dot14(d, o + h.PeakOffset + a * 2);
            if (peak == 0) continue;
            double start, end;
            if (h.StartOffset >= 0)
            {
                start = F2Dot14(d, o + h.StartOffset + a * 2);
                end = F2Dot14(d, o + h.EndOffset + a * 2);
            }
            else
            {
                start = Math.Min(peak, 0);
                end = Math.Max(peak, 0);
            }
            if (start > peak || peak > end || (start < 0 && end > 0)) continue;
            double v = coords[a];
            if (v == peak) continue;
            if (v <= start || end <= v) return 0;
            scalar *= v < peak ? (v - start) / (peak - start) : (v - end) / (peak - end);
        }
        return scalar;
    }

    /// <summary>
    /// 按 OpenType 规范解析 gid 的 GlyphVariationData：
    /// header = tupleVariationCount(高4 flags/低12 count) + dataOffset + tuple headers；
    /// point numbers 可共享（header 0x8000）或私有（tupleIndex 0x1000）；
    /// deltas 为 packed runs（0x80 zero / 0x40 words / 低6位 count-1），X 全部在前、Y 在后。
    /// </summary>
    private List<TupleDelta>? GlyphDeltas(ushort gid, int glyphPointCount)
    {
        var g = _gvar;
        if (g is null || gid >= g.Offsets.Length - 1) return null;
        var (d, o, _) = _font.Table("gvar");
        int start = o + g.DataStart + g.Offsets[gid];
        int end = o + g.DataStart + g.Offsets[gid + 1];
        if (start + 4 > d.Length || start >= end) return null;

        int packedCount = SfntFont.U16(d, start);
        bool sharedPoints = (packedCount & 0x8000) != 0;
        int tupleCount = packedCount & 0x0FFF;
        int dataOffset = SfntFont.U16(d, start + 2);
        if (tupleCount == 0 || dataOffset == 0) return null;

        // 解析 tuple headers
        var headers = new List<TupleHeader>(tupleCount);
        int hp = start + 4;
        for (int i = 0; i < tupleCount; i++)
        {
            if (hp + 4 > d.Length) return null;
            int size = SfntFont.U16(d, hp);
            int idx = SfntFont.U16(d, hp + 2);
            int tupleIndex = idx & 0x0FFF;
            // 规范：0x8000 = EMBEDDED_PEAK_TUPLE（置位表示 peak 内嵌，未置位表示引用 shared tuple）
            //       0x4000 = INTERMEDIATE_REGION，0x2000 = PRIVATE_POINT_NUMBERS
            bool embeddedPeak = (idx & 0x8000) != 0;
            bool intermediate = (idx & 0x4000) != 0;
            bool privatePoints = (idx & 0x2000) != 0;
            // peakOffset 相对 gvar 表起点；hp 是绝对文件偏移，需减去 o
            int peakOffset = embeddedPeak
                ? hp - o + 4 // 内嵌 peak 紧跟 header
                : g.SharedOffset + tupleIndex * (g.AxisCount + 1) * 2;
            // 内嵌 peak 为 (axisCount+1) 个 F2Dot14；intermediate 的 start/end 各 (axisCount+1) 个
            int peakBytes = (g.AxisCount + 1) * 2;
            // intermediate 的 start/end 总是内嵌在 header 内（紧跟可选的内嵌 peak 之后），即使 peak 来自 shared tuples
            int startOffset = intermediate ? hp - o + 4 + (embeddedPeak ? peakBytes : 0) : -1;
            int endOffset = intermediate ? startOffset + peakBytes : -1;
            int headerSize = 4 + (embeddedPeak ? peakBytes : 0)
                + (intermediate ? peakBytes * 2 : 0);
            headers.Add(new TupleHeader(peakOffset, startOffset, endOffset, size, privatePoints));
            hp += headerSize;
        }
        int dataStart = start + dataOffset;
        int[]? sharedPointsList = null;
        if (sharedPoints)
        {
            sharedPointsList = ReadPackedPoints(d, ref dataStart, glyphPointCount, out int consumed);
            if (sharedPointsList is null) return null;
        }
        var result = new List<TupleDelta>(tupleCount);
        foreach (var h in headers)
        {
            int p = dataStart;
            int[]? points = h.PrivatePoints ? ReadPackedPoints(d, ref p, glyphPointCount, out _) : sharedPointsList;
            if (points is null || points.Length == 0) continue;
            int n = points.Length;
            var values = ReadPackedDeltas(d, ref p, n * 2);
            if (values is null) continue;
            // deltas 以 point number 为索引；构建一个覆盖到最大 point number 的数组
            int maxPoint = 0;
            foreach (int pn in points) maxPoint = Math.Max(maxPoint, pn);
            var byPoint = new (int X, int Y)[maxPoint + 1];
            for (int k = 0; k < n; k++)
                byPoint[points[k]] = (values[k], values[n + k]);
            result.Add(new TupleDelta(h, byPoint));
            // 每个 tuple 的 serialized data 大小由 variationDataSize 指定
            dataStart += h.VariationDataSize;
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// gvar packed point numbers（与 fontTools TupleVariation.decompilePoints_ 对齐）：
    /// count 为 1 或 2 字节（0x80 标志 + 低 7 位左移 8 位）；count=0 表示所有点；
    /// 游程 header 低7位=count-1，0x80 表示 uint16 delta，否则 byte delta；delta 逐项累加。
    /// </summary>
    private static int[]? ReadPackedPoints(byte[] d, ref int p, int glyphPointCount, out int consumed)
    {
        consumed = 0;
        if (p >= d.Length) return null;
        int b = d[p++]; consumed++;
        int n;
        if ((b & 0x80) != 0)
        {
            if (p >= d.Length) return null;
            n = ((b & 0x7F) << 8) | d[p++]; consumed++;
        }
        else n = b;
        if (n == 0)
        {
            var all = new int[glyphPointCount];
            for (int i = 0; i < all.Length; i++) all[i] = i;
            return all;
        }
        if (n > 100000) return null;
        var result = new int[n];
        int idx = 0, current = 0;
        while (idx < n && p < d.Length)
        {
            byte header = d[p++]; consumed++;
            int count = (header & 0x7F) + 1;
            bool words = (header & 0x80) != 0;
            for (int k = 0; k < count && idx < n; k++)
            {
                int delta;
                if (words)
                {
                    if (p + 2 > d.Length) return null;
                    delta = SfntFont.U16(d, p); p += 2; consumed += 2;
                }
                else
                {
                    if (p >= d.Length) return null;
                    delta = d[p++]; consumed++;
                }
                current += delta;
                result[idx++] = current;
            }
        }
        return idx == n ? result : null;
    }

    /// <summary>packed deltas：control byte（0x80 zero / 0x40 int16 / 低6位 count-1）。</summary>
    private static int[]? ReadPackedDeltas(byte[] d, ref int p, int expected)
    {
        var result = new List<int>(expected);
        while (result.Count < expected && p < d.Length)
        {
            byte ctrl = d[p++];
            int count = (ctrl & 0x3F) + 1;
            if ((ctrl & 0x80) != 0) { for (int i = 0; i < count && result.Count < expected; i++) result.Add(0); continue; }
            bool words = (ctrl & 0x40) != 0;
            for (int i = 0; i < count && result.Count < expected; i++)
            {
                if (words)
                {
                    if (p + 2 > d.Length) return null;
                    result.Add(SfntFont.I16(d, p)); p += 2;
                }
                else
                {
                    if (p >= d.Length) return null;
                    result.Add((sbyte)d[p++]);
                }
            }
        }
        return result.Count == expected ? result.ToArray() : null;
    }

    private static double Fixed(byte[] d, int p) => SfntFont.I16(d, p) + SfntFont.U16(d, p + 2) / 65536.0;
    private static double F2Dot14(byte[] d, int p) => SfntFont.I16(d, p) / 16384.0;
}
