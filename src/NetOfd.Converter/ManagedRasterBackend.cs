using System;
using System.Collections.Generic;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管光栅后端（P0：去 SkiaSharp 第一步）。消费后端无关的 <see cref="RasterPage"/>，
/// 以 4× 超采样扫描输出 <see cref="RasterBitmap"/>（RGBA8888）。
/// <para>不调用任何平台图形 API、不依赖 SkiaSharp 任何类型，Windows/Linux/macOS 结果一致。</para>
/// </summary>
public sealed class ManagedRasterBackend : IRasterBackend, IRasterSceneBackend
{
    public string Name => RenderBackendNames.ManagedRaster;

    private readonly RasterColorSpace _colorSpace;
    public ManagedRasterBackend(RasterColorSpace? colorSpace = null)
        => _colorSpace = colorSpace ?? RasterColorSpace.Default;

    public RasterBitmap? Render(RasterPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        int w = page.PixelWidth, h = page.PixelHeight;
        if (w <= 0 || h <= 0) return null;
        var result = new RasterBitmap(w, h);
        RenderCore(page, result.Pixels, w, h);
        return result;
    }

    public bool RenderInto(RasterPage page, RasterBitmap target)
    {
        if (page is null || target is null) return false;
        int w = page.PixelWidth, h = page.PixelHeight;
        if (target.Width != w || target.Height != h) return false;
        Array.Clear(target.Pixels);
        RenderCore(page, target.Pixels, w, h);
        return true;
    }

    /// <summary>
    /// 直接渲染到调用方已分配并清屏的目标缓冲（SKCanvas.FlushToTarget 使用）。
    /// 避免每页再分配一张 w*h*4 的 RasterBitmap 并整页拷贝（200DPI 约 15MB/页）。
    /// </summary>
    internal void RenderIntoTarget(RasterPage page, byte[] dst)
        => RenderCore(page, dst, page.PixelWidth, page.PixelHeight);

    public IRasterScene Prepare(RasterPage page, RasterColorSpace colorSpace)
        => new ManagedRasterScene(page.Clone(), colorSpace);

    private const int Sub = 4;
    private const double FlatStep = 0.5;

    /// <summary>
    /// 轴对齐矩形且为纯色、无裁剪时，4× 子采样全部落在矩形内部（或全部外部），
    /// 因此 Sub=1 与 Sub=4 逐像素完全等价；对大填充块可省去 16× 交点判定与渐变得分。
    /// </summary>
    private static bool CanUseSingleSample(IReadOnlyList<IReadOnlyList<Pt>> contours,
        RasterPaint paint, bool evenOdd, IReadOnlyList<IReadOnlyList<Pt>>? clip)
    {
        if (clip is not null || paint.Gradient is not null || evenOdd || contours.Count != 1)
            return false;
        var c = contours[0];
        if (c.Count < 4) return false;
        double minX = double.PositiveInfinity, maxX = double.NegativeInfinity;
        double minY = double.PositiveInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < c.Count; i++)
        {
            var p = c[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        // 宽/高至少 2px 且四边严格落在整数像素网格上，才能确保每个像素的 4 个子采样点全在内部或全在外部
        const double eps = 1e-9;
        if (maxX - minX < 2 || maxY - minY < 2) return false;
        if (Math.Abs(minX - Math.Round(minX)) > eps || Math.Abs(maxX - Math.Round(maxX)) > eps ||
            Math.Abs(minY - Math.Round(minY)) > eps || Math.Abs(maxY - Math.Round(maxY)) > eps)
            return false;
        // 顶点全部落在 bbox 的四条边上（轴对齐矩形判定，容差 1e-9）
        foreach (var p in c)
            if (Math.Abs(p.X - minX) > eps && Math.Abs(p.X - maxX) > eps &&
                Math.Abs(p.Y - minY) > eps && Math.Abs(p.Y - maxY) > eps)
                return false;
        return true;
    }

    private readonly record struct Pt(double X, double Y);

    private static void RenderCore(RasterPage page, byte[] dst, int w, int h)
    {
        // 编译器（GraphicLevelCompiler / DefaultPageCompiler）已在命令 Transform 中完成 mm→px 缩放，
        // 此处不得重复乘 page.Dpi/25.4（否则图元飞出画布，整页全黑）。
        bool prof = RenderProfiler.On;
        foreach (var cmd in page.Commands)
        {
            if (prof) RenderProfiler.AddCmd();
            // 整页背景：对应 Skia canvas.Clear，直接清屏为纯色，
            // 不走多边形超采样（否则边界像素会变成半透明，与 Skia 不一致）。
            if (cmd.IsBackground)
            {
                var bc = cmd.Paint.Color;
                if (BitConverter.IsLittleEndian)
                {
                    uint pattern = (uint)(bc.R | (bc.G << 8) | (bc.B << 16) | (bc.A << 24));
                    System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst.AsSpan()).Fill(pattern);
                }
                else
                {
                    for (int i = 0; i + 3 < dst.Length; i += 4)
                    { dst[i] = bc.R; dst[i + 1] = bc.G; dst[i + 2] = bc.B; dst[i + 3] = bc.A; }
                }
                continue;
            }
            if (cmd.Group != RasterGroupKind.None) continue;
            var m = cmd.Transform;
            // ClipIsPixel：SKCanvas.ClipPath 已把段变换到像素坐标，后端不得再乘命令矩阵。
            // 裁剪行桶按整页构建一次，供同一命令的全部描边段/填充复用：
            // 带裁剪的虚线/描边命令可能有上千条线段，旧实现每段都重建裁剪桶，O(段数×裁剪边数)。
            ClipMask? clipMask = null;
            if (cmd.Clip is { Count: > 0 })
            {
                var clipContours = Flatten(cmd.Clip, cmd.ClipIsPixel ? RasterMatrix.Identity : m);
                clipMask = new ClipMask(clipContours, Scratch, h);
            }
            else if (cmd.Clip is not null) continue;

            if (cmd.Image is { Width: > 0, Height: > 0 } img)
                DrawImage(dst, img, m, clipMask?.Contours, cmd.Interpolate != false, w, h, cmd.ClipEvenOdd);
            // 高洛德网格命令只有 Gradient.Mesh、没有 Path（DrawVertices 直接发指令），
            // 必须在路径分支之前独立处理，否则整块网格被跳过（输出全白）。
            else if (cmd.Paint.Gradient?.Mesh is { } standaloneMesh && cmd.Stroke is null)
                DrawMesh(dst, standaloneMesh, RasterMatrix.Scale(page.Dpi / 25.4, page.Dpi / 25.4), w, h);
            else if (cmd.Path is { Count: > 0 } path)
            {
                var contours = Flatten(path, m);
                // 描边只需两点（开放直线），不可套用填充路径的 ≥3 点门槛。
                if (cmd.Stroke is null && CountPoints(contours) < 3) continue;
                if (cmd.Paint.Gradient?.Mesh is { } mesh && cmd.Stroke is null)
                    DrawMesh(dst, mesh, RasterMatrix.Scale(page.Dpi / 25.4, page.Dpi / 25.4), w, h);
                else if (cmd.Stroke is null)
                    FillPolygon(dst, contours, cmd.Paint, cmd.EvenOdd, clipMask, w, h, cmd.ClipEvenOdd);
                else
                    DrawStroke(dst, contours, cmd, m, clipMask, w, h);
            }
        }
    }

