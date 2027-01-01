using NetOfd.Converter.ManagedSkia;
using System.Collections.Generic;
using System.Globalization;

namespace NetOfd.Converter;

/// <summary>
/// 解析 OFD 路径紧凑数据（AbbreviatedData）为 SkiaSharp 的 <see cref="SKPath"/>。
/// <para>
/// 同时兼容两种指令风格（按参数个数消歧）：
/// <list type="bullet">
///   <item>OFD 标准 / Java ofdrw 风格：<c>S</c> 起点、<c>M</c> 移动、<c>L</c> 线、<c>Q</c> 二次、<c>B</c> 三次、<c>A</c> 弧、<c>C</c> 闭合、<c>CM</c> 自定义（忽略）。</item>
///   <item>本移植版 NetOfd.Layout.DrawContext 风格（SVG 风）：<c>M/L/Q/C/Z</c>，其中 <c>C</c> 为三次贝塞尔（6 参数）、<c>Z</c> 为闭合。</item>
/// </list>
/// 圆弧（<c>A</c>）已按 SVG/OFD 椭圆弧语义实现：将椭圆弧转换为若干段三次贝塞尔近似
/// （每段 ≤ 90°，<c>(4/3)·tan(δ/4)</c> 控制点系数），与 NetOfd.Layout 写入侧的
/// PathBuilder.Arc（产出 <c>A rx ry angle largeArc sweep x y</c>）形成 round-trip。
/// 对应 Java: org.ofdrw.converter.AWTMaker.buildPath + org.ofdrw.core.graph.pathObj.AbbreviatedData.parse
/// </para>
/// </summary>
public static class OfdPathParser
{
    /// <summary>路径构造接收器：SKPath 与后端无关 RasterSegment 共用同一套解析语义。</summary>
    internal interface IPathSink
    {
        void MoveTo(double x, double y);
        void LineTo(double x, double y);
        void QuadTo(double cx, double cy, double x, double y);
        void CubicTo(double c1x, double c1y, double c2x, double c2y, double x, double y);
        void Close();
    }

    internal sealed class SkPathSink(SKPath path) : IPathSink
    {
        public void MoveTo(double x, double y) => path.MoveTo((float)x, (float)y);
        public void LineTo(double x, double y) => path.LineTo((float)x, (float)y);
        public void QuadTo(double cx, double cy, double x, double y) => path.QuadTo((float)cx, (float)cy, (float)x, (float)y);
        public void CubicTo(double c1x, double c1y, double c2x, double c2y, double x, double y) => path.CubicTo((float)c1x, (float)c1y, (float)c2x, (float)c2y, (float)x, (float)y);
        public void Close() => path.Close();
    }

    public static SKPath Parse(string? abbreviatedData)
    {
        var path = new SKPath();
        ParseInto(abbreviatedData, new SkPathSink(path));
        return path;
    }

    /// <summary>解析为后端无关路径段（K1 逐图形编译用）。</summary>
    public static IReadOnlyList<NetOfd.Core.Rendering.RasterSegment> ParseSegments(string? abbreviatedData)
    {
        var sink = new RasterSegmentsSink();
        ParseInto(abbreviatedData, sink);
        return sink.Segments;
    }

    private sealed class RasterSegmentsSink : IPathSink
    {
        internal readonly List<NetOfd.Core.Rendering.RasterSegment> Segments = new();
        public void MoveTo(double x, double y) => Segments.Add(new(NetOfd.Core.Rendering.RasterVerb.Move, new(x, y)));
        public void LineTo(double x, double y) => Segments.Add(new(NetOfd.Core.Rendering.RasterVerb.Line, new(x, y)));
        public void QuadTo(double cx = 0, double cy = 0, double x = 0, double y = 0)
            => Segments.Add(new(NetOfd.Core.Rendering.RasterVerb.Quad, new(x, y), new(cx, cy)));
        public void CubicTo(double c1x, double c1y, double c2x, double c2y, double x, double y)
            => Segments.Add(new(NetOfd.Core.Rendering.RasterVerb.Cubic, new(x, y), new(c1x, c1y), new(c2x, c2y)));
        public void Close() => Segments.Add(new(NetOfd.Core.Rendering.RasterVerb.Close, default));
    }

    private static void ParseInto(string? abbreviatedData, IPathSink path)
    {
        if (string.IsNullOrWhiteSpace(abbreviatedData))
            return;
        // 直接在原始字符串上按分隔符扫描 token（不 Split 出 string[]、不产生每 token 的子串），
        // 数字用 ReadOnlySpan<char> 重载解析：路径热路径的托管分配从 O(token 数) 降到 O(命令数)。
        ReadOnlySpan<char> s = abbreviatedData.AsSpan();
        double cx = 0, cy = 0;          // 当前点
        string? pendingCmd = null;
        var values = new List<double>(8);

        void Flush()
        {
            if (pendingCmd is null) return;
            Emit(path, pendingCmd, values, ref cx, ref cy);
            values.Clear();
            pendingCmd = null;
        }

        int pos = 0;
        while (pos < s.Length)
        {
            while (pos < s.Length && IsSeparator(s[pos])) pos++;
            if (pos >= s.Length) break;
            int start = pos;
            while (pos < s.Length && !IsSeparator(s[pos])) pos++;
            var tok = s.Slice(start, pos - start);
            if (IsCommand(tok))
            {
                Flush();
                pendingCmd = tok.ToString();
            }
            else
            {
                values.Add(double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0);
            }
        }
        Flush();
    }

