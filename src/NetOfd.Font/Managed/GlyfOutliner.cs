using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>字形轮廓来源：TTF glyf 与 CFF 实现的公共契约。</summary>
public interface IGlyphSource
{
    ManagedGlyph GetGlyph(ushort gid);
}

/// <summary>字形轮廓点：x/y 为字体设计单位（relative to baseline，y 向上）。</summary>
public readonly record struct GlyphPoint(int X, int Y, bool OnCurve);

/// <summary>已解析的单个字形轮廓（字体设计单位）。</summary>
public sealed record ManagedGlyph(IReadOnlyList<GlyphPoint> Points, IReadOnlyList<int> ContourEnds, int Advance)
{
    public bool IsEmpty => Points.Count == 0 || ContourEnds.Count == 0;
}

/// <summary>
/// TrueType glyf/loca 轮廓解析器：简单字形 + 复合字形（含组件平移/缩放变换）。
/// 不处理 hinting 指令（OFD 渲染按 outline 即可；hinting 只影响极小字号屏幕显示）。
/// </summary>
public sealed class GlyfOutliner : IGlyphSource
{
    private readonly SfntFont _font;
    private readonly (byte[] Data, int Offset, int Length) _glyf, _loca;
    private readonly bool _longLoca;
    private readonly int _numGlyphs;
    private readonly ushort[] _advances;

    private readonly VariableFont? _variable;
    private IReadOnlyDictionary<string, double>? _axes;

    /// <summary>可选可变字体实例参数：axisValues 的 key 为 fvar tag（如 "wght"）。</summary>
    public GlyfOutliner(SfntFont font, IReadOnlyDictionary<string, double>? axisValues = null)
    {
        _font = font;
        _axes = axisValues;
        _variable = VariableFont.Parse(font);
        _glyf = font.Table("glyf");
        _loca = font.Table("loca");
        _longLoca = SfntFont.U16(font.Data, TableOffset("head") + 50) == 1;
        _numGlyphs = font.NumGlyphs;
        _advances = ReadAdvances(font);
    }

    private int TableOffset(string name)
    {
        var t = _font.Table(name);
        return t.Offset;
    }

    private static ushort[] ReadAdvances(SfntFont font)
    {
        var result = new ushort[font.NumGlyphs];
        if (!font.Has("hmtx")) return result;
        var (d, off, _) = font.Table("hmtx");
        int numberOfHMetrics = font.Has("hhea") ? SfntFont.U16(d, TableOff(font, "hhea") + 34) : font.NumGlyphs;
        if (numberOfHMetrics <= 0) numberOfHMetrics = font.NumGlyphs;
        for (int i = 0; i < font.NumGlyphs; i++)
        {
            int p = off + (i < numberOfHMetrics ? i * 4 : (numberOfHMetrics - 1) * 4);
            if (p + 2 <= d.Length) result[i] = SfntFont.U16(d, p);
        }
        return result;
    }
    private static int TableOff(SfntFont font, string name) => font.Table(name).Offset;

    /// <summary>获取字形轮廓（设计单位）；无效 gid 返回空字形。</summary>
    public ManagedGlyph GetGlyph(ushort gid)
    {
        if (gid >= _numGlyphs) return new ManagedGlyph(Array.Empty<GlyphPoint>(), Array.Empty<int>(), 0);
        var (start, end) = Loca(gid);
        if (end <= start) return new ManagedGlyph(Array.Empty<GlyphPoint>(), Array.Empty<int>(), _advances[gid]);
        var d = _glyf.Data;
        int p = _glyf.Offset + start;
        int contours = SfntFont.I16(d, p);
        var pts = new List<GlyphPoint>();
        var ends = new List<int>();
        if (contours >= 0)
            ParseSimple(d, p + 10, contours, pts, ends);
        else
            ParseComposite(d, p + 10, pts, ends, depth: 0);
        var result = new ManagedGlyph(pts, ends, _advances[gid]);
        return _variable is { IsVariable: true } ? _variable.Apply(gid, result, _axes) : result;
    }

