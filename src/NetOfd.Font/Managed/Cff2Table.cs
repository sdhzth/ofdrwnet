using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace NetOfd.Font.Managed;

/// <summary>
/// CFF2（OpenType 可变 CFF）表解析：header / Top DICT / FDArray / VarStore，
/// 以及 CFF2 charstring 新增的 vsindex(15) 与 blend(16) 操作数求值。
/// 纯托管；结构对照 fontTools cffLib.CFF2Font / otTables.VarStore。
/// </summary>
internal sealed class Cff2Table
{
    private readonly byte[] _d;
    private readonly int _base, _end;
    private readonly VariationStore? _store;
    private readonly Dictionary<int, List<double>> _top = new();
    private readonly List<Dictionary<int, List<double>>> _fdArray = new();
    private readonly double[] _norm;

    public bool IsValid => _store is not null;
    public int VarDataCount => _store?.DataCount ?? 0;
    public int RegionCount => _store?.RegionCount ?? 0;
    public IReadOnlyList<double> NormalizedCoords => _norm;
    /// <summary>FDIndex → vsindex（FD DICT Private 中的 CFF2 扩展 op 6）。</summary>
    public IReadOnlyList<int> FdVsIndices { get; }

    public int CharStringsOffset => DictInt(_top, 17, 0);
    public int FDArrayOffset => DictInt(_top, 1200 + 36, 0);
    public int FDSelectOffset => DictInt(_top, 1200 + 37, 0);
    public int VarStoreOffset => DictInt(_top, 24, 0);

    private Cff2Table(byte[] d, int b, int end, Dictionary<int, List<double>> top,
        List<Dictionary<int, List<double>>> fds, VariationStore? store, double[] norm)
    {
        _d = d; _base = b; _end = end; _top = top; _fdArray = fds; _store = store; _norm = norm;
        var vs = new List<int>();
        foreach (var fd in fds)
        {
            var priv = PrivateDict(fd);
            vs.Add(DictInt(priv, 22, 0)); // vsindex in CFF2 Private DICT
        }
        FdVsIndices = vs;
    }

    public static Cff2Table? Parse(SfntFont font, IReadOnlyDictionary<string, double>? axisValues)
    {
        if (!font.Has("CFF2")) return null;
        var t = font.Table("CFF2");
        var d = t.Data;
        int b = t.Offset, end = b + t.Length;
        if (b + 7 > end || d[b] != 2) return null; // major=2
        int topLen = SfntFont.U16(d, b + 3);
        int p = b + 5;
        if (p + topLen > end) return null;
        var top = ReadDict(d, p, p + topLen);
        var store = VariationStore.ParseCff2(d, b, end, DictInt(top, 24, 0));
        var fds = new List<Dictionary<int, List<double>>>();
        int fdOff = DictInt(top, 1200 + 36, 0);
        if (fdOff > 0)
        {
            int fp = b + fdOff;
            var index = ReadIndex(d, ref fp, end);
            foreach (var raw in index) fds.Add(ReadDict(raw, 0, raw.Length));
        }
        var norm = NormalizeAxes(font, axisValues);
        return new Cff2Table(d, b, end, top, fds, store, norm);
    }

    /// <summary>fvar 轴线性归一化（CFF2 VarStore 专用，避免与 VariableFont.Parse 递归）。</summary>
    private static double[] NormalizeAxes(SfntFont font, IReadOnlyDictionary<string, double>? values)
    {
        if (!font.Has("fvar")) return Array.Empty<double>();
        var (d, o, len) = font.Table("fvar");
        if (len < 16) return Array.Empty<double>();
        int ap = o + SfntFont.U16(d, o + 4), n = SfntFont.U16(d, o + 8);
        var result = new double[n];
        for (int i = 0; i < n; i++)
        {
            int q = ap + i * 20;
            string tag = SfntFont.Ascii(d, q, 4);
            double min = Fixed(d, q + 4), def = Fixed(d, q + 8), max = Fixed(d, q + 12);
            double v = values is not null && values.TryGetValue(tag, out var x) ? x : def;
            result[i] = max > min ? Math.Clamp((v - def) / (v < def ? def - min : max - def), -1, 1) : 0;
        }
        return result;
    }

    private static double Fixed(byte[] d, int p) => SfntFont.I16(d, p) + SfntFont.U16(d, p + 2) / 65536.0;