    private static List<List<Pt>> Flatten(IReadOnlyList<RasterSegment> segs, RasterMatrix m)
    {
        // 一条路径可含多个子轮廓（Move 开始新轮廓；字形的外框与内孔各是一个轮廓）。
        // 必须分别闭合，再统一按 winding/even-odd 判定，否则孔会被连边错误填充。
        var contours = new List<List<Pt>>();
        var result = new List<Pt>();
        Pt cur = default;
        bool hasCur = false;
        void NewContour(Pt p)
        {
            if (result.Count > 0) contours.Add(result);
            result = new List<Pt> { p };
            cur = p; hasCur = true;
        }
        foreach (var s in segs)
        {
            var rp = m.Transform(s.End);
            var p = new Pt(rp.X, rp.Y);
            switch (s.Verb)
            {
                case RasterVerb.Move:
                    NewContour(p); break;
                case RasterVerb.Line:
                    if (!hasCur) NewContour(p); else { result.Add(p); cur = p; }
                    break;
                case RasterVerb.Quad:
                {
                    if (!hasCur) break;
                    var cp = m.Transform(s.Control1); var c = new Pt(cp.X, cp.Y);
                    int n = Math.Max(1, (int)Math.Ceiling((Dist(cur, c) + Dist(c, new Pt(p.X, p.Y))) / FlatStep));
                    for (int i = 1; i <= n; i++)
                    {
                        double t = i / (double)n, u = 1 - t;
                        result.Add(new Pt(u * u * cur.X + 2 * u * t * c.X + t * t * p.X,
                                          u * u * cur.Y + 2 * u * t * c.Y + t * t * p.Y));
                    }
                    cur = new Pt(p.X, p.Y); break;
                }
                case RasterVerb.Cubic:
                {
                    if (!hasCur) break;
                    var t1 = m.Transform(s.Control1); var t2 = m.Transform(s.Control2);
                    var c1 = new Pt(t1.X, t1.Y); var c2 = new Pt(t2.X, t2.Y);
                    int n = Math.Max(1, (int)Math.Ceiling((Dist(cur, c1) + Dist(c1, c2) + Dist(c2, new Pt(p.X, p.Y))) / FlatStep));
                    for (int i = 1; i <= n; i++)
                    {
                        double t = i / (double)n, u = 1 - t;
                        result.Add(new Pt(u * u * u * cur.X + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * p.X,
                                          u * u * u * cur.Y + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * p.Y));
                    }
                    cur = new Pt(p.X, p.Y); break;
                }
                case RasterVerb.Close:
                    // 闭合段必须显式补回本轮廓起点（DrawStroke 逐边描边需要最后一条边）。
                    if (hasCur && result.Count > 1 && Dist(cur, result[0]) > 1e-9)
                        result.Add(result[0]);
                    break;
            }
        }
        if (result.Count > 0) contours.Add(result);
        return contours;
    }

    private static int CountPoints(IReadOnlyList<IReadOnlyList<Pt>> contours)
    {
        int n = 0; foreach (var c in contours) n += c.Count; return n;
    }