    private static bool IsSeparator(char c) => c == ' ' || c == '\t' || c == '\r' || c == '\n';

    private static bool IsCommand(ReadOnlySpan<char> tok)
    {
        // 单/双字母命令，全部大写或小写
        if (tok.Length == 1)
        {
            switch (tok[0])
            {
                case 'S': case 'M': case 'L': case 'Q': case 'B': case 'C': case 'A': case 'Z':
                case 's': case 'm': case 'l': case 'q': case 'b': case 'c': case 'a': case 'z':
                    return true;
                default:
                    return false;
            }
        }
        return tok.Length == 2 && (tok[0] == 'C' || tok[0] == 'c') && (tok[1] == 'M' || tok[1] == 'm');
    }

    private static void Emit(IPathSink path, string cmd, List<double> v, ref double cx, ref double cy)
    {
        bool rel = char.IsLower(cmd[0]);
        string op = cmd.ToUpperInvariant();

        // 处理 C 的歧义：6 参数 -> 三次贝塞尔（DrawContext 风格）；0 参数 -> 闭合（OFD 标准风格）
        if (op == "C")
        {
            if (v.Count >= 6) Cubic(path, v, rel, ref cx, ref cy);
            else path.Close();
            return;
        }
        if (op == "CM") return; // 自定义扩展，忽略

        switch (op)
        {
            case "S":
            case "M":
                {
                    double x = v.Count >= 1 ? v[0] : 0;
                    double y = v.Count >= 2 ? v[1] : 0;
                    if (rel) { x += cx; y += cy; }
                    cx = x; cy = y;
                    path.MoveTo((float)x, (float)y);
                    break;
                }
            case "L":
                {
                    double x = v.Count >= 1 ? v[0] : 0;
                    double y = v.Count >= 2 ? v[1] : 0;
                    if (rel) { x += cx; y += cy; }
                    cx = x; cy = y;
                    path.LineTo((float)x, (float)y);
                    break;
                }
            case "Q":
                {
                    if (v.Count < 4) break;
                    double c1x = v[0], c1y = v[1], tx = v[2], ty = v[3];
                    if (rel) { c1x += cx; c1y += cy; tx += cx; ty += cy; }
                    cx = tx; cy = ty;
                    path.QuadTo((float)c1x, (float)c1y, (float)tx, (float)ty);
                    break;
                }
            case "B": // OFD 标准三次贝塞尔：控制点1、控制点2、目标点
                Cubic(path, v, rel, ref cx, ref cy);
                break;
            case "A": // 椭圆弧：rx ry x轴旋转 large-arc-flag sweep-flag x y
                {
                    if (v.Count < 7) break;
                    double rx = v[0], ry = v[1];
                    double xAxisRot = v[2];
                    bool largeArc = v[3] != 0;
                    bool sweep = v[4] != 0;
                    double x = v[5], y = v[6];
                    if (rel) { x += cx; y += cy; }
                    AppendArc(path, cx, cy, rx, ry, xAxisRot, largeArc, sweep, x, y, ref cx, ref cy);
                    break;
                }
            case "Z":
                path.Close();
                break;
        }
    }

    private static void Cubic(IPathSink path, List<double> v, bool rel, ref double cx, ref double cy)
    {
        if (v.Count < 6) return;
        double c1x = v[0], c1y = v[1], c2x = v[2], c2y = v[3], tx = v[4], ty = v[5];
        if (rel)
        {
            c1x += cx; c1y += cy; c2x += cx; c2y += cy; tx += cx; ty += cy;
        }
        cx = tx; cy = ty;
        path.CubicTo((float)c1x, (float)c1y, (float)c2x, (float)c2y, (float)tx, (float)ty);
    }

    /// <summary>
    /// 将椭圆弧（起点 (x0,y0) → 终点 (x,y)）转换为若干段三次贝塞尔曲线并追加到 SKPath。
    /// 采用 SVG 端点→中心参数化 + 贝塞尔近似（每段 ≤ 90°），
    /// 与 OFD/Java ofdrw 的 <c>A rx ry x-axis-rotation large-arc-flag sweep-flag x y</c> 完全一致。
    /// </summary>
    private static void AppendArc(IPathSink path, double x0, double y0, double rx, double ry,
        double xAxisRotDeg, bool largeArc, bool sweep, double x, double y, ref double cx, ref double cy)
    {
        // 复用与原生 PDF 链路共享的端点弧→贝塞尔转换器（避免两套算法漂移）
        var segments = OfdArcConverter.ToCubicSegments(x0, y0, rx, ry, xAxisRotDeg, largeArc, sweep, x, y);
        foreach (var s in segments)
        {
            if (s.IsLine) path.LineTo((float)s.X3, (float)s.Y3);
            else path.CubicTo((float)s.X1, (float)s.Y1, (float)s.X2, (float)s.Y2, (float)s.X3, (float)s.Y3);
        }
        cx = x; cy = y;
    }
}
