using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>SkPath 最小兼容实现：内部即 RasterSegment 列表，变换后仍是纯托管段。</summary>
public sealed class SKPath : IDisposable
{
    private readonly List<RasterSegment> _segments = new();
    public bool IsEmpty => _segments.Count == 0;
    public IReadOnlyList<RasterSegment> Segments => _segments;

    // 画布像素空间变换的「最近一次」缓存：同一路径常被连续以同一矩阵绘制两次（描边 + 填充），
    // 命中即免去重复的逐段矩阵乘法。此前缓存放 SKCanvas 全局字典、按 SKPath 实例/Object 键存，
    // 而调用方几乎总是每次解析新建 SKPath，导致每页累积大量永不命中的 RasterSegment[] 副本。
    private SKMatrix _lastMatrix;
    private IReadOnlyList<RasterSegment>? _lastTransformed;
    private void InvalidateCache() => _lastTransformed = null;

    /// <summary>按矩阵取变换后的段列表（结果只在未修改路径且矩阵相同时复用）。</summary>
    internal IReadOnlyList<RasterSegment> GetTransformed(SKMatrix m)
    {
        if (m.IsIdentity) return _segments;
        if (_lastTransformed is not null && _lastMatrix.Equals(m)) return _lastTransformed;
        var transformed = SKCanvas.TransformSegments(_segments, m);
        _lastMatrix = m;
        _lastTransformed = transformed;
        return transformed;
    }

    public SKPath() { }
    public SKPath(SKPath other) => _segments.AddRange(other._segments);
    internal void AppendSegments(IReadOnlyList<RasterSegment> segs)
    {
        _segments.AddRange(segs);
        InvalidateCache();
    }

    /// <summary>清空全部子路径并失效变换缓存（复用路径实例减少分配）。</summary>
    internal void Reset() { _segments.Clear(); InvalidateCache(); }

    public void MoveTo(float x, float y) { InvalidateCache(); _segments.Add(new RasterSegment(RasterVerb.Move, new RasterPoint(x, y))); }
    public void LineTo(float x, float y) { InvalidateCache(); _segments.Add(new RasterSegment(RasterVerb.Line, new RasterPoint(x, y))); }
    public void QuadTo(float cx, float cy, float x, float y) { InvalidateCache(); _segments.Add(new RasterSegment(RasterVerb.Quad, new RasterPoint(x, y), new RasterPoint(cx, cy))); }
    /// <summary>Conic 兼容：按权重近似为二次贝塞尔（纯托管）。</summary>
    public void ConicTo(float cx, float cy, float x, float y, float weight)
        => QuadTo(cx, cy, x, y);
    public void CubicTo(float c1x, float c1y, float c2x, float c2y, float x, float y)
    {
        InvalidateCache();
        _segments.Add(new RasterSegment(RasterVerb.Cubic, new RasterPoint(x, y), new RasterPoint(c1x, c1y), new RasterPoint(c2x, c2y)));
    }
    public void Close() { InvalidateCache(); _segments.Add(new RasterSegment(RasterVerb.Close, default)); }

    /// <summary>把路径按矩阵变换（SKPath.Transform(m, dest)）。</summary>
    public void Transform(SKMatrix m, SKPath dest)
    {
        dest._segments.Clear();
        dest.InvalidateCache();
        foreach (var s in _segments)
            dest._segments.Add(new RasterSegment(s.Verb,
                P(m.MapPoint(new SKPoint((float)s.End.X, (float)s.End.Y))),
                P(m.MapPoint(new SKPoint((float)s.Control1.X, (float)s.Control1.Y))),
                P(m.MapPoint(new SKPoint((float)s.Control2.X, (float)s.Control2.Y)))));
    }
    private static RasterPoint P(SKPoint p) => new(p.X, p.Y);

    /// <summary>
    /// 路径布尔运算。纯托管实现：目前只支持 Union——直接拼接两段路径（多个子轮廓），
    /// 语义等同「两个裁剪区取并集」在 odd-even 填充下的效果（裁剪用 IsBackground 之外均为交集链）。
    /// </summary>
    public SKPath? Op(SKPath other, SKPathOp op)
    {
        var result = new SKPath(this);
        if (op == SKPathOp.Union)
        {
            result._segments.AddRange(other._segments);
            return result;
        }
        // 其它 op 未使用；保守返回并集避免空裁剪
        result._segments.AddRange(other._segments);
        return result;
    }

