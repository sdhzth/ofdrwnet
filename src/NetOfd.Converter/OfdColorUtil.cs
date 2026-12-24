using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.Color.colorSpace;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using System.Globalization;

namespace NetOfd.Converter;

/// <summary>
/// OFD 颜色（CT_Color）到 SkiaSharp 颜色的转换工具。
/// 对应 Java: org.ofdrw.converter.ColorConvert
/// </summary>
public static class OfdColorUtil
{
    /// <summary>
    /// 纯托管颜色解析：CT_Color → RasterColor（RGBA8888），不依赖 SkiaSharp。
    /// 各调用方可据此转换为 SKColor / PDF RGB 等目标表示，保证单一真源。
    /// </summary>
    public static RasterColor ToRasterColor(CT_Color? color, RasterColor fallback, ResourceManage? resMgt = null)
    {
        if (color is null) return fallback;
        if (resMgt is not null && (color.ColorSpace is not null || color.Index is not null))
        {
            var rgb = ColorConvert.Rgb(resMgt, color);
            if (rgb is not null)
            {
                byte alpha = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;
                return new RasterColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], alpha);
            }
        }
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            var seg = FirstSegmentColor(color);
            return seg is null ? fallback : ToRasterColor(seg, fallback, resMgt);
        }
        value = value.Trim();
        if (value.StartsWith("#"))
            return ParseHex(value, fallback);

        var parts = value
            .Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(STBase.ToDouble)
            .ToArray();
        byte a = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;
        switch (parts.Length)
        {
            case 1: { byte g = Clamp(parts[0]); return new RasterColor(g, g, g, a); }
            case 3: return new RasterColor(Clamp(parts[0]), Clamp(parts[1]), Clamp(parts[2]), a);
            case >= 4:
                {
                    double c = parts[0] / 255.0, m = parts[1] / 255.0,
                           y = parts[2] / 255.0, k = parts[3] / 255.0;
                    return new RasterColor(
                        Clamp(255 * (1 - c) * (1 - k)), Clamp(255 * (1 - m) * (1 - k)),
                        Clamp(255 * (1 - y) * (1 - k)), a);
                }
            default: return fallback;
        }
    }

    /// <summary>解析 #RGB / #ARGB / #RRGGBB / #AARRGGBB（与 SKColor.Parse 语义一致）。</summary>
    private static RasterColor ParseHex(string value, RasterColor fallback)
    {
        string h = value[1..];
        if (h.Length is not (3 or 4 or 6 or 8)) return fallback;
        foreach (char ch in h) if (!Uri.IsHexDigit(ch)) return fallback;
        if (h.Length == 3) h = string.Concat(h.Select(c => $"{c}{c}"));
        else if (h.Length == 4)
            h = string.Concat(h.Select(c => $"{c}{c}"));
        if (h.Length == 6) return new RasterColor(
            Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16),
            Convert.ToByte(h[4..6], 16), 255);
        // 8 位 AARRGGBB（SKColor.Parse 的 #AARRGGBB 语义）
        return new RasterColor(Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16),
            Convert.ToByte(h[6..8], 16), Convert.ToByte(h[..2], 16));
    }

    /// <summary>
    /// 将 CT_Color 转换为 SKColor。
    /// <paramref name="fallback"/> 在 color 为 null 或无法解析时使用。
    /// <para>当颜色值为空但挂接渐变底纹时，取首个颜色段近似（对齐 Java PdfboxMaker 行为）。</para>
    /// </summary>
    public static SKColor ToSKColor(CT_Color? color, SKColor fallback)
    {
        if (color is null) return fallback;
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            var seg = FirstSegmentColor(color);
            if (seg is not null) return ToSKColor(seg, fallback);
            return fallback;
        }

        value = value.Trim();
        if (value.StartsWith("#"))
        {
            try { return SKColor.Parse(value); }
            catch { return fallback; }
        }

        // 兼容空格或逗号分隔（本移植版写入器使用逗号分隔 "r,g,b"）
        var parts = value
            .Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(STBase.ToDouble)
            .ToArray();

        byte alpha = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;

        switch (parts.Length)
        {
            case 1: // 灰度
                {
                    byte g = Clamp(parts[0]);
                    return new SKColor(g, g, g, alpha);
                }
            case 3: // RGB
                return new SKColor(Clamp(parts[0]), Clamp(parts[1]), Clamp(parts[2]), alpha);
            case >= 4: // CMYK（0-255）
                {
                    double c = parts[0] / 255.0, m = parts[1] / 255.0,
                           y = parts[2] / 255.0, k = parts[3] / 255.0;
                    byte r = Clamp(255 * (1 - c) * (1 - k));
                    byte g = Clamp(255 * (1 - m) * (1 - k));
                    byte b = Clamp(255 * (1 - y) * (1 - k));
                    return new SKColor(r, g, b, alpha);
                }
            default:
                return fallback;
        }
    }

    /// <summary>
    /// 将 CT_Color 转换为 SKColor，优先按颜色空间（RGB/GRAY/CMYK）与调色板索引精确解析。
    /// 当颜色引用了 ColorSpace 或含 Index 时走 <see cref="ColorConvert"/>；
    /// 否则回退到 <see cref="ToSKColor(CT_Color?, SKColor)"/> 的行内解析（#hex / 十进制 1/3/4 通道）。
    /// </summary>
    /// <param name="color">颜色定义</param>
    /// <param name="fallback">解析失败时的兜底色</param>
    /// <param name="resMgt">资源管理器（解析 ColorSpace 引用 / 调色板；可为 null）</param>
    public static SKColor ToSKColor(CT_Color? color, SKColor fallback, ResourceManage? resMgt)
    {
        if (color is null) return fallback;
        if (color.ColorSpace is not null || color.Index is not null)
        {
            var rgb = ColorConvert.Rgb(resMgt, color);
            if (rgb is not null)
            {
                byte alpha = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;
                return new SKColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], alpha);
            }
        }
        return ToSKColor(color, fallback);
    }

    /// <summary>尝试解析颜色，失败返回 null（用于 Fill 等“无填充”语义）。</summary>
    public static SKColor? ToSKColorOrNull(CT_Color? color)
    {
        if (color is null) return null;
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value)) return null;
        // 若解析后等于兜底值且本就为 null，则视为无颜色
        var c = ToSKColor(color, SKColors.Transparent);
        return c == SKColors.Transparent ? null : c;
    }

    /// <summary>
    /// 尝试解析颜色（颜色空间感知版），失败返回 null。
    /// 详见 <see cref="ToSKColor(CT_Color?, SKColor, ResourceManage?)"/>。
    /// </summary>
    public static SKColor? ToSKColorOrNull(CT_Color? color, ResourceManage? resMgt)
    {
        if (color is null) return null;
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var c = ToSKColor(color, SKColors.Transparent, resMgt);
        return c == SKColors.Transparent ? null : c;
    }

    private static byte Clamp(double v) =>
        (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v)));

    // ── 渐变底纹着色器（AxialShd / RadialShd）────────────────────

    /// <summary>
    /// 若 <paramref name="color"/> 挂接渐变底纹（AxialShd / RadialShd），创建对应的
    /// SkiaSharp 渐变着色器；否则返回 null（调用方回退纯色）。
    /// </summary>
    /// <param name="color">待解析的图元颜色（可为 null）。</param>
    /// <param name="resMgt">资源管理器，用于解析渐变中引用的资源。</param>
    /// <param name="boundary">图元 Boundary（可为 null）。着色器坐标按 OFD 规范属于图元局部坐标系，
    /// 渲染矩阵为 <c>Scale(PPM)·Translate(Boundary)·CTM</c>，故此处需将绝对坐标减去 Boundary 偏移，
    /// 使其与相对化后的 AbbreviatedData 路径处于同一局部坐标系（否则渐变会被 Boundary 重复平移）。</param>
    public static SKShader? TryCreateShader(CT_Color? color, ResourceManage? resMgt, STBox? boundary = null)
    {
        if (color is null) return null;

        var axial = color.GetAxialShd();
        if (axial is not null)
            return CreateAxialShader(axial, resMgt, boundary);

        var radial = color.GetRadialShd();
        if (radial is not null)
            return CreateRadialShader(radial, resMgt, boundary);

        return null;
    }

    /// <summary>轴向渐变（线性）着色器。颜色沿 StartPoint→EndPoint 轴线渐变。</summary>
    private static SKShader? CreateAxialShader(CT_AxialShd shd, ResourceManage? resMgt, STBox? boundary = null)
    {
        var segments = shd.GetSegments();
        if (segments.Count == 0) return null;
        var start = shd.StartPoint;
        var end = shd.EndPoint;
        if (start is null || end is null) return null;
        if (Math.Abs(end.X - start.X) < 1e-9 && Math.Abs(end.Y - start.Y) < 1e-9) return null; // 零长度轴线

        var (colors, positions) = BuildColorStops(segments, resMgt);
        if (colors.Length == 0) return null;

        double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;
        var tileMode = MapTileMode(shd.MapType);
        return SKShader.CreateLinearGradient(
            new SKPoint((float)(start.X - ox), (float)(start.Y - oy)),
            new SKPoint((float)(end.X - ox), (float)(end.Y - oy)),
            colors, positions, tileMode);
    }

    /// <summary>
    /// 径向渐变着色器。
    /// <para>OFD 的 RadialShd 从起始椭圆（圆心 StartPoint，半径 StartRadius）渐变到结束椭圆
    /// （圆心 EndPoint，半径 EndRadius），且圆心可能不同 —— Skia 用双圆圆锥渐变
    /// （TwoPointConical）表达最贴切。椭圆离心率 Eccentricity 非 0 或圆心重合时退化为
    /// 单圆心径向渐变近似（Java ofdrw 同样仅近似处理）。</para>
    /// </summary>
    private static SKShader? CreateRadialShader(CT_RadialShd shd, ResourceManage? resMgt, STBox? boundary = null)
    {
        var segments = shd.GetSegments();
        if (segments.Count == 0) return null;
        var start = shd.StartPoint;
        var end = shd.EndPoint;
        if (start is null || end is null) return null;

        var (colors, positions) = BuildColorStops(segments, resMgt);
        if (colors.Length == 0) return null;

        var tileMode = MapTileMode(shd.MapType);
        float sr = (float)shd.StartRadius;
        float er = (float)shd.EndRadius;

        // 两端半径相同且圆心相同 → 退化为无渐变，返回 null 让调用方回退
        bool sameCenter = Math.Abs(end.X - start.X) < 1e-9 && Math.Abs(end.Y - start.Y) < 1e-9;
        if (sameCenter && Math.Abs(er - sr) < 1e-9 && colors.Length > 1)
            return null;

        // 着色器坐标减 Boundary 偏移，与相对化路径处于同一局部坐标系（详见 TryCreateShader）
        double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;
        var sPt = new SKPoint((float)(start.X - ox), (float)(start.Y - oy));
        var ePt = new SKPoint((float)(end.X - ox), (float)(end.Y - oy));

        try
        {
            // 双圆心两圆圆锥渐变：精确表达 OFD 的“起始圆→结束圆”径向渐变语义
            return SKShader.CreateTwoPointConicalGradient(sPt, sr, ePt, er, colors, positions, tileMode);
        }
        catch
        {
            // 参数不合法（如 start 圆内含 end 圆等极端情形）时退化为单圆心径向渐变
            return SKShader.CreateRadialGradient(ePt, Math.Max(er, sr), colors, positions, tileMode);
        }
    }

    /// <summary>把段列表转换为 SkiaSharp 需要的颜色数组与位置数组（0..1）。</summary>
    /// <remarks>
    /// P0-3：对“两端均为无 ICC Profile 的 CMYK”段对，在 <b>CMYK 源空间</b>插值出密集中间色标，
    /// 避免 Skia 在 RGB 空间直接线性插值导致的色偏（对齐 Go ofdgo 的 cmykGradientStops）。
    /// RGB / GRAY / 带 ICC 的 CMYK 段保持原样（每端点仍走 <see cref="ToSKColor(CT_Color?, SKColor, ResourceManage?)"/>）。
    /// </remarks>
    private static (SKColor[] colors, float[] positions) BuildColorStops(List<Segment> segments, ResourceManage? resMgt)
    {
        if (segments.Count == 0) return (Array.Empty<SKColor>(), Array.Empty<float>());

        // 先算出每个段的原始位置（缺省按等距）
        var rawPos = new double[segments.Count];
        for (int i = 0; i < segments.Count; i++)
            rawPos[i] = segments[i].Position.HasValue
                ? Math.Max(0, Math.Min(1, segments[i].Position!.Value))
                : (double)i / Math.Max(1, segments.Count - 1);

        var colors = new List<SKColor>(segments.Count);
        var pos = new List<float>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            var c = segments[i].Color;
            colors.Add(ToSKColor(c, SKColors.Black, resMgt));
            pos.Add((float)rawPos[i]);

            // 当前段与下一段均为 CMYK（且无 ICC）→ 用源空间插值出的中间色标填充区间
            if (i + 1 < segments.Count && rawPos[i] < rawPos[i + 1])
            {
                var next = segments[i + 1].Color;
                // 带 ICC 的 CMYK 同样要做源空间插值：每个采样点经 ICC 变换到 sRGB。
                double[] left = Array.Empty<double>(), right = Array.Empty<double>();
                var hasCmyk = TryGetCmyk(c, resMgt, out left) &&
                              TryGetCmyk(next, resMgt, out right);
                var hasIccCmyk = !hasCmyk &&
                    TryGetCmykComponents(c, resMgt, out left) &&
                    TryGetCmykComponents(next, resMgt, out right) &&
                    TryIccCmykToRgb(c, resMgt, 0, 0, 0, 0, out _);
                if (hasCmyk || hasIccCmyk)
                {
                    foreach (var (t, rgb) in InterpolateCmyk(left, right, hasIccCmyk ? c : null, resMgt))
                    {
                        colors.Add(rgb);
                        pos.Add((float)(rawPos[i] + (rawPos[i + 1] - rawPos[i]) * t));
                    }
                }
            }
        }
        return (colors.ToArray(), pos.ToArray());
    }

    /// <summary>
    /// 若颜色为“无 ICC Profile 的 CMYK”（显式 ColorSpace 引用 CMYK 或按 4 通道行内值推断），
    /// 提取其归一化分量 [C,M,Y,K]（0..1）。
    /// </summary>
    internal static bool TryGetCmyk(CT_Color? color, ResourceManage? resMgt, out double[] components)
    {
        components = Array.Empty<double>();
        if (color is null) return false;
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value)) return false; // 调色板索引/渐变簇等复杂情形不走此路径

        // 显式引用颜色空间：必须 CMYK 且无 ICC（有 ICC 应由色彩引擎转换，不适用本简化插值）
        if (color.ColorSpace is not null && resMgt is not null)
        {
            var cs = resMgt.GetColorSpace(color.ColorSpace);
            if (cs is null) return false;
            if (cs.Type != OFDColorSpaceType.CMYK) return false;
            if (!string.IsNullOrWhiteSpace(cs.Profile)) return false;
        }
        var parts = value.Trim()
            .Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(STBase.ToDouble).ToArray();
        if (parts.Length < 4) return false; // 非 CMYK（RGB/灰度）不插值
        components = parts.Take(4).Select(v => Math.Max(0, Math.Min(1, v / 255.0))).ToArray();
        return true;
    }

    /// <summary>与 <see cref="TryGetCmyk"/> 相同提取 CMYK 分量，但**不**排除带 ICC 的颜色（供 ICC 插值路径使用）。</summary>
    internal static bool TryGetCmykComponents(CT_Color? color, ResourceManage? resMgt, out double[] components)
    {
        components = Array.Empty<double>();
        if (color is null || string.IsNullOrWhiteSpace(color.Value)) return false;
        if (color.ColorSpace is not null && resMgt is not null)
        {
            var cs = resMgt.GetColorSpace(color.ColorSpace);
            if (cs is null || cs.Type != OFDColorSpaceType.CMYK) return false;
        }
        var parts = color.Value.Trim()
            .Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(STBase.ToDouble).ToArray();
        if (parts.Length < 4) return false;
        components = parts.Take(4).Select(v => Math.Max(0, Math.Min(1, v / 255.0))).ToArray();
        return true;
    }

    /// <summary>
    /// 用 ICC profile 把 CMYK（0..255）转 sRGB；无 ICC / 不支持时返回 false。
    /// <para>供渐变插值 / Gouraud 细分在"带 ICC 的 CMYK"场景替代 DeviceCMYK 公式。</para>
    /// </summary>
    internal static bool TryIccCmykToRgb(CT_Color? color, ResourceManage? resMgt,
        double c, double m, double y, double k, out int[] rgb)
    {
        rgb = new[] { 0, 0, 0 };
        if (color?.ColorSpace is null || resMgt is null) return false;
        var cs = resMgt.GetColorSpace(color.ColorSpace);
        if (cs is null || string.IsNullOrWhiteSpace(cs.Profile)) return false;
        var bytes = resMgt.GetColorSpaceProfileBytes(color.ColorSpace);
        if (bytes is null) return false;
        return Icc.IccTransformCache.TryCmykToRgb(bytes,
            (int)Math.Round(Math.Clamp(c, 0, 1) * 255),
            (int)Math.Round(Math.Clamp(m, 0, 1) * 255),
            (int)Math.Round(Math.Clamp(y, 0, 1) * 255),
            (int)Math.Round(Math.Clamp(k, 0, 1) * 255), out rgb);
    }

    /// <summary>
    /// 在 CMYK 源空间插值两端点，返回需要插入的中间色标 (t, 显示色)。
    /// <para>
    /// 对齐 Go <c>cmykGradientStops</c>：在 C+K / M+K / Y+K 的加黑截断点处分段，
    /// 采样密度使预乘插值误差控制在约 1/4 灰阶内（≤64 级）。端点 t=0/1 不包含（调用方已添加）。
    /// 每采样点的 CMYK 先转 RGB（沿用 <see cref="ColorConvert.CmykToRgb"/> 公式），再由 Skia 常规插值。
    /// </para>
    /// </summary>
    private static List<(double t, SKColor rgb)> InterpolateCmyk(double[] left, double[] right,
        CT_Color? color = null, ResourceManage? resMgt = null)
    {
        var result = new List<(double, SKColor)>();
        // 归一化分量 [C,M,Y,K]；加黑后通道值 = C+K 等
        var positions = new SortedSet<double> { 0d, 1d };
        double maxDelta = 0;
        for (int ch = 0; ch < 3; ch++)
        {
            double first = left[ch] + left[3];
            double last = right[ch] + right[3];
            double delta = last - first;
            maxDelta = Math.Max(maxDelta, 2 * Math.Abs(delta)); // alpha 均为 1 的界
            if (Math.Abs(delta) > 1e-12)
            {
                double cut = (1 - first) / delta; // 加黑截断（该通道达到 1 的位置）
                if (cut > 0 && cut < 1) positions.Add(cut);
            }
        }
        // 采样密度：误差 ≤ 1/4 灰阶 → steps ≈ ceil(段长 × sqrt(maxDelta*255/2))
        double density = Math.Sqrt(Math.Max(maxDelta, 1e-9) * 255.0 / 2.0);
        var arr = positions.ToArray();
        for (int i = 1; i < arr.Length; i++)
        {
            double a = arr[i - 1], b = arr[i];
            int steps = Math.Max(1, (int)Math.Ceiling((b - a) * density));
            for (int s = 1; s < steps; s++) // s<steps：不含下一段起点，避免重复
            {
                double t = a + (b - a) * s / steps;
                var comp = new double[4];
                for (int ch = 0; ch < 4; ch++) comp[ch] = left[ch] * (1 - t) + right[ch] * t;
                int[] rgb;
                if (color is not null && TryIccCmykToRgb(color, resMgt, comp[0], comp[1], comp[2], comp[3], out var iccRgb))
                    rgb = iccRgb;
                else
                    rgb = ColorConvert.CmykToRgb(
                        (int)Math.Round(comp[0] * 255), (int)Math.Round(comp[1] * 255),
                        (int)Math.Round(comp[2] * 255), (int)Math.Round(comp[3] * 255));
                result.Add((t, new SKColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], 255)));
            }
        }
        return result;
    }

    /// <summary>MapType → SkiaSharp 平铺模式（Direct → Clamp 延展两端色）。</summary>
    private static SKShaderTileMode MapTileMode(MapType mapType) => mapType switch
    {
        MapType.Repeat => SKShaderTileMode.Repeat,
        MapType.Reflect => SKShaderTileMode.Mirror,
        _ => SKShaderTileMode.Clamp,
    };

    /// <summary>取渐变首个颜色段（对齐 Java PdfboxMaker 仅用首段颜色的近似策略）。</summary>
    private static CT_Color? FirstSegmentColor(CT_Color color)
    {
        var cluster = color.GetColorCluster();
        if (cluster is not CT_Shd shd) return null;
        var segs = shd.GetSegments();
        if (segs.Count == 0) return null;
        var segColor = segs[0].Color;
        // 防递归：段颜色自身又为空且带渐变时不再下钻，视为无色
        return segColor is not null && !string.IsNullOrWhiteSpace(segColor.Value) ? segColor : null;
    }
}