    private (int Start, int End) Loca(ushort gid)
    {
        int p = _loca.Offset + gid * (_longLoca ? 4 : 2);
        if (_longLoca)
        {
            int s = (int)SfntFont.U32(_loca.Data, p);
            int e = (int)SfntFont.U32(_loca.Data, p + 4);
            return (s, e);
        }
        return (SfntFont.U16(_loca.Data, p) * 2, SfntFont.U16(_loca.Data, p + 2) * 2);
    }

    private static void ParseSimple(byte[] d, int p, int contours, List<GlyphPoint> pts, List<int> ends)
    {
        for (int i = 0; i < contours; i++) ends.Add(SfntFont.U16(d, p + i * 2));
        p += contours * 2;
        int instructionLen = SfntFont.U16(d, p); p += 2 + instructionLen;
        int n = ends.Count == 0 ? 0 : ends[^1] + 1;
        var flags = new byte[n];
        for (int i = 0; i < n;)
        {
            byte f = d[p++]; flags[i++] = f;
            if ((f & 8) != 0) // repeat
            {
                int repeat = d[p++];
                while (repeat-- > 0 && i < n) flags[i++] = f;
            }
        }
        int x = 0;
        for (int i = 0; i < n; i++)
        {
            int dx;
            // TrueType 标志：bit1=X_SHORT_VECTOR，bit4=X_SAME_OR_POSITIVE_SHORT。
            // 当 X_SHORT=1 时 bit4 表示「正号」；当 X_SHORT=0 时 bit4 才表示 dx=0。
            // 原实现把 bit4 优先当 0，导致所有短向量丢失，字形坐标严重漂移。
            bool xSame = (flags[i] & 16) != 0, xShort = (flags[i] & 2) != 0;
            if (xShort) { int v = d[p++]; dx = xSame ? v : -v; }
            else if (xSame) dx = 0;
            else { dx = SfntFont.I16(d, p); p += 2; }
            x += dx;
            pts.Add(new GlyphPoint(x, 0, (flags[i] & 1) != 0));
        }
        int y = 0;
        for (int i = 0; i < n; i++)
        {
            int dy;
            bool ySame = (flags[i] & 32) != 0, yShort = (flags[i] & 4) != 0;
            if (yShort) { int v = d[p++]; dy = ySame ? v : -v; }
            else if (ySame) dy = 0;
            else { dy = SfntFont.I16(d, p); p += 2; }
            y += dy;
            pts[i] = pts[i] with { Y = y };
        }
    }

    private void ParseComposite(byte[] d, int p, List<GlyphPoint> pts, List<int> ends, int depth)
    {
        if (depth > 4) return;
        ushort flags;
        do
        {
            flags = SfntFont.U16(d, p); p += 4; // flags + glyphIndex
            ushort gid = SfntFont.U16(d, p - 2);
            var component = GetGlyph(gid);
            int baseIndex = pts.Count;
            double a = 1, b = 0, c = 0, dd = 1, e = 0, f = 0;
            if ((flags & 1) != 0) // ARG_1_AND_2_ARE_WORDS
            { e = SfntFont.I16(d, p); f = SfntFont.I16(d, p + 2); p += 4; }
            else { e = (sbyte)d[p]; f = (sbyte)d[p + 1]; p += 2; }
            if ((flags & 8) != 0) // WE_HAVE_A_SCALE
            { a = dd = SfntFont.I16(d, p) / 16384.0; p += 2; }
            else if ((flags & 64) != 0) // X_AND_Y_SCALE
            { a = SfntFont.I16(d, p) / 16384.0; dd = SfntFont.I16(d, p + 2) / 16384.0; p += 4; }
            else if ((flags & 128) != 0) // TWO_BY_TWO
            {
                a = SfntFont.I16(d, p) / 16384.0; b = SfntFont.I16(d, p + 2) / 16384.0;
                c = SfntFont.I16(d, p + 4) / 16384.0; dd = SfntFont.I16(d, p + 6) / 16384.0; p += 8;
            }
            foreach (var pt in component.Points)
                pts.Add(new GlyphPoint((int)Math.Round(a * pt.X + c * pt.Y + e), (int)Math.Round(b * pt.X + dd * pt.Y + f), pt.OnCurve));
            foreach (var end in component.ContourEnds) ends.Add(baseIndex + end);
        } while ((flags & 32) != 0); // MORE_COMPONENTS
    }
}
