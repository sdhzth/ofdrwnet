using NetOfd.Core.PageDescription.Color;
using NetOfd.PdfWriter;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// OFD 渐变底纹（CT_AxialShd / CT_RadialShd）→ PDF Shading Pattern（PatternType 2）。
/// <para>
/// 轴向渐变映射 PDF ShadingType 2（线性），径向渐变映射 ShadingType 3（双圆径向——
/// PDF 原生支持两圆不同圆心，与 OFD「起始椭圆→结束椭圆」语义精确对应）。
/// 多颜色段用 FunctionType 3（Stitching）拼接 FunctionType 2（指数插值 / N=1 线性）实现。
/// </para>
/// <para>对齐 Java ofdrw 2.5.x ShadingRenderer 的近似策略：Eccentricity 非 0 忽略、
/// MapType Repeat/Reflect 以两端延展（/Extend [true true]）近似。</para>
/// </summary>
internal static class OwnPdfShading
{
    /// <summary>
    /// 若 <paramref name="color"/> 挂接渐变底纹，登记 Pattern 资源并返回资源名；
    /// 否则返回 null（调用方回退纯色 rg 填充）。
    /// </summary>
    public static string? TryCreatePattern(NativePdfCanvas canvas, CT_Color? color, ResourceManage resMgt)
    {
        if (color is null) return null;
        try
        {
            var axial = color.GetAxialShd();
            if (axial is not null) return CreateAxial(canvas, axial, resMgt);
            var radial = color.GetRadialShd();
            if (radial is not null) return CreateRadial(canvas, radial, resMgt);
            return null;
        }
        catch { return null; }
    }

    private static string? CreateAxial(NativePdfCanvas canvas, CT_AxialShd shd, ResourceManage resMgt)
    {
        var start = shd.StartPoint;
        var end = shd.EndPoint;
        if (start is null || end is null) return null;
        if (Math.Abs(end.X - start.X) < 1e-9 && Math.Abs(end.Y - start.Y) < 1e-9) return null; // 零长度轴线
        var func = BuildStitchingFunction(canvas, shd.GetSegments(), resMgt);
        if (func is null) return null;

        var s = canvas.ToPdf(start.X, start.Y);
        var e = canvas.ToPdf(end.X, end.Y);
        var shading = new PdfDictionary()
            .Set("ShadingType", 2)
            .Set("ColorSpace", "DeviceRGB")
            .Set("Coords", new[] { s.x, s.y, e.x, e.y })
            .Set("Function", func)
            .Set("Extend", new[] { "true", "true" });
        return canvas.RegisterShadingPattern(shading, DedupKey("A", shd, canvas));
    }    private static string? CreateRadial(NativePdfCanvas canvas, CT_RadialShd shd, ResourceManage resMgt)
    {
        var start = shd.StartPoint;
        var end = shd.EndPoint;
        if (start is null || end is null) return null;
        var func = BuildStitchingFunction(canvas, shd.GetSegments(), resMgt);
        if (func is null) return null;

        double sr = shd.StartRadius, er = shd.EndRadius;
        var s = canvas.ToPdf(start.X, start.Y);
        var e = canvas.ToPdf(end.X, end.Y);
        // OFD 半径为 mm，换算到 pt 需乘 PPM（圆心经 ToPdf 已含 PPM）
        double ppm = canvas.PPM;
        var shading = new PdfDictionary()
            .Set("ShadingType", 3)
            .Set("ColorSpace", "DeviceRGB")
            .Set("Coords", new[] { s.x, s.y, sr * ppm, e.x, e.y, er * ppm })
            .Set("Function", func)
            .Set("Extend", new[] { "true", "true" });
        return canvas.RegisterShadingPattern(shading, DedupKey("R", shd, canvas));
    }

    /// <summary>把颜色段序列构造成 Stitching Function；段不足 2 个时返回 null（回退纯色）。</summary>
    private static PdfObject? BuildStitchingFunction(NativePdfCanvas canvas, List<Segment> segments, ResourceManage resMgt)
    {
        if (segments is null || segments.Count < 2) return null;
        var stops = new List<(double pos, double r, double g, double b)>();
        for (int i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.Color is null) return null;
            var rgb = OwnPdfColorUtil.ToRgb(seg.Color, resMgt);
            // 缺省位置按等距分布（对齐 Skia 路径 BuildColorStops 语义）
            double pos = seg.Position ?? (double)i / (segments.Count - 1);
            stops.Add((Math.Clamp(pos, 0.0, 1.0), rgb.r, rgb.g, rgb.b));
        }
        stops.Sort((a, b) => a.pos.CompareTo(b.pos));
        // 首尾强制落在 0/1，保证 Stitching Domain [0 1] 完整覆盖
        stops[0] = (0, stops[0].r, stops[0].g, stops[0].b);
        stops[^1] = (1, stops[^1].r, stops[^1].g, stops[^1].b);

        var functions = new PdfArray();
        var bounds = new PdfArray();
        var encode = new PdfArray();
        PdfObject? firstFunction = null;
        int functionCount = 0;
        for (int i = 0; i < stops.Count - 1; i++)
        {
            var f0 = stops[i];
            var f1 = stops[i + 1];
            var exp = new PdfDictionary()
                .Set("FunctionType", 2)
                .Set("Domain", new[] { 0.0, 1.0 })
                .Set("C0", new[] { f0.r, f0.g, f0.b })
                .Set("C1", new[] { f1.r, f1.g, f1.b })
                .Set("N", 1.0);
            var reference = canvas.Document.Add(exp);
            if (firstFunction is null) firstFunction = reference;
            functionCount++;
            functions.Add(reference);
            encode.Add(0).Add(1);
            if (i < stops.Count - 2) bounds.Add(f1.pos);
        }
        if (functionCount == 1)
        {
            // 单段区间：直接返回指数函数
            return firstFunction!;
        }
        return new PdfDictionary()
            .Set("FunctionType", 3)
            .Set("Domain", new[] { 0.0, 1.0 })
            .Set("Functions", functions)
            .Set("Bounds", bounds)
            .Set("Encode", encode);
    }

    /// <summary>构造页面资源去重键：几何 + 段位置与颜色（量化到 1/100）。</summary>
    private static string DedupKey(string kind, CT_Shd shd, NativePdfCanvas canvas)
    {
        var sb = new System.Text.StringBuilder(kind);
        var start = shd.StartPoint;
        var end = shd.EndPoint;
        if (start is not null && end is not null)
        {
            var s = canvas.ToPdf(start.X, start.Y);
            var e = canvas.ToPdf(end.X, end.Y);
            sb.Append(':').Append(Math.Round(s.x, 2)).Append(',').Append(Math.Round(s.y, 2))
              .Append('>').Append(Math.Round(e.x, 2)).Append(',').Append(Math.Round(e.y, 2));
        }
        foreach (var seg in shd.GetSegments())
        {
            sb.Append('|').Append(Math.Round(seg.Position ?? -1, 2))
              .Append(':').Append(seg.Color?.Value ?? "");
        }
        return sb.ToString();
    }
}
