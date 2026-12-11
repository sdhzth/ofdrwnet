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
            var fillColor = (CT_Color?)(path.FillColor ?? dp?.FillColor);
            var fc = OwnPdfColorUtil.ToRgb(fillColor, resMgt);
            var sc = OwnPdfColorUtil.ToRgb((CT_Color?)(path.StrokeColor ?? dp?.StrokeColor ?? path.FillColor), resMgt);
            double lineWidth = path.LineWidth != 0.353 ? path.LineWidth : (dp?.RawLineWidth ?? 0.353);

            // 渐变底纹（P2）：AxialShd/RadialShd → PDF Shading Pattern；
            // 无渐变时 pattern 为 null，保持纯色 rg 填充
            string? pattern = OwnPdfShading.TryCreatePattern(canvas, fillColor, resMgt);

            EmitPath(canvas, abbr!);
            if (fill && stroke)
            {
                c.SetStrokeColor(sc.r, sc.g, sc.b).SetLineWidth(lineWidth);
                if (pattern is not null) c.SetPatternFillColor(pattern);
                else c.SetFillColor(fc.r, fc.g, fc.b);
                c.FillAndStroke();
            }
            else if (fill)
            {
                if (pattern is not null) c.SetPatternFillColor(pattern).Fill();
                else c.SetFillColor(fc.r, fc.g, fc.b).Fill();
            }
            else if (stroke) c.SetStrokeColor(sc.r, sc.g, sc.b).SetLineWidth(lineWidth).Stroke();
        }
        finally { c.Restore(); }
    }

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

    /// <summary>椭圆弧近似：参数化采样为折线（发票中的弧形轮廓较少，16 段足够平滑）。</summary>
    private static void EmitArc(NativePdfCanvas canvas,
        double x0, double y0, double rx, double ry, double rot, bool large, bool sweep, double x1, double y1)
    {
        if (rx <= 0 || ry <= 0) { var p = canvas.ToPdf(x1, y1); canvas.Content.LineTo(p.x, p.y); return; }
        // 简化：以起终点中点为心、到端点的距离为半径画半圆弧（OFD 发票中的 A 多为椭圆边框）
        double mx = (x0 + x1) / 2, my = (y0 + y1) / 2;
        double start = Math.Atan2(y0 - my, x0 - mx);
        double end = Math.Atan2(y1 - my, x1 - mx);
        double delta = end - start;
        if (large) delta = delta >= 0 ? delta : delta + 2 * Math.PI;
        else delta = delta <= 0 ? delta : delta - 2 * Math.PI;
        if (!sweep) delta = -delta;
        const int segments = 16;
        for (int i = 1; i <= segments; i++)
        {
            double t = start + delta * i / segments;
            double px = mx + rx * Math.Cos(t) * Math.Cos(rot) - ry * Math.Sin(t) * Math.Sin(rot);
            double py = my + rx * Math.Cos(t) * Math.Sin(rot) + ry * Math.Sin(t) * Math.Cos(rot);
            var p = canvas.ToPdf(px, py);
            canvas.Content.LineTo(p.x, p.y);
        }
    }
}