    private static double Dist(Pt a, Pt b) => Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y);

    private static (int X0, int Y0, int X1, int Y1) Bounds(IReadOnlyList<IReadOnlyList<Pt>> contours)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var poly in contours)
        foreach (var p in poly)
        {
            if (p.X < x0) x0 = p.X; if (p.X > x1) x1 = p.X;
            if (p.Y < y0) y0 = p.Y; if (p.Y > y1) y1 = p.Y;
        }
        return (X0: (int)Math.Floor(x0), Y0: (int)Math.Floor(y0), X1: (int)Math.Ceiling(x1), Y1: (int)Math.Ceiling(y1));
    }

    private static bool InPolygon(IReadOnlyList<IReadOnlyList<Pt>> contours, double x, double y, bool evenOdd)
    {
        bool inside = false; int winding = 0;
        foreach (var poly in contours)
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                var a = poly[j]; var b = poly[i];
                if ((b.Y > y) != (a.Y > y))
                {
                    double xc = a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
                    if (x < xc) { inside = !inside; winding += b.Y > a.Y ? 1 : -1; }
                }
            }
        return evenOdd ? inside : winding != 0;
    }

    /// <summary>
    /// 扫描线边：规范化为 y 递增（a.Y &lt;= b.Y），记录 y 区间与 x 斜率。
    /// </summary>
    private readonly struct ScanEdge
    {
        public readonly double YMin, YMax, XAtMin, InvSlope;
        public readonly int Dir; // +1 上行，-1 下行；与 InPolygon 的 winding 符号一致

        public ScanEdge(Pt a, Pt b)
        {
            if (a.Y <= b.Y)
            {
                YMin = a.Y; YMax = b.Y; XAtMin = a.X;
                InvSlope = (b.X - a.X) / (b.Y - a.Y);
                Dir = 1;
            }
            else
            {
                YMin = b.Y; YMax = a.Y; XAtMin = b.X;
                InvSlope = (a.X - b.X) / (a.Y - b.Y);
                Dir = -1;
            }
        }

        public double XAt(double y) => XAtMin + (y - YMin) * InvSlope;
    }

    /// <summary>
    /// 预构建扫描线边表：按 y 区间分桶，避免每行重复遍历全部边。
    /// 数学上与原 RowEdges + InPolygonEdges 等价（半开区间 [YMin, YMax) 与 (b.Y &gt; y) != (a.Y &gt; y) 一致）。
    /// </summary>
    private sealed class EdgeTable
    {
        private readonly List<ScanEdge>[] _buckets;
        private readonly int _yBase;
        private readonly int _rows;

        public EdgeTable(IReadOnlyList<IReadOnlyList<Pt>> contours, int yBase, int rows)
        {
            _yBase = yBase;
            _rows = Math.Max(1, rows);
            _buckets = new List<ScanEdge>[_rows];
            foreach (var poly in contours)
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                {
                    var a = poly[j]; var b = poly[i];
                    if (a.Y == b.Y) continue; // 水平边永不满足 (b.Y > y) != (a.Y > y)
                    var e = new ScanEdge(a, b);
                    int yStart = (int)Math.Floor(e.YMin) - yBase;
                    int yEnd = (int)Math.Ceiling(e.YMax) - yBase;
                    if (yStart < 0) yStart = 0;
                    if (yEnd >= _rows) yEnd = _rows - 1;
                    if (yStart > yEnd) continue;
                    for (int r = yStart; r <= yEnd; r++)
                        (_buckets[r] ??= new List<ScanEdge>()).Add(e);
                }
        }

        public List<ScanEdge>? ForRow(int py)
        {
            int r = py - _yBase;
            return r >= 0 && r < _rows ? _buckets[r] : null;
        }
    }

    /// <summary>
    /// 某子采样行按 X 排序的交点表 + 前缀统计，O(log K) 判定 Inside。
    /// </summary>
    private readonly struct CrossingRow
    {
        public readonly double[] X;
        public readonly bool[] SuffixOdd;
        public readonly int[] SuffixWinding;
        public int Count => X.Length;

        public CrossingRow(List<ScanEdge>? edges, double y)
        {
            var list = new List<(double X, int Dir)>();
            if (edges is not null)
                foreach (var e in edges)
                    if (y >= e.YMin && y < e.YMax)
                        list.Add((e.XAt(y), e.Dir));
            list.Sort(static (a, b) => a.X.CompareTo(b.X));
            int n = list.Count;
            X = new double[n];
            SuffixOdd = new bool[n];
            SuffixWinding = new int[n];
            bool odd = false; int wind = 0;
            for (int i = n - 1; i >= 0; i--)
            {
                X[i] = list[i].X;
                odd = !odd;
                wind += list[i].Dir;
                SuffixOdd[i] = odd;
                SuffixWinding[i] = wind;
            }
        }

        /// <summary>等价于原 InPolygonEdges：累加所有 xc &gt; x 的交点。</summary>
        public bool Contains(double x, bool evenOdd)
        {
            int lo = 0, hi = X.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (X[mid] > x) hi = mid; else lo = mid + 1;
            }
            return lo < X.Length && (evenOdd ? SuffixOdd[lo] : SuffixWinding[lo] != 0);
        }

        /// <summary>用已求出的交点下标直接判定（配合单调游标避免重复二分）。</summary>
        public bool ContainsAt(int idx, bool evenOdd) =>
            idx < X.Length && (evenOdd ? SuffixOdd[idx] : SuffixWinding[idx] != 0);

        /// <summary>
        /// 求该扫描线与多边形（及可选裁剪区）的填充区间 [xStart, xEnd) 列表，已按 X 升序、互不重叠。
        /// 精确面积覆盖抗锯齿用：与像素列 [px, px+1] 求交长度即覆盖率，避免点采样量化误差。
        /// </summary>
        public List<(double X0, double X1)> Spans(bool evenOdd, CrossingRow? clipRow)
        {
            var spans = new List<(double, double)>();
            int n = X.Length;
            int ci = 0;
            var clipSpans = clipRow is null ? null : clipRow.Value.OddSpans();
            for (int i = 0; i + 1 < n; i++)
            {
                if (!(evenOdd ? SuffixOdd[i + 1] : SuffixWinding[i + 1] != 0)) continue;
                double a = X[i], b = X[i + 1];
                if (b <= a) continue;
                if (clipSpans is null) { spans.Add((a, b)); continue; }
                while (ci < clipSpans.Count && clipSpans[ci].X1 <= a) ci++;
                for (int k = ci; k < clipSpans.Count && clipSpans[k].X0 < b; k++)
                {
                    double s = Math.Max(a, clipSpans[k].X0), e = Math.Min(b, clipSpans[k].X1);
                    if (e > s) spans.Add((s, e));
                }
            }
            return spans;
        }

        private List<(double X0, double X1)> OddSpans()
        {
            var spans = new List<(double, double)>();
            for (int i = 0; i + 1 < X.Length; i++)
            {
                if (SuffixOdd[i + 1] && X[i + 1] > X[i]) spans.Add((X[i], X[i + 1]));
            }
            return spans;
        }
    }

    private static RasterColor GradientColor(RasterGradient g, double x, double y)
    {
        if (g.Stops.Count == 0) return default;
        double t;
        if (g.Kind == RasterGradientKind.Radial)
        {
            double dx = x - g.Start.X, dy = y - g.Start.Y;
            double r0 = Math.Max(0, g.R0), r1 = Math.Max(1, g.R1);
            t = (Math.Sqrt(dx * dx + dy * dy) - r0) / (r1 - r0);
        }
        else
        {
            double dx = g.End.X - g.Start.X, dy = g.End.Y - g.Start.Y;
            double len2 = dx * dx + dy * dy;
            t = len2 <= 1e-12 ? 0 : ((x - g.Start.X) * dx + (y - g.Start.Y) * dy) / len2;
        }
        int ext = g.Spread?.Extend ?? 0;
        if (ext == 1 || ext == 2)
        {
            double f = Math.Floor(t); t -= f;
            if (ext == 2 && ((int)f & 1) != 0) t = 1 - t;
            if (t < 0) t += 1;
        }
        else t = Math.Clamp(t, 0, 1);
        var stops = g.Stops;
        if (t <= stops[0].Position) return stops[0].Color;
        for (int i = 1; i < stops.Count; i++)
        {
            if (t > stops[i].Position) continue;
            var a = stops[i - 1]; var b = stops[i];
            double u = b.Position <= a.Position ? 0 : (t - a.Position) / (b.Position - a.Position);
            return new RasterColor(
                (byte)Math.Round(a.Color.R + (b.Color.R - a.Color.R) * u),
                (byte)Math.Round(a.Color.G + (b.Color.G - a.Color.G) * u),
                (byte)Math.Round(a.Color.B + (b.Color.B - a.Color.B) * u),
                (byte)Math.Round(a.Color.A + (b.Color.A - a.Color.A) * u));
        }
        return stops[^1].Color;
    }

    private static void Blend(byte[] px, int x, int y, int w, RasterColor c, double alpha)
    {
        if (alpha <= 0 || c.A == 0) return;
        int k = (y * w + x) * 4;
        if (k < 0 || k + 3 >= px.Length) return;
        // 快路径：源不透明且满覆盖（字形/图形内部像素的绝大多数）直接覆盖，
        // 与下方通用 Porter-Duff 公式（sa=1 → ws=1、wb=0）结果逐位一致。
        if (c.A == 255 && alpha >= 1.0)
        {
            px[k] = c.R; px[k + 1] = c.G; px[k + 2] = c.B; px[k + 3] = 255;
            return;
        }
        // Porter-Duff source-over，非预乘 RGBA8888。
        // 背景 alpha=0 时结果 alpha 必须等于源 alpha（半透明图元画在透明背景上），
        // 而不是旧实现那样强行把 dst alpha 推向 255。
        double sa = c.A / 255.0 * alpha;
        if (sa <= 0) return;
        double da = px[k + 3] / 255.0;
        if (da <= 0)
        {
            px[k] = c.R; px[k + 1] = c.G; px[k + 2] = c.B;
            px[k + 3] = (byte)Math.Clamp(Math.Round(sa * 255), 0, 255);
            return;
        }
        double combined = sa + da * (1 - sa);
        if (combined <= 0) return;
        double ws = sa / combined, wb = da * (1 - sa) / combined;
        px[k]     = (byte)Math.Clamp(Math.Round(px[k] * wb + c.R * ws), 0, 255);
        px[k + 1] = (byte)Math.Clamp(Math.Round(px[k + 1] * wb + c.G * ws), 0, 255);
        px[k + 2] = (byte)Math.Clamp(Math.Round(px[k + 2] * wb + c.B * ws), 0, 255);
        px[k + 3] = (byte)Math.Clamp(Math.Round(combined * 255), 0, 255);
    }

    /// <summary>
    /// 扫描线分桶边表（复用数组，避免每个字形/路径都 new 一批 List）。
    /// 语义与原 <c>EdgeTable</c> 完全一致：边按 [floor(YMin), ceil(YMax)] 落入行桶，行内遍历后按 y 半开区间过滤。
    /// </summary>
    private sealed class RowBuckets
    {
        public ScanEdge[] Edges = Array.Empty<ScanEdge>();
        public int EdgeCount;
        public int[] RowStart = Array.Empty<int>();  // 长度 rows+1：行 r 的边下标区间 [RowStart[r], RowStart[r+1])
        public int[] RowFill = Array.Empty<int>();
        public int[] RowEdges = Array.Empty<int>();

        public void Build(IReadOnlyList<IReadOnlyList<Pt>> contours, int yBase, int rows)
        {
            int need = 0;
            foreach (var poly in contours) need += poly.Count;
            if (Edges.Length < need) Edges = new ScanEdge[Math.Max(need, 32)];
            EdgeCount = 0;
            foreach (var poly in contours)
                for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                {
                    var a = poly[j]; var b = poly[i];
                    if (a.Y == b.Y) continue;
                    Edges[EdgeCount++] = new ScanEdge(a, b);
                }
            if (RowStart.Length < rows + 1) RowStart = new int[Math.Max(rows + 1, 32)];
            Array.Clear(RowStart, 0, rows + 1);
            // 第一遍：计数（RowStart[r+1] 暂存行 r 的条目数）
            for (int e = 0; e < EdgeCount; e++)
            {
                ref readonly var ed = ref Edges[e];
                int ys = (int)Math.Floor(ed.YMin) - yBase;
                int ye = (int)Math.Ceiling(ed.YMax) - yBase;
                if (ys < 0) ys = 0;
                if (ye >= rows) ye = rows - 1;
                if (ys > ye) continue;
                for (int r = ys; r <= ye; r++) RowStart[r + 1]++;
            }
            for (int r = 1; r <= rows; r++) RowStart[r] += RowStart[r - 1];
            int total = RowStart[rows];
            if (RowEdges.Length < total) RowEdges = new int[Math.Max(total, 32)];
            if (RowFill.Length < rows) RowFill = new int[Math.Max(rows, 32)];
            Array.Copy(RowStart, RowFill, rows);
            for (int e = 0; e < EdgeCount; e++)
            {
                ref readonly var ed = ref Edges[e];
                int ys = (int)Math.Floor(ed.YMin) - yBase;
                int ye = (int)Math.Ceiling(ed.YMax) - yBase;
                if (ys < 0) ys = 0;
                if (ye >= rows) ye = rows - 1;
                if (ys > ye) continue;
                for (int r = ys; r <= ye; r++) RowEdges[RowFill[r]++] = e;
            }
        }
    }

    /// <summary>光栅化线程本地复用缓冲（并行导出按线程隔离，无锁）。</summary>
    private sealed class RasterScratch
    {
        public readonly RowBuckets Contour = new();
        public readonly RowBuckets Clip = new();
        public double[] Coverage = Array.Empty<double>();
        // 当前子扫描线的交点（X 升序）+ 后缀 winding/奇偶标记
        public double[] X = Array.Empty<double>();
        public int[] Dir = Array.Empty<int>();
        public byte[] SuffOdd = Array.Empty<byte>();
        public int[] SuffWind = Array.Empty<int>();
        // 裁剪跨度（clip 的 OddSpans 结果）
        public double[] ClipSpans0 = Array.Empty<double>();
        public double[] ClipSpans1 = Array.Empty<double>();
        // 裁剪交点的独立缓冲（轮廓与裁剪不能共用同一组 X/Dir）
        public double[] ClipX = Array.Empty<double>();
        public int[] ClipDir = Array.Empty<int>();
        public byte[] ClipSuffOdd = Array.Empty<byte>();
        public int[] ClipSuffWind = Array.Empty<int>();
        public List<Pt> QuadPts = new(4);
        public List<List<Pt>> Quad = new();
        public RasterScratch() { Quad.Add(QuadPts); }
    }

    /// <summary>已展平并预建全页扫描线行桶的裁剪区，同一命令的所有填充/描边段共享。</summary>
    private sealed class ClipMask
    {
        public readonly List<List<Pt>> Contours;
        public readonly RowBuckets Buckets;
        public ClipMask(List<List<Pt>> contours, RasterScratch scratch, int height)
        {
            Contours = contours;
            // 借用线程本地 scratch.Clip 的行桶（同一时刻仅一个 RenderCore 调用使用），
            // 避免每条描边段重复 Build；FillPolygon 不再另行构建 clipB。
            Buckets = scratch.Clip;
            Buckets.Build(contours, 0, Math.Max(1, height));
        }
    }

    [ThreadStatic] private static RasterScratch? t_scratch;
    private static RasterScratch Scratch => t_scratch ??= new RasterScratch();

    private static void EnsureCrossingBuffers(RasterScratch sc, int n)
    {
        if (sc.X.Length < n)
        {
            int cap = Math.Max(n, 16);
            sc.X = new double[cap]; sc.Dir = new int[cap];
            sc.SuffOdd = new byte[cap]; sc.SuffWind = new int[cap];
        }
    }

    /// <summary>收集行 [start,end) 的边在当前 y 的交点写入 sc.X/sc.Dir，按 X 升序（插入排序），并填充后缀统计。</summary>
    private static int CollectCrossings(RasterScratch sc, RowBuckets buckets, int start, int end, double y)
    {
        int n = 0;
        for (int k = start; k < end; k++)
        {
            ref readonly var e = ref buckets.Edges[buckets.RowEdges[k]];
            if (y < e.YMin || y >= e.YMax) continue;
            EnsureCrossingBuffers(sc, n + 1);
            double x = e.XAt(y);
            int d = e.Dir;
            // 插入排序（行内交点通常很少：字形轮廓 2~8 个）
            int pos = n;
            while (pos > 0 && sc.X[pos - 1] > x)
            {
                sc.X[pos] = sc.X[pos - 1]; sc.Dir[pos] = sc.Dir[pos - 1]; pos--;
            }
            sc.X[pos] = x; sc.Dir[pos] = d; n++;
        }
        byte odd = 0; int wind = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            odd ^= 1; wind += sc.Dir[i];
            sc.SuffOdd[i] = odd; sc.SuffWind[i] = wind;
        }
        return n;
    }

    private static void EnsureClipBuffers(RasterScratch sc, int n)
    {
        if (sc.ClipX.Length >= n) return;
        int cap = Math.Max(n, 16);
        sc.ClipX = new double[cap]; sc.ClipDir = new int[cap];
        sc.ClipSuffOdd = new byte[cap]; sc.ClipSuffWind = new int[cap];
    }

    /// <summary>收集裁剪边在当前 y 的交点并生成 OddSpans（等价于原 CrossingRow.OddSpans）。</summary>
    private static int CollectClipSpans(RasterScratch sc, RowBuckets buckets, int start, int end, double y, bool evenOdd)
    {
        int n = 0;
        for (int k = start; k < end; k++)
        {
            ref readonly var e = ref buckets.Edges[buckets.RowEdges[k]];
            if (y < e.YMin || y >= e.YMax) continue;
            EnsureClipBuffers(sc, n + 1);
            double x = e.XAt(y); int d = e.Dir; int pos = n;
            while (pos > 0 && sc.ClipX[pos - 1] > x)
            {
                sc.ClipX[pos] = sc.ClipX[pos - 1]; sc.ClipDir[pos] = sc.ClipDir[pos - 1]; pos--;
            }
            sc.ClipX[pos] = x; sc.ClipDir[pos] = d; n++;
        }
        if (n < 2) return 0;
        byte odd = 0; int wind = 0;
        for (int i = n - 1; i >= 0; i--)
        {
            odd ^= 1; wind += sc.ClipDir[i];
            sc.ClipSuffOdd[i] = odd; sc.ClipSuffWind[i] = wind;
        }
        if (sc.ClipSpans0.Length < n) { sc.ClipSpans0 = new double[Math.Max(n, 16)]; sc.ClipSpans1 = new double[Math.Max(n, 16)]; }
        int cnt = 0;
        for (int i = 0; i + 1 < n; i++)
        {
            bool inside = evenOdd ? sc.ClipSuffOdd[i + 1] != 0 : sc.ClipSuffWind[i + 1] != 0;
            if (inside && sc.ClipX[i + 1] > sc.ClipX[i])
            { sc.ClipSpans0[cnt] = sc.ClipX[i]; sc.ClipSpans1[cnt] = sc.ClipX[i + 1]; cnt++; }
        }
        return cnt;
    }

    private static void AccumulateSpan(RasterScratch sc, double a, double b, int x0, int x1, int sub)
    {
        int sx0 = Math.Max(x0, (int)Math.Floor(a));
        int sx1 = Math.Min(x1, (int)Math.Floor(b - 1e-12));
        for (int px = sx0; px <= sx1; px++)
        {
            double l = Math.Max(a, px), r = Math.Min(b, px + 1);
            if (r > l) sc.Coverage[px] += (r - l) / sub;
        }
    }

    /// <summary>把一段 RGBA 字节区间整体写为同一颜色（Span&lt;uint&gt;.Fill 走向量化写）。</summary>
    private static void FillSolidSpan(byte[] dst, int start, int length, RasterColor c)
    {
        if (length <= 0) return;
        if (BitConverter.IsLittleEndian)
        {
            uint pattern = (uint)(c.R | (c.G << 8) | (c.B << 16) | (c.A << 24));
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(dst.AsSpan(start, length)).Fill(pattern);
            return;
        }
        for (int i = start; i + 3 < start + length; i += 4)
        {
            dst[i] = c.R; dst[i + 1] = c.G; dst[i + 2] = c.B; dst[i + 3] = c.A;
        }
    }

    /// <summary>
    /// 判定轮廓是否为轴对齐矩形（4~5 个顶点，覆盖四角；允许非整数像素边界）。
    /// 该情形下超采样覆盖率可按行/列分离精确计算，与通用扫描线路径逐像素等价。
    /// </summary>
    private static bool TryGetAxisAlignedRect(IReadOnlyList<IReadOnlyList<Pt>> contours,
        out double x0, out double y0, out double x1, out double y1)
    {
        x0 = y0 = x1 = y1 = 0;
        if (contours.Count != 1) return false;
        var poly = contours[0];
        if (poly.Count < 4 || poly.Count > 5) return false;
        double minX = double.MaxValue, minY = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            if (p.X < minX) minX = p.X;
            if (p.X > maxX) maxX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.Y > maxY) maxY = p.Y;
        }
        if (!(maxX > minX) || !(maxY > minY)) return false;
        const double eps = 1e-9;
        bool tl = false, tr = false, bl = false, br = false;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            bool left = Math.Abs(p.X - minX) <= eps, right = Math.Abs(p.X - maxX) <= eps;
            bool top = Math.Abs(p.Y - minY) <= eps, bottom = Math.Abs(p.Y - maxY) <= eps;
            if (!(left || right) || !(top || bottom)) return false;
            if (left && top) tl = true;
            else if (right && top) tr = true;
            else if (left && bottom) bl = true;
            else if (right && bottom) br = true;
            else return false;
        }
        if (!(tl && tr && bl && br)) return false;
        x0 = minX; y0 = minY; x1 = maxX; y1 = maxY;
        return true;
    }

    /// <summary>
    /// 轴对齐矩形（可带矩形裁剪）的解析填充：覆盖率 = 横向交叠长度 × 纵向子采样命中数/4，
    /// 与 4× 超采样扫描线逐像素相等（含边界像素），但省去逐行交点排序与覆盖率数组。
    /// </summary>
    private static void FillAxisAlignedRect(byte[] dst, double x0, double y0, double x1, double y1,
        RasterColor c, int w, int h)
    {
        double cx0 = Math.Max(0.0, x0), cy0 = Math.Max(0.0, y0);
        double cx1 = Math.Min(w, x1), cy1 = Math.Min(h, y1);
        if (!(cx1 > cx0) || !(cy1 > cy0)) return;
        int iy0 = Math.Max(0, (int)Math.Floor(cy0));
        int iy1 = Math.Min(h - 1, (int)Math.Ceiling(cy1) - 1);
        // 与 AccumulateSpan 的像素范围一致：px ∈ [floor(a), floor(b - 1e-12)]
        int ix0 = Math.Max(0, (int)Math.Floor(cx0));
        int ix1 = Math.Min(w - 1, (int)Math.Floor(cx1 - 1e-12));
        if (iy1 < iy0 || ix1 < ix0) return;
        for (int py = iy0; py <= iy1; py++)
        {
            int cnt = 0;
            for (int sy = 0; sy < Sub; sy++)
            {
                double y = py + (sy + 0.5) / Sub;
                if (y >= cy0 && y < cy1) cnt++;
            }
            if (cnt == 0) continue;
            int rowBase = py * w * 4;
            int spanStart = -1, spanEnd = -1;
            for (int px = ix0; px <= ix1; px++)
            {
                double l = Math.Max(cx0, px), r = Math.Min(cx1, px + 1);
                if (r <= l) continue;
                double fx = r - l;
                if (fx >= 1.0 && cnt == Sub && c.A == 255)
                {
                    if (spanStart < 0) spanStart = px;
                    spanEnd = px;
                    continue;
                }
                double unit = fx / Sub;
                double alpha = 0;
                for (int s = 0; s < cnt; s++) alpha += unit;
                if (alpha <= 1e-9) continue; // 与通用路径一致：极薄交叠不落墨
                Blend(dst, px, py, w, c, alpha);
            }
            if (spanStart >= 0)
                FillSolidSpan(dst, rowBase + spanStart * 4, (spanEnd - spanStart + 1) * 4, c);
        }
    }

    private static void FillPolygon(byte[] dst, IReadOnlyList<IReadOnlyList<Pt>> contours,
        RasterPaint paint, bool evenOdd, ClipMask? clipMask, int w, int h,
        bool clipEvenOdd = false)
    {
        var clip = clipMask?.Contours;
        var (x0, y0, x1, y1) = Bounds(contours);
        x0 = Math.Max(0, x0 - 1); y0 = Math.Max(0, y0 - 1);
        x1 = Math.Min(w - 1, x1 + 1); y1 = Math.Min(h - 1, y1 + 1);
        if (y0 > y1 || x0 > x1) return;

        // 轴对齐矩形（可带矩形裁剪）解析填充：整页底色块/大面积纯色块占填充耗时主要部分，
        // 仅对「宽高均 ≥ 0.5px」的矩形启用；其余走通用扫描线。
        if (Environment.GetEnvironmentVariable("NETOFD_NO_RECTFAST") != "1" && paint.Gradient is null
            && TryGetAxisAlignedRect(contours, out double rx0, out double ry0, out double rx1, out double ry1)
            && (rx1 - rx0) >= 0.5 && (ry1 - ry0) >= 0.5)
        {
            double fx0 = rx0, fy0 = ry0, fx1 = rx1, fy1 = ry1;
            bool usable = true;
            if (clip is not null)
            {
                if (TryGetAxisAlignedRect(clip, out double cx0, out double cy0, out double cx1, out double cy1))
                {
                    fx0 = Math.Max(fx0, cx0); fy0 = Math.Max(fy0, cy0);
                    fx1 = Math.Min(fx1, cx1); fy1 = Math.Min(fy1, cy1);
                }
                else usable = false;
            }
            if (usable)
            {
                FillAxisAlignedRect(dst, fx0, fy0, fx1, fy1, paint.Color, w, h);
                return;
            }
        }

        int sub = CanUseSingleSample(contours, paint, evenOdd, clip) ? 1 : Sub;
        var sc = Scratch;
        int rows = y1 - y0 + 1;
        var contour = sc.Contour;
        contour.Build(contours, y0, rows);
        RowBuckets? clipB = clipMask?.Buckets;
        var grad = paint.Gradient;
        if (sc.Coverage.Length < w) sc.Coverage = new double[w];
        var coverage = sc.Coverage;
        for (int r = 0; r < rows; r++)
        {
            int py = y0 + r;
            int cStart = contour.RowStart[r], cEnd = contour.RowStart[r + 1];
            // clipMask 行桶按 yBase=0 构建，故行索引为全局 py
            int kStart = clipB is null ? 0 : clipB.RowStart[py], kEnd = clipB is null ? 0 : clipB.RowStart[py + 1];
            Array.Clear(coverage, x0, x1 - x0 + 1);
            bool anyEdge = false;
            for (int sy = 0; sy < sub; sy++)
            {
                double y = py + (sy + 0.5) / sub;
                int clipSpans = clipB is not null && kStart < kEnd
                    ? CollectClipSpans(sc, clipB, kStart, kEnd, y, clipEvenOdd) : 0;
                int n = cStart < cEnd ? CollectCrossings(sc, contour, cStart, cEnd, y) : 0;
                if (n < 2) continue;
                anyEdge = true;
                int ci = 0;
                for (int i = 0; i + 1 < n; i++)
                {
                    if (!(evenOdd ? sc.SuffOdd[i + 1] != 0 : sc.SuffWind[i + 1] != 0)) continue;
                    double a = sc.X[i], b = sc.X[i + 1];
                    if (b <= a) continue;
                    if (clipB is null)
                    {
                        AccumulateSpan(sc, a, b, x0, x1, sub);
                        continue;
                    }
                    if (clipSpans == 0) continue;
                    while (ci < clipSpans && sc.ClipSpans1[ci] <= a) ci++;
                    for (int k = ci; k < clipSpans && sc.ClipSpans0[k] < b; k++)
                    {
                        double s = Math.Max(a, sc.ClipSpans0[k]), e = Math.Min(b, sc.ClipSpans1[k]);
                        if (e > s) AccumulateSpan(sc, s, e, x0, x1, sub);
                    }
                }
            }
            if (!anyEdge) continue;
            for (int px = x0; px <= x1; px++)
            {
                double alpha = coverage[px];
                if (alpha <= 1e-9) continue;
                var c = grad is null ? paint.Color : GradientColor(grad, px + 0.5, py + 0.5);
                Blend(dst, px, py, w, c, alpha);
            }
        }
    }
    private static void DrawStroke(byte[] dst, IReadOnlyList<IReadOnlyList<Pt>> contours,
        RasterCommand cmd, RasterMatrix m, ClipMask? clipMask, int w, int h)
    {
        double half = Math.Max(0.05, cmd.Stroke!.Width * Math.Max(m.A, m.D) / 2.0);
        var sc = Scratch;
        var pts = sc.QuadPts;
        var quad = sc.Quad;
        foreach (var poly in contours)
        for (int i = 1; i < poly.Count; i++)
        {
            var a = poly[i - 1]; var b = poly[i];
            double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) continue;
            double nx = -dy / len * half, ny = dx / len * half;
            // 复用线程本地四点容器，避免每段 new Pt[][]（描边占栅格耗时约 25%）
            pts.Clear();
            pts.Add(new Pt(a.X + nx, a.Y + ny)); pts.Add(new Pt(b.X + nx, b.Y + ny));
            pts.Add(new Pt(b.X - nx, b.Y - ny)); pts.Add(new Pt(a.X - nx, a.Y - ny));
            FillPolygon(dst, quad, cmd.Stroke.Paint ?? cmd.Paint, cmd.EvenOdd, clipMask, w, h, cmd.ClipEvenOdd);
        }
    }

    private static void DrawImage(byte[] dst, RasterBitmap img, RasterMatrix m,
        IReadOnlyList<IReadOnlyList<Pt>>? clip, bool interpolate, int w, int h, bool clipEvenOdd = false)
    {
        var o = m.Transform(new RasterPoint(0, 0));
        var ux = m.Transform(new RasterPoint(1, 0));
        var uy = m.Transform(new RasterPoint(0, 1));
        double ax = ux.X - o.X, ay = ux.Y - o.Y, bx = uy.X - o.X, by = uy.Y - o.Y;
        double det = ax * by - ay * bx;
        if (Math.Abs(det) < 1e-12) return;
        var corners = new[] { o, m.Transform(new RasterPoint(img.Width, 0)),
            m.Transform(new RasterPoint(img.Width, img.Height)), m.Transform(new RasterPoint(0, img.Height)) };
        var box = Bounds(new[] { System.Linq.Enumerable.Select(corners, p => new Pt(p.X, p.Y)).ToList() });
        int x0 = Math.Max(0, box.X0 - 1), y0 = Math.Max(0, box.Y0 - 1);
        int x1 = Math.Min(w - 1, box.X1 + 1), y1 = Math.Min(h - 1, box.Y1 + 1);
        if (y0 > y1 || x0 > x1) return;
        var pix = img.Pixels; int iw = img.Width, ih = img.Height;
        var sc = Scratch;
        static double L(double p, double q, double t) => p + (q - p) * t;
        for (int py = y0; py <= y1; py++)
        {
            // 裁剪交集：逐行构建与 InPolygon(clip, px, py, false) 等价的交点表（x 升序 + 后缀 winding），
            // 像素沿 x 递增用单调游标判定，把每像素 O(裁剪边数) 降为摊还 O(1)。
            int clipN = 0;
            if (clip is not null)
            {
                foreach (var poly in clip)
                    for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                    {
                        var ca = poly[j]; var cb = poly[i];
                        if ((cb.Y > py) != (ca.Y > py))
                        {
                            double xc = ca.X + (py - ca.Y) * (cb.X - ca.X) / (cb.Y - ca.Y);
                            int dir = cb.Y > ca.Y ? 1 : -1;
                            EnsureClipBuffers(sc, clipN + 1);
                            int pos = clipN;
                            while (pos > 0 && sc.ClipX[pos - 1] > xc)
                            {
                                sc.ClipX[pos] = sc.ClipX[pos - 1]; sc.ClipDir[pos] = sc.ClipDir[pos - 1]; pos--;
                            }
                            sc.ClipX[pos] = xc; sc.ClipDir[pos] = dir; clipN++;
                        }
                    }
                if (clipN == 0) { continue; }
                if (clipEvenOdd)
                {
                    byte odd = 0;
                    for (int i = clipN - 1; i >= 0; i--) { odd ^= 1; sc.ClipSuffOdd[i] = odd; }
                }
                else
                {
                    int wind = 0;
                    for (int i = clipN - 1; i >= 0; i--) { wind += sc.ClipDir[i]; sc.ClipSuffWind[i] = wind; }
                }
            }
            int ci = 0;
            for (int px = x0; px <= x1; px++)
            {
                double dx = px - o.X, dy = py - o.Y;
                double sx = (dx * by - dy * bx) / det, sy = (dy * ax - dx * ay) / det;
                if (sx < 0 || sy < 0 || sx >= iw || sy >= ih) continue;
                if (clip is not null)
                {
                    while (ci < clipN && sc.ClipX[ci] <= px) ci++;
                    if (ci >= clipN) continue;
                    if (clipEvenOdd ? sc.ClipSuffOdd[ci] == 0 : sc.ClipSuffWind[ci] == 0) continue;
                }
                RasterColor c;
                if (interpolate)
                {
                    int ix0 = (int)Math.Floor(sx), iy0 = (int)Math.Floor(sy);
                    int ix1 = Math.Min(ix0 + 1, iw - 1), iy1 = Math.Min(iy0 + 1, ih - 1);
                    double fx = sx - ix0, fy = sy - iy0;
                    int ka = (iy0 * iw + ix0) * 4, kb = (iy0 * iw + ix1) * 4;
                    int kc = (iy1 * iw + ix0) * 4, kd = (iy1 * iw + ix1) * 4;
                    c = new RasterColor(
                        (byte)Math.Round(L(L(pix[ka], pix[kb], fx), L(pix[kc], pix[kd], fx), fy)),
                        (byte)Math.Round(L(L(pix[ka + 1], pix[kb + 1], fx), L(pix[kc + 1], pix[kd + 1], fx), fy)),
                        (byte)Math.Round(L(L(pix[ka + 2], pix[kb + 2], fx), L(pix[kc + 2], pix[kd + 2], fx), fy)),
                        (byte)Math.Round(L(L(pix[ka + 3], pix[kb + 3], fx), L(pix[kc + 3], pix[kd + 3], fx), fy)));
                }
                else
                {
                    int k = ((int)sy * iw + (int)sx) * 4;
                    c = new RasterColor(pix[k], pix[k + 1], pix[k + 2], pix[k + 3]);
                }
                Blend(dst, px, py, w, c, 1);
            }
        }
    }

    private static RasterColor Nearest(RasterBitmap img, double x, double y)
    {
        int ix = Math.Clamp((int)x, 0, img.Width - 1), iy = Math.Clamp((int)y, 0, img.Height - 1);
        int k = (iy * img.Width + ix) * 4;
        return new RasterColor(img.Pixels[k], img.Pixels[k + 1], img.Pixels[k + 2], img.Pixels[k + 3]);
    }
    private static RasterColor Bilinear(RasterBitmap img, double x, double y)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        int x1 = Math.Min(x0 + 1, img.Width - 1), y1 = Math.Min(y0 + 1, img.Height - 1);
        double fx = x - x0, fy = y - y0;
        var a = Nearest(img, x0, y0); var b = Nearest(img, x1, y0);
        var c = Nearest(img, x0, y1); var d = Nearest(img, x1, y1);
        static double L(double p, double q, double t) => p + (q - p) * t;
        return new RasterColor(
            (byte)Math.Round(L(L(a.R, b.R, fx), L(c.R, d.R, fx), fy)),
            (byte)Math.Round(L(L(a.G, b.G, fx), L(c.G, d.G, fx), fy)),
            (byte)Math.Round(L(L(a.B, b.B, fx), L(c.B, d.B, fx), fy)),
            (byte)Math.Round(L(L(a.A, b.A, fx), L(c.A, d.A, fx), fy)));
    }

    private static void DrawMesh(byte[] dst, RasterMesh mesh, RasterMatrix pageMatrix, int w, int h)
    {
        double maxX = 0, maxY = 0;
        foreach (var t in mesh.Triangles)
        {
            maxX = Math.Max(maxX, Math.Max(t.A.Position.X, Math.Max(t.B.Position.X, t.C.Position.X)));
            maxY = Math.Max(maxY, Math.Max(t.A.Position.Y, Math.Max(t.B.Position.Y, t.C.Position.Y)));
        }
        int mw = Math.Max(1, (int)Math.Ceiling(maxX)), mh = Math.Max(1, (int)Math.Ceiling(maxY));
        var raster = MeshRasterizer.Rasterize(mesh, mw, mh);
        // MeshRasterizer 输出 BGRA8888，转为 RGBA8888 后作为普通图像绘制。
        var rgba = new byte[raster.Pixels.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = raster.Pixels[i + 2]; rgba[i + 1] = raster.Pixels[i + 1];
            rgba[i + 2] = raster.Pixels[i]; rgba[i + 3] = raster.Pixels[i + 3];
        }
        var pix = new RasterBitmap(raster.Width, raster.Height, rgba);
        // 网格坐标已是页面毫米；转到像素：按页 scale 放大到覆盖整个目标区域。
        var scale = RasterMatrix.Scale(pageMatrix.A, pageMatrix.D);
        DrawImage(dst, pix, scale, null, false, w, h);
    }
}

internal sealed class ManagedRasterScene : IRasterScene
{
    private readonly RasterPage _page;
    private readonly RasterColorSpace _colorSpace;
    internal ManagedRasterScene(RasterPage page, RasterColorSpace colorSpace)
    { _page = page; _colorSpace = colorSpace; }
    public RasterBitmap Render() => new ManagedRasterBackend(_colorSpace).Render(_page)!;
}
