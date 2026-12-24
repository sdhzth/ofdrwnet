using System.Globalization;
using NetOfd.Core.PageDescription.Color;
using NetOfd.PdfWriter;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// P1-P8：OFD 高洛德 / 网格高洛德渐变 → PDF ShadingType 4（自由三角形 Gouraud 网格）。
/// <para>
/// PDF Type 4 用「顶点标志 + 坐标 + 颜色」数据流描述三角网格，与 OFD Point(EdgeFlag, X/Y, Color)
/// 一一对应：EdgeFlag 0=新三角形、1=接 vbc 边、2=接 vac 边（见 GB/T 33190 §8.3.4.4
/// 与 ISO 32000-1 §8.7.4.5.4）。BitsPerCoordinate=16、BitsPerComponent=8、BitsPerFlag=8，
/// 每顶点固定 8 字节，避免跨字节 bit 拼接。
/// </para>
/// <para>
/// 对 CT_LaGouraudShd：OFD 格点渐变以 VerticesPerRow 描述规则网格；这里不作 Coons 曲面插值，
/// 而是按行拆成相邻三角形（每格两个三角形）后同样以 Type 4 写出——视觉为逐三角线性插值，
/// 与 Java 侧「PDF 写出未实现」相比是净增强，与 Go 的 mesh 语义同族。
/// </para>
/// </summary>
internal static class OwnPdfGouraud
{
    /// <summary>
    /// 若颜色挂接 GouraudShd/LaGouraudShd，登记 Shading Pattern 并返回资源名；否则 null。
    /// </summary>
    public static string? TryCreatePattern(NativePdfCanvas canvas, CT_Color? color, ResourceManage resMgt)
    {
        if (color is null) return null;
        try
        {
            CT_GouraudShd? shd = color.GetGouraudShd();
            if (shd is null && color.Element.Elements().Any(e => e.Name.LocalName == "LaGouraudShd"))
            {
                var e = color.Element.Elements().First(x => x.Name.LocalName == "LaGouraudShd");
                shd = new CT_LaGouraudShd(e);
            }
            if (shd is null) return null;
            return Create(canvas, shd, resMgt);
        }
        catch { return null; }
    }

    private static string? Create(NativePdfCanvas canvas, CT_GouraudShd shd, ResourceManage resMgt)
    {
        var points = ExpandPoints(shd);
        if (points.Count < 3) return null;

        // 坐标范围（PDF 绝对 pt），用于 /Decode
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        var vertices = new List<(double x, double y, double r, double g, double b, int flag)>();
        foreach (var p in points)
        {
            if (p.X is null || p.Y is null || p.Color is null) continue;
            var pdf = canvas.ToPdf(p.X.Value, p.Y.Value);
            var rgb = OwnPdfColorUtil.ToRgb(p.Color, resMgt);
            minX = Math.Min(minX, pdf.x); maxX = Math.Max(maxX, pdf.x);
            minY = Math.Min(minY, pdf.y); maxY = Math.Max(maxY, pdf.y);
            vertices.Add((pdf.x, pdf.y, rgb.r, rgb.g, rgb.b, (int)(p.EdgeFlag ?? EdgeFlag.Flag0)));
        }
        if (vertices.Count < 3 || minX >= maxX || minY >= maxY) return null;

        // 每顶点 8 字节：flag(1) + x(2) + y(2) + r(1) + g(1) + b(1)
        var data = new byte[vertices.Count * 8];
        int off = 0;
        foreach (var v in vertices)
        {
            data[off++] = (byte)v.flag;
            WriteU16(data, ref off, Quantize(v.x, minX, maxX));
            WriteU16(data, ref off, Quantize(v.y, minY, maxY));
            data[off++] = (byte)Math.Clamp((int)Math.Round(v.r * 255), 0, 255);
            data[off++] = (byte)Math.Clamp((int)Math.Round(v.g * 255), 0, 255);
            data[off++] = (byte)Math.Clamp((int)Math.Round(v.b * 255), 0, 255);
        }

        var identity = new PdfDictionary()
            .Set("FunctionType", 2)
            .Set("Domain", new[] { 0.0, 1.0 })
            .Set("C0", new[] { 0.0, 0.0, 0.0 })
            .Set("C1", new[] { 1.0, 1.0, 1.0 })
            .Set("N", 1.0);
        var fnRef = canvas.Document.Add(identity);

        var shading = new PdfDictionary()
            .Set("ShadingType", 4)
            .Set("ColorSpace", "DeviceRGB")
            .Set("BitsPerCoordinate", 16)
            .Set("BitsPerComponent", 8)
            .Set("BitsPerFlag", 8)
            .Set("Decode", new[] { minX, maxX, minY, maxY, 0.0, 1.0, 0.0, 1.0, 0.0, 1.0 })
            .Set("Function", fnRef);
        // 颜色分量已在数据流里直接编码为 0..255，identity 函数把 /Decode 的 0..1 映射回 0..1
        var stream = new PdfStream(data, shading);
        var shadingRef = canvas.Document.Add(stream);
        return canvas.RegisterShadingPattern(shadingRef, "gouraud:" + DedupKey(shd, canvas));
    }

