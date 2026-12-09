using System.Globalization;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Reader;
using PdfSharp.Drawing;

namespace NetOfd.Converter;

/// <summary>
/// OFD 路径 → PdfSharp XGraphicsPath：直接解析 AbbreviatedData 指令为 PDF 原生
/// M/L/C/Q/A/Z 路径，不经 Skia 的 SKPath 中转，避免曲线被折线化。
/// <para>指令集与 <see cref="OfdPathParser"/> 完全一致（含 C 的 6 参数/0 参数歧义处理）。</para>
/// </summary>
internal static class NativePdfPathRenderer
{
    public static void Draw(XGraphics gfx, CTPath path, ResourceManage resMgt,
        ConverterOptions opts, double alpha, CT_DrawParam? dp)
    {
        var abbr = path.AbbreviatedData;
        if (string.IsNullOrWhiteSpace(abbr)) return;

        var xp = Parse(abbr);
        if (xp is null) return;

        bool fill = path.Fill;
        bool stroke = path.Stroke;
        var fillColor = NativePdfColorUtil.ToXColor(
            (CT_Color?)(path.FillColor ?? dp?.FillColor), XColors.Black, resMgt, alpha);
        var strokeColor = NativePdfColorUtil.ToXColor(
            (CT_Color?)(path.StrokeColor ?? dp?.StrokeColor ?? path.FillColor), XColors.Black, resMgt, alpha);
        double lineWidth = path.LineWidth != 0.353 ? path.LineWidth : (dp?.RawLineWidth ?? 0.353);

        if (fill) gfx.DrawPath(new XSolidBrush(fillColor), xp);
        if (stroke) gfx.DrawPath(new XPen(strokeColor, (float)lineWidth), xp);
    }

    /// <summary>解析 OFD AbbreviatedData → XGraphicsPath，返回 null 表示无有效路径。</summary>
    internal static XGraphicsPath? Parse(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;

        var tokens = data!.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        XGraphicsPath? result = null;
        string? pending = null;
        var vals = new List<double>();
        double cx = 0, cy = 0;
        bool hasPoint = false;

        void Flush()
        {
            if (pending is null) return;
            result = Emit(result, pending, vals, ref cx, ref cy, ref hasPoint);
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
        return result;
    }

    private static bool IsCommand(string tok) => tok.Length switch
    {
        1 => "SMLQBCAZsmlqbcaz".Contains(tok),
        2 => tok.Equals("CM", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static XGraphicsPath? Emit(XGraphicsPath? p, string cmd, List<double> v,
        ref double cx, ref double cy, ref bool hasPoint)
    {
        bool rel = char.IsLower(cmd[0]);
        string op = cmd.ToUpperInvariant();
        if (op == "CM") return p;
        if (op == "C")
        {
            if (v.Count >= 6) Cubic(ref p, v, rel, ref cx, ref cy, ref hasPoint);
            else if (hasPoint) p!.CloseFigure();
            return p;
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
                p ??= new XGraphicsPath();
                p.StartFigure();
                p.AddLine((float)x, (float)y, (float)x, (float)y);
                break;
            }
            case "L":
            {
                double x = v.Count >= 1 ? v[0] : 0;
                double y = v.Count >= 2 ? v[1] : 0;
                if (rel) { x += cx; y += cy; }
                p ??= new XGraphicsPath();
                p.AddLine((float)cx, (float)cy, (float)x, (float)y);
                cx = x; cy = y; hasPoint = true;
                break;
            }
            case "Q":
            {
                if (v.Count < 4) break;
                double qx = v[0], qy = v[1], tx = v[2], ty = v[3];
                if (rel) { qx += cx; qy += cy; tx += cx; ty += cy; }
                p ??= new XGraphicsPath();
                // 二次贝塞尔：升阶为三次（PDF 原生只有 c 操作符）
                double b1x = cx + 2.0 / 3.0 * (qx - cx);
                double b1y = cy + 2.0 / 3.0 * (qy - cy);
                double b2x = tx + 2.0 / 3.0 * (qx - tx);
                double b2y = ty + 2.0 / 3.0 * (qy - ty);
                p.AddBezier((float)cx, (float)cy, (float)b1x, (float)b1y,
                    (float)b2x, (float)b2y, (float)tx, (float)ty);
                cx = tx; cy = ty; hasPoint = true;
                break;
            }
            case "B":
                Cubic(ref p, v, rel, ref cx, ref cy, ref hasPoint);
                break;
            case "A":
            {
                if (v.Count < 7) break;
                double rx = v[0], ry = v[1], rot = v[2];
                bool large = v[3] != 0;
                bool sweep = v[4] != 0;
                double tx = v[5], ty = v[6];
                if (rel) { tx += cx; ty += cy; }
                p ??= new XGraphicsPath();
                var dir = sweep ? XSweepDirection.Clockwise : XSweepDirection.Counterclockwise;
                p.AddArc(new XPoint((float)cx, (float)cy), new XPoint((float)tx, (float)ty),
                    new XSize((float)Math.Abs(rx), (float)Math.Abs(ry)),
                    (float)rot, large, dir);
                cx = tx; cy = ty; hasPoint = true;
                break;
            }
            case "Z":
                if (hasPoint) p?.CloseFigure();
                break;
        }
        return p;
    }

    private static void Cubic(ref XGraphicsPath? p, List<double> v, bool rel,
        ref double cx, ref double cy, ref bool hasPoint)
    {
        if (v.Count < 6) return;
        double x1 = v[0], y1 = v[1], x2 = v[2], y2 = v[3], tx = v[4], ty = v[5];
        if (rel) { x1 += cx; y1 += cy; x2 += cx; y2 += cy; tx += cx; ty += cy; }
        p ??= new XGraphicsPath();
        p.AddBezier((float)cx, (float)cy, (float)x1, (float)y1,
            (float)x2, (float)y2, (float)tx, (float)ty);
        cx = tx; cy = ty; hasPoint = true;
    }
}
