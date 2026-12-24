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
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" ")
          .Append("width=\"").Append(N(w)).Append("\" height=\"").Append(N(h))
          .Append("\" viewBox=\"0 0 ").Append(N(w)).Append(' ').Append(N(h)).Append("\">\n");

        int defSeq = 0;
        var defs = new StringBuilder();
        var body = new StringBuilder();
        int groupDepth = 0;

        foreach (var cmd in page.Commands)
        {
            if (cmd.Group == RasterGroupKind.Begin)
            {
                body.Append("<g opacity=\"").Append(N(cmd.GroupAlpha / 255.0)).Append("\">\n");
                groupDepth++;
                continue;
            }
            if (cmd.Group == RasterGroupKind.End)
            {
                if (groupDepth > 0) { body.Append("</g>\n"); groupDepth--; }
                continue;
            }

            var m = pageMatrix(page).Concat(cmd.Transform);
            string? clipId = null;
            if (cmd.Clip is { Count: > 0 })
            {
                clipId = "clip" + (++defSeq);
                defs.Append("<clipPath id=\"").Append(clipId).Append("\" clipPathUnits=\"userSpaceOnUse\"><path d=\"")
                    .Append(PathData(cmd.Clip, m)).Append("\"/></clipPath>\n");
            }
            else if (cmd.Clip is not null) continue;

            string clipAttr = clipId is null ? "" : " clip-path=\"url(#" + clipId + ")\"";

            if (cmd.Image is { Width: > 0, Height: > 0 } img)
            {
                var o = m.Transform(new RasterPoint(0, 0));
                var x = m.Transform(new RasterPoint(img.Width, 0));
                var y = m.Transform(new RasterPoint(0, img.Height));
                // 每次 DrawBitmap 生成独立 <image> defs + <use>（与 SKSvgCanvas 结构一致，
                // 保证 OfdSvgMaker 的 raw href 直通按出现顺序一一替换）。
                string imageId = "img" + (++defSeq);
                string href = skipImageEncoding
                    ? "data:image/png;base64,"
                    : "data:image/png;base64," + Convert.ToBase64String(ManagedPngEncoder.Encode(img));
                defs.Append("<image id=\"").Append(imageId).Append("\" width=\"").Append(N(img.Width))
                    .Append("\" height=\"").Append(N(img.Height)).Append("\" xlink:href=\"").Append(href).Append("\"/>\n");
                body.Append("<use xlink:href=\"#").Append(imageId).Append("\" x=\"").Append(N(o.X)).Append("\" y=\"").Append(N(o.Y))
                    .Append("\" width=\"").Append(N(Math.Sqrt(Sq(x.X - o.X) + Sq(x.Y - o.Y))))
                    .Append("\" height=\"").Append(N(Math.Sqrt(Sq(y.X - o.X) + Sq(y.Y - o.Y))))
                    .Append('"').Append(clipAttr).Append("/>\n");
                continue;
            }

            if (cmd.Path is { Count: > 0 } path)
            {
                string d = PathData(path, m);
                var grad = cmd.Paint.Gradient;
                if (grad is not null && grad.Kind != RasterGradientKind.Mesh)
                {
                    string gradId = "grad" + (++defSeq);
                    AppendGradient(defs, gradId, grad);
                    body.Append("<path d=\"").Append(d).Append("\" fill=\"url(#").Append(gradId).Append(")\"")
                        .Append(" fill-rule=\"").Append(cmd.EvenOdd ? "evenodd" : "nonzero").Append('"');
                }
                else
                {
                    body.Append("<path d=\"").Append(d).Append("\" fill=\"").Append(Color(cmd.Paint.Color)).Append('"');
                }
                if (cmd.Stroke is { } stroke)
                {
                    double sw = stroke.Width * Math.Max(m.A, m.D);
                    body.Append(" stroke=\"").Append(Color((stroke.Paint ?? cmd.Paint).Color))
                        .Append("\" stroke-width=\"").Append(N(Math.Max(0.1, sw))).Append('"');
                    if (stopsDashed(stroke.Dash))
                        {
                            body.Append(" stroke-dasharray=\"").Append(Dash(stroke.Dash!, m)).Append('"')
                                .Append(" stroke-dashoffset=\"").Append(N((stroke.DashOffset) * Math.Max(m.A, m.D))).Append('"');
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

    private static string Dash(double[] dash, RasterMatrix m)
    {
        double s = Math.Max(m.A, m.D);
        var parts = new string[dash.Length];
        for (int i = 0; i < dash.Length; i++) parts[i] = N(dash[i] * s);
        return string.Join(' ', parts);
    }

    private static double Sq(double x) => x * x;

    private static void AppendGradient(StringBuilder defs, string id, RasterGradient g)
    {
        string spread = (g.Spread?.Extend ?? 0) switch
        {
            1 => "repeat", 2 => "reflect", _ => "pad"
        };
        string stops = "";
        foreach (var s in g.Stops)
            stops += "<stop offset=\"" + N(Math.Clamp(s.Position, 0, 1)) + "\" stop-color=\"" +
                     Color(s.Color) + "\" stop-opacity=\"" + N(s.Color.A / 255.0) + "\"/>";
        if (g.Kind == RasterGradientKind.Radial)
        {
            double r = Math.Max(1, g.R1);
            defs.Append("<radialGradient id=\"").Append(id).Append("\" gradientUnits=\"userSpaceOnUse\" ")
                .Append("cx=\"").Append(N(g.Start.X)).Append("\" cy=\"").Append(N(g.Start.Y))
                .Append("\" r=\"").Append(N(r)).Append("\" fx=\"").Append(N(g.Start.X))
                .Append("\" fy=\"").Append(N(g.Start.Y)).Append("\" spreadMethod=\"").Append(spread).Append("\">")
                .Append(stops).Append("</radialGradient>\n");
        }
        else
        {
            defs.Append("<linearGradient id=\"").Append(id).Append("\" gradientUnits=\"userSpaceOnUse\" ")
                .Append("x1=\"").Append(N(g.Start.X)).Append("\" y1=\"").Append(N(g.Start.Y))
                .Append("\" x2=\"").Append(N(g.End.X)).Append("\" y2=\"").Append(N(g.End.Y))
                .Append("\" spreadMethod=\"").Append(spread).Append("\">")
                .Append(stops).Append("</linearGradient>\n");
        }
    }

    private static string PathData(IReadOnlyList<RasterSegment> segs, RasterMatrix m)
    {
        var sb = new StringBuilder();
        bool hasCur = false;
        RasterPoint cur = default;
        foreach (var s in segs)
        {
            var p = m.Transform(s.End);
            switch (s.Verb)
            {
                case RasterVerb.Move:
                    sb.Append('M').Append(N(p.X)).Append(' ').Append(N(p.Y));
                    cur = p; hasCur = true; break;
                case RasterVerb.Line:
                    sb.Append('L').Append(N(p.X)).Append(' ').Append(N(p.Y));
                    cur = p; hasCur = true; break;
                case RasterVerb.Quad when hasCur:
                {
                    var c = m.Transform(s.Control1);
                    sb.Append('Q').Append(N(c.X)).Append(' ').Append(N(c.Y)).Append(' ')
                      .Append(N(p.X)).Append(' ').Append(N(p.Y));
                    cur = p; break;
                }
                case RasterVerb.Cubic when hasCur:
                {
                    var c1 = m.Transform(s.Control1); var c2 = m.Transform(s.Control2);
                    sb.Append('C').Append(N(c1.X)).Append(' ').Append(N(c1.Y)).Append(' ')
                      .Append(N(c2.X)).Append(' ').Append(N(c2.Y)).Append(' ')
                      .Append(N(p.X)).Append(' ').Append(N(p.Y));
                    cur = p; break;
                }
                case RasterVerb.Close:
                    sb.Append('Z'); break;
            }
        }
        return sb.ToString();
    }

    private static string Color(RasterColor c)
        => "#" + c.R.ToString("x2", Inv) + c.G.ToString("x2", Inv) + c.B.ToString("x2", Inv);

    private static string N(double v)
    {
        if (double.IsNaN(v) || double.IsInfinity(v)) v = 0;
        return v.ToString("0.###", Inv);
    }
}
