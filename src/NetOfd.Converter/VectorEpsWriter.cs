using System.Globalization;
using System.Text;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管矢量 EPS 写出器：把后端无关的 <see cref="RasterPage"/> 指令翻译为 PostScript。
/// <para>
/// 路径（move/line/quad/cubic/close + fill/stroke/eofill/clip）、图像（ASCII85 image）、
/// 轴向/径向渐变（PS <c>shfill</c> + stitching function）均为矢量/原生 PS 输出；
/// 页面坐标单位由调用方通过 CTM 统一换算到 PostScript 点（左下原点）。
/// </para>
/// </summary>
public static class VectorEpsWriter
{
    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    private static string C(RasterColor c) => $"{N(c.R / 255.0)} {N(c.G / 255.0)} {N(c.B / 255.0)}";

    /// <summary>该页面能否无损翻译为矢量 PS（Mesh 渐变/半透明组需回退位图）。</summary>
    public static bool CanWrite(RasterPage page)
    {
        foreach (var cmd in page.Commands)
        {
            if (cmd.Group == RasterGroupKind.Begin && cmd.GroupAlpha < 255) return false;
            if (cmd.Paint.Gradient is { Kind: RasterGradientKind.Mesh }) return false;
            if (cmd.Stroke?.Paint?.Gradient is { Kind: RasterGradientKind.Mesh }) return false;
        }
        return true;
    }

    /// <summary>把编译后的矢量页面写为单页 EPS（不关闭输出流）。</summary>
    public static void Write(RasterPage page, Stream output, string title = "NetOfd Vector")
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(output);
        if (!CanWrite(page)) throw new InvalidOperationException("页面含无法无损矢量化的指令（Mesh 渐变/半透明组）");

        double pageW = page.Width, pageH = page.Height;
        double ptPerMm = 72.0 / 25.4;
        double ptPerPx = 72.0 / page.Dpi; // IR 坐标 = mm × Dpi/25.4 = 像素
        double wpt = pageW * ptPerMm, hpt = pageH * ptPerMm;

