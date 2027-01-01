using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管 SVG 写出器（P1：去 SkiaSharp，绕开 SKSvgCanvas）。
/// 把后端无关 <see cref="RasterPage"/> 的指令序列化为标准 SVG 1.1 文本，
/// 不调用任何 SkiaSharp / 平台图形 API。
/// <para>
/// 性能优化：坐标/颜色格式化通过 <see cref="ISpanFormattable.TryFormat"/> 写入栈缓冲，
/// 直接追加到目标 <see cref="StringBuilder"/>，避免每条路径数千万次中间 string 分配；
/// PathData/Gradient 也直接写入目标 builder，去掉二次字符串拷贝。
/// </para>
/// </summary>
public static class ManagedSvgWriter
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <param name="page">待写出的后端无关页面。</param>
    /// <param name="skipImageEncoding">
    /// 为 true 时跳过 &lt;image&gt; 的 PNG 编码，仅写出极小的透明占位 href。
    /// 用于 OfdSvgMaker 的「原始字节直通」链路：占位图随后会被
    /// <c>ReplaceImageHrefs</c> 换成 OFD 原始图片字节，先编码再丢弃属于纯浪费。
    /// </param>
    public static string Write(RasterPage page, bool skipImageEncoding = false)
    {
        ArgumentNullException.ThrowIfNull(page);
        int w = page.PixelWidth, h = page.PixelHeight;
        var sb = new StringBuilder(Math.Max(4096, page.Commands.Count * 128));
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" ")
          .Append("width=\"");
        AppendNum(sb, w);
        sb.Append("\" height=\"");
        AppendNum(sb, h);
        sb.Append("\" viewBox=\"0 0 ");
        AppendNum(sb, w);
        sb.Append(' ');
        AppendNum(sb, h);
        sb.Append("\">\n");

        int defSeq = 0;
        var defs = new StringBuilder();
        var body = new StringBuilder();
        // 字形轮廓复用：同 (family, style, size, glyphId) 只输出一份局部坐标 <path id>，
        // 其余位置用 <use xlink:href="#gN" transform="matrix(...)"/> 定位。
        // 只对「纯填充、无渐变、无裁剪、无描边」的字形命令启用，保证 fill/opacity/clip 语义等价。
        var glyphDefs = new Dictionary<string, string>(StringComparer.Ordinal);
        int groupDepth = 0;
        var pageM = pageMatrix(page);

        foreach (var cmd in page.Commands)
        {
            if (cmd.Group == RasterGroupKind.Begin)
            {
                body.Append("<g opacity=\"");
                AppendNum(sb: body, cmd.GroupAlpha / 255.0);
                body.Append("\">\n");
                groupDepth++;
                continue;
            }
            if (cmd.Group == RasterGroupKind.End)
            {
                if (groupDepth > 0) { body.Append("</g>\n"); groupDepth--; }
                continue;
            }

            var m = pageM.Concat(cmd.Transform);
            string? clipId = null;
            if (cmd.Clip is { Count: > 0 })
            {
                clipId = "clip" + (++defSeq);
                defs.Append("<clipPath id=\"").Append(clipId).Append("\" clipPathUnits=\"userSpaceOnUse\"><path d=\"");
                // SkCanvas.ClipPath 已按当时矩阵把裁剪路径变换到设备像素坐标（ClipIsPixel=true），
                // 此处不可再乘 m，否则裁剪区被二次变换（intro 第 31 页实证）。
                // 例外：图片命令通过 <use transform="matrix(...)"> 定位，SVG 的 clip-path 在元素
                // 局部坐标系应用（transform 之前），故需把设备坐标逆变换回图片局部坐标。
                var clipM = cmd.ClipIsPixel
                    ? (cmd.Image is { Width: > 0, Height: > 0 } ? m.Inverse() : RasterMatrix.Identity)
                    : m;
                AppendPathData(defs, cmd.Clip, clipM);
                // 裁剪偶奇规则须透传：clip-rule 只作用于 <path> 自身（默认 nonzero）
                defs.Append(cmd.ClipEvenOdd ? "\" clip-rule=\"evenodd\"/></clipPath>\n" : "\"/></clipPath>\n");
            }
            else if (cmd.Clip is not null) continue;

            string clipAttr = clipId is null ? "" : " clip-path=\"url(#" + clipId + ")\"";

            if (cmd.Image is { Width: > 0, Height: > 0 } img)
            {
                // 每次 DrawBitmap 生成独立 <image> defs + <use>（与 SKSvgCanvas 结构一致，
                // 保证 OfdSvgMaker 的 raw href 直通按出现顺序一一替换）。
                string imageId = "img" + (++defSeq);
                string href = skipImageEncoding
                    ? "data:image/png;base64,"
                    : "data:image/png;base64," + Convert.ToBase64String(ManagedPngEncoder.Encode(img));
                defs.Append("<image id=\"").Append(imageId).Append("\" width=\"");
                AppendNum(defs, img.Width);
                defs.Append("\" height=\"");
                AppendNum(defs, img.Height);
                defs.Append("\" xlink:href=\"").Append(href).Append("\"/>\n");
                // <use> 的 x/y/width/height 只对 <svg>/<symbol> 生效，对 <image> 不缩放/定位；
                // 必须像 SKSvgCanvas 一样输出 transform="matrix(a b c d e f)"，否则浏览器只显示
                // 一张错位图或整块灰底（intro 第 31 页实证）。
                body.Append("<use xlink:href=\"#").Append(imageId)
                    .Append("\" transform=\"matrix(");
                AppendNum(body, m.A); body.Append(' ');
                AppendNum(body, m.B); body.Append(' ');
                AppendNum(body, m.C); body.Append(' ');
                AppendNum(body, m.D); body.Append(' ');
                AppendNum(body, m.E); body.Append(' ');
                AppendNum(body, m.F);
                body.Append(")\"").Append(clipAttr).Append("/>\n");
                continue;
            }

            if (cmd.Path is { Count: > 0 } path)
            {
                string? reuseId = null;
                // 透明组内的字形同样可复用：<use> 本身位于 <g opacity> 内，语义一致。
                if (cmd.GlyphShapeKey is not null && cmd.Stroke is null && cmd.Paint.Gradient is null && cmd.Clip is null)
                {
                    if (!glyphDefs.TryGetValue(cmd.GlyphShapeKey, out reuseId))
                    {
                        reuseId = "g" + (++defSeq);
                        glyphDefs[cmd.GlyphShapeKey] = reuseId;
                        defs.Append("<path id=\"").Append(reuseId).Append("\" d=\"");
                        AppendPathData(defs, path, RasterMatrix.Identity);
                        defs.Append("\"/>\n");
                    }
                }
                if (reuseId is null)
                {
                    body.Append("<path d=\"");
                    AppendPathData(body, path, m);
                    body.Append('"');
                }
                else
                {
                    body.Append("<use xlink:href=\"#").Append(reuseId).Append("\" transform=\"matrix(");
                    AppendNum(body, m.A); body.Append(' ');
                    AppendNum(body, m.B); body.Append(' ');
                    AppendNum(body, m.C); body.Append(' ');
                    AppendNum(body, m.D); body.Append(' ');
                    AppendNum(body, m.E); body.Append(' ');
                    AppendNum(body, m.F);
                    body.Append(")\"");
                }
                var grad = cmd.Paint.Gradient;
                // 与 ManagedRasterBackend.RenderCore 语义一致：Stroke != null 的命令为纯描边
                // （SkCanvas.DrawPath 对 FillAndStroke 会拆成 fill-only + stroke-only 两条命令），
                // 此处必须 fill="none"，否则把描边矩形/轮廓填充成实心块覆盖下层内容（intro 第 7 页实证）。
                if (cmd.Stroke is not null)
                {
                    body.Append(" fill=\"none\"");
                }
                else if (grad is not null && grad.Kind != RasterGradientKind.Mesh)
                {
                    string gradId = "grad" + (++defSeq);
                    AppendGradient(defs, gradId, grad);
                    body.Append(" fill=\"url(#").Append(gradId).Append(")\"")
                        .Append(" fill-rule=\"").Append(cmd.EvenOdd ? "evenodd" : "nonzero").Append('"');
                }
                else
                {
                    body.Append(" fill=\"");
                    AppendColor(body, cmd.Paint.Color);
                    body.Append('"').Append(OpacityAttr(cmd.Paint.Color.A, "fill-opacity"));
                }
                if (cmd.Stroke is { } stroke)
                {
                    var strokeColor = (stroke.Paint ?? cmd.Paint).Color;
                    double sw = stroke.Width * Math.Max(m.A, m.D);
                    body.Append(" stroke=\"");
                    AppendColor(body, strokeColor);
                    body.Append("\" stroke-width=\"");
                    AppendNum(body, Math.Max(0.1, sw));
                    body.Append('"').Append(OpacityAttr(strokeColor.A, "stroke-opacity"));
                    if (stopsDashed(stroke.Dash))
                    {
                        body.Append(" stroke-dasharray=\"");
                        AppendDash(body, stroke.Dash!, m);
                        body.Append("\" stroke-dashoffset=\"");
                        AppendNum(body, stroke.DashOffset * Math.Max(m.A, m.D));
                        body.Append('"');
                    }
                }
                body.Append(clipAttr).Append("/>\n");
            }
        }
        while (groupDepth-- > 0) body.Append("</g>\n");

        if (defs.Length > 0) sb.Append("<defs>\n").Append(defs).Append("</defs>\n");
        sb.Append(body).Append("</svg>");
        return sb.ToString();
    }

    private static RasterMatrix pageMatrix(RasterPage page)
        => RasterMatrix.Scale(page.Dpi / 25.4, page.Dpi / 25.4);

    private static bool stopsDashed(double[]? dash) => dash is { Length: > 0 };

    private static void AppendDash(StringBuilder sb, double[] dash, RasterMatrix m)
    {
        double s = Math.Max(m.A, m.D);
        for (int i = 0; i < dash.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            AppendNum(sb, dash[i] * s);
        }
    }

    private static double Sq(double x) => x * x;

    private static void AppendGradient(StringBuilder defs, string id, RasterGradient g)
    {
        string spread = (g.Spread?.Extend ?? 0) switch
        {
            1 => "repeat", 2 => "reflect", _ => "pad"
        };
        if (g.Kind == RasterGradientKind.Radial)
        {
            double r = Math.Max(1, g.R1);
            defs.Append("<radialGradient id=\"").Append(id).Append("\" gradientUnits=\"userSpaceOnUse\" ")
                .Append("cx=\"");
            AppendNum(defs, g.Start.X);
            defs.Append("\" cy=\"");
            AppendNum(defs, g.Start.Y);
            defs.Append("\" r=\"");
            AppendNum(defs, r);
            defs.Append("\" fx=\"");
            AppendNum(defs, g.Start.X);
            defs.Append("\" fy=\"");
            AppendNum(defs, g.Start.Y);
            defs.Append("\" spreadMethod=\"").Append(spread).Append("\">");
        }
        else
        {
            defs.Append("<linearGradient id=\"").Append(id).Append("\" gradientUnits=\"userSpaceOnUse\" ")
                .Append("x1=\"");
            AppendNum(defs, g.Start.X);
            defs.Append("\" y1=\"");
            AppendNum(defs, g.Start.Y);
            defs.Append("\" x2=\"");
            AppendNum(defs, g.End.X);
            defs.Append("\" y2=\"");
            AppendNum(defs, g.End.Y);
            defs.Append("\" spreadMethod=\"").Append(spread).Append("\">");
        }
        foreach (var s in g.Stops)
        {
            defs.Append("<stop offset=\"");
            AppendNum(defs, Math.Clamp(s.Position, 0, 1));
            defs.Append("\" stop-color=\"");
            AppendColor(defs, s.Color);
            defs.Append("\" stop-opacity=\"");
            AppendNum(defs, s.Color.A / 255.0);
            defs.Append("\"/>");
        }
        defs.Append(g.Kind == RasterGradientKind.Radial ? "</radialGradient>\n" : "</linearGradient>\n");
    }

    private static void AppendPathData(StringBuilder sb, IReadOnlyList<RasterSegment> segs, RasterMatrix m)
    {
        bool hasCur = false;
        bool identity = m.IsIdentity;
        foreach (var s in segs)
        {
            var p = identity ? s.End : m.Transform(s.End);
            switch (s.Verb)
            {
                case RasterVerb.Move:
                    sb.Append('M'); AppendNum(sb, p.X); sb.Append(' '); AppendNum(sb, p.Y);
                    hasCur = true; break;
                case RasterVerb.Line:
                    sb.Append('L'); AppendNum(sb, p.X); sb.Append(' '); AppendNum(sb, p.Y);
                    hasCur = true; break;
                case RasterVerb.Quad when hasCur:
                {
                    var c = identity ? s.Control1 : m.Transform(s.Control1);
                    sb.Append('Q'); AppendNum(sb, c.X); sb.Append(' '); AppendNum(sb, c.Y);
                    sb.Append(' '); AppendNum(sb, p.X); sb.Append(' '); AppendNum(sb, p.Y);
                    break;
                }
                case RasterVerb.Cubic when hasCur:
                {
                    var c1 = identity ? s.Control1 : m.Transform(s.Control1);
                    var c2 = identity ? s.Control2 : m.Transform(s.Control2);
                    sb.Append('C'); AppendNum(sb, c1.X); sb.Append(' '); AppendNum(sb, c1.Y);
                    sb.Append(' '); AppendNum(sb, c2.X); sb.Append(' '); AppendNum(sb, c2.Y);
                    sb.Append(' '); AppendNum(sb, p.X); sb.Append(' '); AppendNum(sb, p.Y);
                    break;
                }
                case RasterVerb.Close:
                    sb.Append('Z'); break;
            }
        }
    }

    private static string OpacityAttr(byte alpha, string attr)
    {
        if (alpha >= 255) return string.Empty;
        if (alpha == 0) return " " + attr + "=\"0\"";
        return " " + attr + "=\"" + (alpha / 255.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "\"";
    }

    private static void AppendColor(StringBuilder sb, RasterColor c)
    {
        Span<char> hex = stackalloc char[7];
        hex[0] = '#';
        WriteHex2(hex[1..], c.R);
        WriteHex2(hex[3..], c.G);
        WriteHex2(hex[5..], c.B);
        sb.Append(hex);
    }

    private static void WriteHex2(Span<char> dst, byte v)
    {
        const string Digits = "0123456789abcdef";
        dst[0] = Digits[v >> 4];
        dst[1] = Digits[v & 0xF];
    }

    /// <summary>零中间 string 分配的 "0.###" 定点格式化（与 double.TryFormat 逐字符一致）。</summary>
    private static void AppendNum(StringBuilder sb, double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
        Span<char> buf = stackalloc char[32];
        if (v >= -9e12 && v <= 9e12)
        {
            bool neg = v < 0;
            double a = neg ? -v : v;
            long milli = (long)Math.Floor(a * 1000.0 + 0.5);
            if (milli == 0)
            {
                sb.Append(neg ? "-0" : "0");
                return;
            }
            int pos = 0;
            long ip = milli / 1000;
            int fp = (int)(milli % 1000);
            if (ip == 0) buf[pos++] = '0';
            else
            {
                int st = pos;
                while (ip > 0) { buf[pos++] = (char)('0' + ip % 10); ip /= 10; }
                buf[st..pos].Reverse();
            }
            if (fp != 0)
            {
                buf[pos++] = '.';
                buf[pos++] = (char)('0' + fp / 100);
                if (fp % 100 != 0)
                {
                    buf[pos++] = (char)('0' + (fp / 10) % 10);
                    if (fp % 10 != 0) buf[pos++] = (char)('0' + fp % 10);
                }
            }
            if (neg) { buf[..pos].Reverse(); buf[pos++] = '-'; buf[..pos].Reverse(); }
            sb.Append(buf[..pos]);
            return;
        }
        if (v.TryFormat(buf, out int len, "0.###", Inv))
            sb.Append(buf[..len]);
        else
            sb.Append(v.ToString("0.###", Inv));
    }
}
