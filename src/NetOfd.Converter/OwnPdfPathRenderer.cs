using System.Globalization;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Reader;
using NetOfd.PdfWriter;

namespace NetOfd.Converter;

/// <summary>
/// OFD 路径 AbbreviatedData → 自研 PDF 路径指令。
/// <para>支持 M/L/Q/B(C)/A/Z 及相对坐标小写形式，二次贝塞尔升阶为三次。</para>
/// </summary>
internal static class OwnPdfPathRenderer
{
    public static void Draw(NativePdfCanvas canvas, CTPath path, ResourceManage resMgt,
        ConverterOptions opts, double alpha, CT_DrawParam? dp)
    {
        string? abbr = path.AbbreviatedData;
        if (string.IsNullOrWhiteSpace(abbr)) return;

        var c = canvas.Content;
        c.Save();
        try
        {
            bool fill = path.Fill;
            bool stroke = path.Stroke;
            bool evenOdd = string.Equals(path.Rule, "EvenOdd", StringComparison.OrdinalIgnoreCase);
            var fillColor = (CT_Color?)(path.FillColor ?? dp?.FillColor);
            var fc = OwnPdfColorUtil.ToRgb(fillColor, resMgt);
            var sc = OwnPdfColorUtil.ToRgb((CT_Color?)(path.StrokeColor ?? dp?.StrokeColor ?? path.FillColor), resMgt);
            // 图元显式属性优先，未设置时回退 DrawParam 继承链（就近原则）
            double lineWidth = path.RawLineWidth ?? dp?.RawLineWidth ?? 0.353;
            string? cap = path.Cap ?? dp?.RawCap?.ToString();
            string? join = path.Join ?? dp?.RawJoin?.ToString();
            var dash = path.DashPattern ?? dp?.DashPattern;
            double dashOffset = path.DashOffset ?? dp?.DashOffset ?? 0;

            // 描边样式：颜色/线宽/线帽/线连接/斜接限制/虚线，显式复位实线避免继承上一图元。
            // StrokeColor 必须在纯描边路径上也设置：此前只在 fill&&stroke 分支设色，
            // 导致 Fill="false" 的纯描边路径继承 PDF 默认黑色（999.ofd 棕色表格线全变黑）。
            if (stroke)
            {
                c.SetStrokeColor(sc.r, sc.g, sc.b);
                c.SetLineWidth(lineWidth * canvas.PPM); // OFD mm → PDF pt
                c.SetLineCap(MapCap(cap)).SetLineJoin(MapJoin(join)).SetMiterLimit(DefaultMiterLimit);
                if (dash is { Count: > 0 } d && d.ToDoubleArray() is { Length: > 0 } arr && arr.Any(v => v > 0))
                    c.SetLineDashPattern(arr.Select(v => v * canvas.PPM).ToArray(), dashOffset * canvas.PPM);
                else c.SetLineDashPattern(Array.Empty<double>(), 0);
            }

            // 底纹：P1-P5 图案 PatternShd/Pattern 优先（Tiling Pattern），
            // 其次 P2 渐变 AxialShd/RadialShd（Shading Pattern）；都无则保持纯色 rg。
            string? pattern = OwnPdfTilingPattern.TryCreatePattern(canvas, fillColor, resMgt)
                ?? OwnPdfGouraud.TryCreatePattern(canvas, fillColor, resMgt)
                ?? OwnPdfShading.TryCreatePattern(canvas, fillColor, resMgt);

            EmitPath(canvas, abbr!);
            if (fill && stroke)
            {
                if (pattern is not null) c.SetPatternFillColor(pattern);
                else c.SetFillColor(fc.r, fc.g, fc.b);
                if (evenOdd) c.FillAndStrokeEvenOdd();
                else c.FillAndStroke();
            }
            else if (fill)
            {
                if (pattern is not null) c.SetPatternFillColor(pattern);
                else c.SetFillColor(fc.r, fc.g, fc.b);
                if (evenOdd) c.FillEvenOdd();
                else c.Fill();
            }
            else if (stroke) c.Stroke();
        }
        finally { c.Restore(); }
    }

    private const double DefaultMiterLimit = 10.0;

    // PDF 线帽：0=Butt, 1=Round, 2=Projecting square
    private static int MapCap(string? cap) => cap?.ToLowerInvariant() switch
    {
        "round" => 1,
        "square" => 2,
        _ => 0,
    };

    // PDF 线连接：0=Miter, 1=Round, 2=Bevel
    private static int MapJoin(string? join) => join?.ToLowerInvariant() switch
    {
        "round" => 1,
        "bevel" => 2,
        _ => 0,
    };