    /// <summary>blend：给定 nValues 个数的值栈片段，加上 vsindex 指定的 variation deltas。</summary>
    public double[] Blend(int vsindex, IReadOnlyList<double> values)
    {
        int n = values.Count;
        var result = new double[n];
        for (int i = 0; i < n; i++) result[i] = values[i];
        if (_store is null || vsindex < 0 || vsindex >= _store.DataCount) return result;
        for (int i = 0; i < n; i++)
            result[i] += _store.GetDelta(vsindex, i, _norm);
        return result;
    }

    /// <summary>读取 FD DICT 的 Private 子 DICT（CFF2 FD 的 op 18 = [size, offset]）。</summary>
    private Dictionary<int, List<double>> PrivateDict(Dictionary<int, List<double>> fd)
    {
        if (!fd.TryGetValue(18, out var a) || a.Count < 2) return new Dictionary<int, List<double>>();
        int len = (int)a[0], off = (int)a[1];
        if (off < 0 || len <= 0 || _base + off + len > _end) return new Dictionary<int, List<double>>();
        return ReadDict(_d, _base + off, _base + off + len);
    }

    private static int DictInt(Dictionary<int, List<double>> dict, int op, int def)
        => dict.TryGetValue(op, out var l) && l.Count > 0 ? (int)l[0] : def;

    // ---- CFF DICT / INDEX（与 CffOutliner 同语义，独立实现避免耦合） ----
    private static Dictionary<int, List<double>> ReadDict(byte[] d, int p, int end)
    {
        var result = new Dictionary<int, List<double>>();
        var stack = new List<double>();
        while (p < end)
        {
            byte b = d[p++];
            if (b <= 21 || b == 24) // CFF2: op 24 = VarStore
            {
                int op = b == 12 ? 1200 + d[p++] : b;
                if (!result.TryGetValue(op, out var l)) result[op] = l = new List<double>();
                l.AddRange(stack); stack.Clear();
            }
            else stack.Add(ReadNumber(d, ref p, b));
        }
        return result;
    }

    private static double ReadNumber(byte[] d, ref int p, byte b)
    {
        if (b == 28) { int v = SfntFont.I16(d, p); p += 2; return v; }
        if (b == 29) { int v = (int)SfntFont.U32(d, p); p += 4; return v; }
        if (b == 30)
        {
            var sb = new StringBuilder();
            while (p < d.Length)
            {
                byte n = d[p++];
                int hi = n >> 4, lo = n & 15;
                if (hi == 15) break;
                if (hi == 14) sb.Append('-');
                else if (hi == 12) sb.Append('.');
                else if (hi == 11) sb.Append('E');
                else if (hi < 10) sb.Append((char)('0' + hi));
                if (lo == 15) break;
                if (lo == 14) sb.Append('-');
                else if (lo == 12) sb.Append('.');
                else if (lo == 11) sb.Append('E');
                else if (lo < 10) sb.Append((char)('0' + lo));
            }
            return double.TryParse(sb.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        }
        if (b >= 32 && b <= 246) return b - 139;
        if (b >= 247 && b <= 250) { int v = (b - 247) * 256 + d[p++] + 108; return v; }
        if (b >= 251 && b <= 254) { int v = -(b - 251) * 256 - d[p++] - 108; return v; }
        return 0;
    }

    private static List<byte[]> ReadIndex(byte[] d, ref int p, int end)
    {
        var result = new List<byte[]>();
        if (p + 2 > end) return result;
        int count = SfntFont.U16(d, p); p += 2;
        if (count == 0) return result;
        if (p >= end) return result;
        int offSize = d[p++];
        if (offSize < 1 || offSize > 4 || p + (count + 1) * offSize > end) return result;
        var offsets = new int[count + 1];
        for (int i = 0; i <= count; i++)
        {
            int v = 0;
            for (int k = 0; k < offSize; k++) v = (v << 8) | d[p++];
            offsets[i] = v;
        }
        int dataStart = p;
        for (int i = 0; i < count; i++)
        {
            int s = dataStart + offsets[i] - 1, len = offsets[i + 1] - offsets[i];
            if (s < 0 || len < 0 || s + len > end) break;
            var item = new byte[len];
            Buffer.BlockCopy(d, s, item, 0, len);
            result.Add(item);
        }
        return result;
    }
}