    /// <summary>展开网格渐变为三角形顶点序列（保留 EdgeFlag）。</summary>
    private static List<Point> ExpandPoints(CT_GouraudShd shd)
    {
        var src = shd.GetPoints();
        if (shd is not CT_LaGouraudShd lattice || lattice.VerticesPerRow is not int cols || cols < 2)
            return src;
        // 格点：每行 cols 个点；每格拆成两个三角形（v00,v10,v11 与 v00,v11,v01），
        // 按 PDF Type 4 的 EdgeFlag 约定给每个顶点打标志。
        var result = new List<Point>();
        int rows = src.Count / cols;
        for (int r = 0; r < rows - 1; r++)
        for (int c = 0; c < cols - 1; c++)
        {
            var v00 = src[r * cols + c];
            var v10 = src[r * cols + c + 1];
            var v01 = src[(r + 1) * cols + c];
            var v11 = src[(r + 1) * cols + c + 1];
            AddTriangle(result, v00, v10, v11);
            AddTriangle(result, v00, v11, v01);
        }
        return result;
    }

    private static void AddTriangle(List<Point> target, Point a, Point b, Point c)
    {
        // PDF Type 4: flag 0 = 新三角形, 1 = 接当前三角形 vbc 边, 2 = 接 vac 边。
        // 这里每个三角形独立闭合（0,0,0），最稳妥，PDF 阅读器按每三点成一组处理。
        target.Add(CloneWithFlag(a, EdgeFlag.Flag0));
        target.Add(CloneWithFlag(b, EdgeFlag.Flag0));
        target.Add(CloneWithFlag(c, EdgeFlag.Flag0));
    }

    private static Point CloneWithFlag(Point src, EdgeFlag flag) =>
        new Point().SetX(src.X!.Value).SetY(src.Y!.Value).SetColor(src.Color!).SetEdgeFlag(flag);

    private static int Quantize(double v, double min, double max) =>
        (int)Math.Clamp(Math.Round((v - min) / (max - min) * 65535), 0, 65535);

    private static void WriteU16(byte[] buffer, ref int offset, int value)
    {
        buffer[offset++] = (byte)((value >> 8) & 0xFF);
        buffer[offset++] = (byte)(value & 0xFF);
    }

    private static string DedupKey(CT_GouraudShd shd, NativePdfCanvas canvas)
    {
        var pts = shd.GetPoints();
        var sb = new System.Text.StringBuilder();
        foreach (var p in pts)
            sb.Append(p.X).Append(',').Append(p.Y).Append(':').Append(p.EdgeFlag).Append(';');
        return sb.ToString();
    }
}