    internal static void EmitPath(NativePdfCanvas canvas, string data)
    {
        var c = canvas.Content;
        var tokens = data.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        string? pending = null;
        var vals = new List<double>();
        double cx = 0, cy = 0;
        bool hasPoint = false;

        void Flush()
        {
            if (pending is null) return;
            Emit(canvas, pending, vals, ref cx, ref cy, ref hasPoint);
            vals.Clear();
            pending = null;
        }

        foreach (var tok in tokens)
        {
            if (IsCommand(tok)) { Flush(); pending = tok; }
            else if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) vals.Add(v);
            else vals.Add(0);
        }
        Flush();
    }

    private static bool IsCommand(string tok) => tok.Length switch
    {
        1 => "SMLQBCAZsmlqbcaz".Contains(tok),
        2 => tok.Equals("CM", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static void Emit(NativePdfCanvas canvas, string cmd, List<double> v,
        ref double cx, ref double cy, ref bool hasPoint)
    {
        var c = canvas.Content;
        bool rel = char.IsLower(cmd[0]);
        string op = cmd.ToUpperInvariant();
        if (op == "CM") return;
        if (op == "C")
        {
            if (v.Count >= 6) Cubic(canvas, v, rel, ref cx, ref cy, ref hasPoint);
            else if (hasPoint) c.ClosePath();
            return;
        }

        switch (op)
        {
            case "S":
            case "M":
            {
                double x = v.Count >= 1 ? v[0] : 0;
                double y = v.Count >= 2 ? v[1] : 0;
                if (rel) { x += cx; y += cy; }
                cx = x; cy = y; hasPoint = true;
                var (px, py) = canvas.ToPdf(x, y);
                c.MoveTo(px, py);
                break;
            }
            case "L":
            {
                double x = v.Count >= 1 ? v[0] : 0;
                double y = v.Count >= 2 ? v[1] : 0;
                if (rel) { x += cx; y += cy; }
                var (px, py) = canvas.ToPdf(x, y);
                c.LineTo(px, py);
                cx = x; cy = y; hasPoint = true;
                break;
            }
            case "Q":
            {
                if (v.Count < 4) break;
                double qx = v[0], qy = v[1], tx = v[2], ty = v[3];
                if (rel) { qx += cx; qy += cy; tx += cx; ty += cy; }
                // 二次贝塞尔升阶为三次
                double b1x = cx + 2.0 / 3.0 * (qx - cx);
                double b1y = cy + 2.0 / 3.0 * (qy - cy);
                double b2x = tx + 2.0 / 3.0 * (qx - tx);
                double b2y = ty + 2.0 / 3.0 * (qy - ty);
                EmitCubic(canvas, b1x, b1y, b2x, b2y, tx, ty);
                cx = tx; cy = ty; hasPoint = true;
                break;
            }
            case "B":
                Cubic(canvas, v, rel, ref cx, ref cy, ref hasPoint);
                break;
            case "A":
            {
                if (v.Count < 7) break;
                // 圆弧：PDF 原生无 arc 运算符，用多点折线近似（4 段三次贝塞尔）
                double rx = Math.Abs(v[0]), ry = Math.Abs(v[1]), rot = v[2] * Math.PI / 180.0;
                bool large = v[3] != 0, sweep = v[4] != 0;
                double tx = v[5], ty = v[6];
                if (rel) { tx += cx; ty += cy; }
                EmitArc(canvas, cx, cy, rx, ry, rot, large, sweep, tx, ty);
                cx = tx; cy = ty; hasPoint = true;
                break;
            }
            case "Z":
                if (hasPoint) c.ClosePath();
                break;
        }
    }

    private static void Cubic(NativePdfCanvas canvas, List<double> v, bool rel,
        ref double cx, ref double cy, ref bool hasPoint)
    {
        if (v.Count < 6) return;
        double x1 = v[0], y1 = v[1], x2 = v[2], y2 = v[3], tx = v[4], ty = v[5];
        if (rel) { x1 += cx; y1 += cy; x2 += cx; y2 += cy; tx += cx; ty += cy; }
        EmitCubic(canvas, x1, y1, x2, y2, tx, ty);
        cx = tx; cy = ty; hasPoint = true;
    }

    private static void EmitCubic(NativePdfCanvas canvas,
        double x1, double y1, double x2, double y2, double x3, double y3)
    {
        var a = canvas.ToPdf(x1, y1);
        var b = canvas.ToPdf(x2, y2);
        var c = canvas.ToPdf(x3, y3);
        canvas.Content.CurveTo(a.x, a.y, b.x, b.y, c.x, c.y);
    }

    /// <summary>
    /// 椭圆弧：复用 <see cref="OfdArcConverter"/> 的端点参数→三次贝塞尔算法（与 Skia 链路同一实现）。
    /// <para>
    /// 所有计算在 OFD 对象空间（Y 向下）完成，控制点/终点再逐个经 <see cref="NativePdfCanvas.ToPdf"/>
    /// 翻转到 PDF 页面坐标。这样 OFD 的 large/sweep/rotation 语义无需跨坐标系转换即可保持正确。
    /// </para>
    /// </summary>
    private static void EmitArc(NativePdfCanvas canvas,
        double x0, double y0, double rx, double ry, double rotDeg, bool large, bool sweep, double x1, double y1)
    {
        var segments = OfdArcConverter.ToCubicSegments(x0, y0, rx, ry, rotDeg, large, sweep, x1, y1);
        foreach (var s in segments)
        {
            if (s.IsLine)
            {
                var p = canvas.ToPdf(s.X3, s.Y3);
                canvas.Content.LineTo(p.x, p.y);
            }
            else EmitCubic(canvas, s.X1, s.Y1, s.X2, s.Y2, s.X3, s.Y3);
        }
    }
}