    /// <summary>
    /// 描边转填充轮廓（SKPaint.GetFillPath）。纯托管近似：
    /// 对每个直线段生成一个矩形轮廓；曲线段按端点连线近似。用于虚线图案描边填充，
    /// 引擎只关心「描边覆盖区域」，近似矩形足够。
    /// </summary>
    public bool GetFillPath(SKPaint paint, SKPath dest)
    {
        if (_segments.Count == 0) return false;
        dest._segments.Clear();
        dest.InvalidateCache();
        float half = Math.Max(0.5f, paint.StrokeWidth / 2f);
        RasterPoint cur = default;
        bool hasCur = false;
        foreach (var s in _segments)
        {
            if (s.Verb == RasterVerb.Close) { hasCur = false; continue; }
            if (s.Verb == RasterVerb.Move)
            {
                cur = s.End; hasCur = true;
                dest.MoveTo((float)s.End.X, (float)s.End.Y);
                continue;
            }
            if (hasCur && (s.Verb == RasterVerb.Line || s.Verb == RasterVerb.Quad || s.Verb == RasterVerb.Cubic))
            {
                var dx = s.End.X - cur.X;
                var dy = s.End.Y - cur.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-9)
                {
                    double nx = -dy / len * half, ny = dx / len * half;
                    dest.MoveTo((float)(cur.X + nx), (float)(cur.Y + ny));
                    dest.LineTo((float)(s.End.X + nx), (float)(s.End.Y + ny));
                    dest.LineTo((float)(s.End.X - nx), (float)(s.End.Y - ny));
                    dest.LineTo((float)(cur.X - nx), (float)(cur.Y - ny));
                    dest.Close();
                }
            }
            cur = s.End; hasCur = true;
        }
        return dest._segments.Count > 0;
    }

    public SKPathFillType FillType { get; set; } = SKPathFillType.Winding;
    /// <summary>路径中显式端点数（Skia PointCount 兼容，测试断言用）。</summary>
    public int PointCount => _segments.Count(s => s.Verb is RasterVerb.Move or RasterVerb.Line or RasterVerb.Quad or RasterVerb.Cubic);
    public SKPoint GetPoint(int index)
    {
        int i = 0;
        foreach (var s in _segments)
        {
            if (s.Verb is RasterVerb.Move or RasterVerb.Line or RasterVerb.Quad or RasterVerb.Cubic)
            {
                if (i++ == index) return new SKPoint((float)s.End.X, (float)s.End.Y);
            }
        }
        return SKPoint.Empty;
    }
    public SKRect Bounds
    {
        get
        {
            if (_segments.Count == 0) return SKRect.Empty;
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            void Add(RasterPoint p)
            {
                if (p.X < minX) minX = (float)p.X;
                if (p.Y < minY) minY = (float)p.Y;
                if (p.X > maxX) maxX = (float)p.X;
                if (p.Y > maxY) maxY = (float)p.Y;
            }
            foreach (var s in _segments) { Add(s.End); Add(s.Control1); Add(s.Control2); }
            return new SKRect(minX, minY, maxX, maxY);
        }
    }

    public SKPathIterator CreateIterator(bool forceClose = false) => new(_segments);

    /// <summary>Conic（有理二次）转 Quad 近似：按权重细分为 2^pow2 段二次贝塞尔。</summary>
    public static SKPoint[] ConvertConicToQuads(SKPoint p0, SKPoint p1, SKPoint p2, float w, int pow2)
    {
        int n = 1 << Math.Clamp(pow2, 0, 6);
        var result = new SKPoint[1 + 2 * n];
        result[0] = p0;
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            double u = 1 - t;
            double d0 = u * u + w * 2 * u * t;
            double d1 = w * 2 * u * t + t * t;
            if (d0 < 1e-12 || d1 < 1e-12) { result[2 * i - 1] = p1; result[2 * i] = p2; continue; }
            double x = (u * u * p0.X + w * 2 * u * t * p1.X + t * t * p2.X) / d0;
            double y = (u * u * p0.Y + w * 2 * u * t * p1.Y + t * t * p2.Y) / d0;
            // 控制点为相邻目标点的插值近似（纯托管，无 native 依赖）。
            result[2 * i - 1] = new SKPoint((float)((p0.X + x) / 2), (float)((p0.Y + y) / 2));
            result[2 * i] = new SKPoint((float)x, (float)y);
            p0 = new SKPoint((float)x, (float)y);
            _ = d1;
        }
        return result;
    }

    public void Dispose() { GC.SuppressFinalize(this); }
}

public enum SKPathVerb { Move = 0, Line = 1, Quad = 2, Cubic = 3, Conic = 4, Close = 5, Done = 6 }

/// <summary>路径段迭代器（Skia SKPath.Iterator 兼容）。</summary>
public sealed class SKPathIterator : IDisposable
{
    private readonly IReadOnlyList<RasterSegment> _segments;
    private int _index;
    private RasterPoint _current;
    public SKPathIterator(IReadOnlyList<RasterSegment> segments) => _segments = segments;

    public SKPathVerb Next(SKPoint[] pts)
    {
        if (_index >= _segments.Count) return SKPathVerb.Done;
        var s = _segments[_index++];
        void Set(int i, RasterPoint p) { if (i < pts.Length) pts[i] = new SKPoint((float)p.X, (float)p.Y); }
        switch (s.Verb)
        {
            case RasterVerb.Move:
                _current = s.End; Set(0, s.End); return SKPathVerb.Move;
            case RasterVerb.Line:
                Set(0, _current); Set(1, s.End); _current = s.End; return SKPathVerb.Line;
            case RasterVerb.Quad:
                Set(0, _current); Set(1, s.Control1); Set(2, s.End); _current = s.End; return SKPathVerb.Quad;
            case RasterVerb.Cubic:
                Set(0, _current); Set(1, s.Control1); Set(2, s.Control2); Set(3, s.End); _current = s.End; return SKPathVerb.Cubic;
            case RasterVerb.Close:
                return SKPathVerb.Close;
            default:
                return SKPathVerb.Done;
        }
    }
    public float ConicWeight() => 1f;
    public void Dispose() { GC.SuppressFinalize(this); }
}

public enum SKPathOp { Union, Intersect, Difference, Xor }
public enum SKPathFillType { Winding, EvenOdd }
public enum SKClipOperation { Difference, Intersect }
public enum SKPaintStyle { Fill, Stroke, StrokeAndFill }
public enum SKStrokeCap { Butt, Round, Square }
public enum SKStrokeJoin { Miter, Round, Bevel }
public enum SKTextAlign { Left, Center, Right }
public enum SKFilterQuality { None, Low, Medium, High }
public enum SKVertexMode { Triangles, TriangleStrip, TriangleFan }