        using var wrt = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true);
        wrt.NewLine = "\n";
        wrt.WriteLine("%!PS-Adobe-3.0 EPSF-3.0");
        wrt.WriteLine("%%Creator: NetOfd vector EPS writer");
        wrt.WriteLine($"%%Title: ({EscapeLiteral(title)})");
        wrt.WriteLine($"%%BoundingBox: 0 0 {N(wpt)} {N(hpt)}");
        wrt.WriteLine($"%%HiResBoundingBox: 0 0 {N(wpt)} {N(hpt)}");
        wrt.WriteLine("%%DocumentData: Clean7Bit");
        wrt.WriteLine("%%LanguageLevel: 3");
        wrt.WriteLine("%%EndComments");
        wrt.WriteLine("%%BeginProlog");
        wrt.WriteLine("/NOclip 1 def");
        wrt.WriteLine("%%EndProlog");
        wrt.WriteLine("%%Page: 1 1");
        wrt.WriteLine("gsave");
        // IR 像素坐标 → PS 点（左下原点）：先翻 y，再按 px→pt 缩放，最后拼接每条指令自身的 IR 变换
        wrt.WriteLine($"0 {N(hpt)} translate");
        wrt.WriteLine($"{N(ptPerPx)} {N(-ptPerPx)} scale");
        foreach (var cmd in page.Commands)
            WriteCommand(wrt, cmd, ptPerMm, ptPerPx);
        wrt.WriteLine("grestore");
        wrt.WriteLine("%%PageTrailer");
        wrt.WriteLine("%%Trailer");
        wrt.WriteLine("%%EOF");
        wrt.Flush();
    }

    private static void WriteCommand(TextWriter w, RasterCommand cmd, double ptPerMm, double ptPerPx)
    {
        if (cmd.Group == RasterGroupKind.Begin) { w.WriteLine("gsave"); return; }
        if (cmd.Group == RasterGroupKind.End) { w.WriteLine("grestore"); return; }

        bool hasPath = cmd.Path is { Count: > 0 };
        if (!hasPath && cmd.Image is null) return;
        w.WriteLine("gsave");
        if (!cmd.Transform.IsIdentity)
            w.WriteLine($"[{N(cmd.Transform.A)} {N(cmd.Transform.B)} {N(cmd.Transform.C)} {N(cmd.Transform.D)} {N(cmd.Transform.E)} {N(cmd.Transform.F)}] concat");
        if (cmd.Clip is { Count: > 0 })
        {
            WritePath(w, cmd.Clip);
            w.WriteLine(cmd.ClipEvenOdd ? "eoclip" : "clip");
            w.WriteLine("newpath");
        }

        if (cmd.Image is { } img)
            WriteImage(w, img, cmd.Transform);
        if (hasPath)
        {
            var grad = cmd.Paint.Gradient;
            if (grad is not null && grad.Kind != RasterGradientKind.Mesh)
            {
                // shfill 填充的是 clip 区域，先把路径设为裁剪边界
                WritePath(w, cmd.Path!);
                w.WriteLine(cmd.EvenOdd ? "eoclip" : "clip");
                w.WriteLine("newpath");
                WriteShading(w, grad);
            }
            else
            {
                WritePath(w, cmd.Path!);
                w.WriteLine($"{C(cmd.Paint.Color)} setrgbcolor");
                if (cmd.Stroke is { } st)
                {
                    w.WriteLine($"{N(Math.Max(0.1, st.Width * ptPerMm))} setlinewidth");
                    if (st.Dash is { Length: > 0 })
                        {
                            w.WriteLine("[" + string.Join(" ", st.Dash.Select(v => N(v * ptPerMm))) + $"] {N(st.DashOffset * ptPerMm)} setdash");
                        }
                        w.WriteLine("stroke");
                }
                else w.WriteLine(cmd.EvenOdd ? "eofill" : "fill");
            }
        }
        w.WriteLine("grestore");
    }

    private static void WritePath(TextWriter w, IReadOnlyList<RasterSegment> segs)
    {
        w.WriteLine("newpath");
        foreach (var s in segs)
        {
            string x = N(s.End.X), y = N(s.End.Y);
            switch (s.Verb)
            {
                case RasterVerb.Move: w.WriteLine($"{x} {y} moveto"); break;
                case RasterVerb.Line: w.WriteLine($"{x} {y} lineto"); break;
                case RasterVerb.Cubic:
                    w.WriteLine($"{N(s.Control1.X)} {N(s.Control1.Y)} {N(s.Control2.X)} {N(s.Control2.Y)} {x} {y} curveto"); break;
                case RasterVerb.Quad:
                    // 二次贝塞尔精确升阶为三次
                    double cx = s.Control1.X, cy = s.Control1.Y;
                    w.WriteLine($"{N(cx + 2.0 / 3 * (s.End.X - cx))} {N(cy + 2.0 / 3 * (s.End.Y - cy))} " +
                                $"{N(s.End.X + 2.0 / 3 * (cx - s.End.X))} {N(s.End.Y + 2.0 / 3 * (cy - s.End.Y))} {x} {y} curveto"); break;
                case RasterVerb.Close: w.WriteLine("closepath"); break;
            }
        }
    }

    private static void WriteShading(TextWriter w, RasterGradient grad)
    {
        var stops = grad.Stops;
        if (stops is null || stops.Count == 0) return;
        if (stops.Count == 1)
        {
            w.WriteLine($"{C(stops[0].Color)} setrgbcolor");
            w.WriteLine("fill");
            return;
        }
        string type = grad.Kind switch
        {
            RasterGradientKind.Radial => "3",
            _ => "2",
        };
        string coords = grad.Kind == RasterGradientKind.Radial
            ? $"[{N(grad.Start.X)} {N(grad.Start.Y)} {N(Math.Max(0, grad.R0))} {N(grad.End.X)} {N(grad.End.Y)} {N(Math.Max(0.001, grad.R1))}]"
            : $"[{N(grad.Start.X)} {N(grad.Start.Y)} {N(grad.End.X)} {N(grad.End.Y)}]";

        var funcs = new StringBuilder();
        var bounds = new StringBuilder();
        var encode = new StringBuilder();
        for (int i = 0; i < stops.Count - 1; i++)
        {
            funcs.Append($"<< /FunctionType 2 /Domain [0 1] /C0 [{C(stops[i].Color)}] /C1 [{C(stops[i + 1].Color)}] /N 1 >> ");
            if (i > 0) { bounds.Append(' '); encode.Append(' '); }
            bounds.Append(N(stops[i + 1].Position));
            encode.Append("0 1");
        }
        w.WriteLine("gsave");
        w.WriteLine($"<< /ShadingType {type} /ColorSpace /DeviceRGB /Coords {coords}");
        w.WriteLine($"   /Function << /FunctionType 3 /Domain [0 1] /Functions [{funcs}] /Bounds [{bounds}] /Encode [{encode} 0 1] >>");
        w.WriteLine("   /Extend [true true] >>");
        w.WriteLine("shfill");
        w.WriteLine("grestore");
    }

    private static void WriteImage(TextWriter w, RasterBitmap img, RasterMatrix transform)
    {
        int width = img.Width, height = img.Height;
        if (width <= 0 || height <= 0) return;
        long rawLen = (long)width * height * 3;
        if (rawLen > int.MaxValue) throw new InvalidOperationException("EPS 图像过大");
        var raw = new byte[(int)rawLen];
        int p = 0;
        // RasterBitmap 像素为 RGBA8888；透视变换由调用方 CTM 处理；这里把 alpha 预混到白底（PS image 无 SMask）
        var px = img.Pixels;
        for (int i = 0; i < px.Length; i += 4)
        {
            double a = px[i + 3] / 255.0;
            raw[p++] = (byte)Math.Round(px[i] * a + 255 * (1 - a));
            raw[p++] = (byte)Math.Round(px[i + 1] * a + 255 * (1 - a));
            raw[p++] = (byte)Math.Round(px[i + 2] * a + 255 * (1 - a));
        }
        w.WriteLine("/DeviceRGB setcolorspace");
        // image 操作符自带 ImageMatrix：把单位图像映射到局部坐标 0..width / 0..height；
        // 外层 WriteCommand 已 concat cmd.Transform，不再重复拼接矩阵。
        w.WriteLine($"{width} {height} 8 [{width} 0 0 {-height} 0 {height}] currentfile /ASCII85Decode filter image");
        EpsWriter.WriteAscii85(w, raw);
        w.WriteLine();
    }

    private static string EscapeLiteral(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s) { if (c is '(' or ')' or '\\') sb.Append('\\'); sb.Append(c); }
        return sb.ToString();
    }
}
