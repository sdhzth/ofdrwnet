using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管 OFD 颜色解析（零 SkiaSharp），返回后端无关的 <see cref="RasterColor"/>。
/// <para>与 <see cref="OfdColorUtil"/> 的 SKColor 版本逐项等价（含 #hex / 空格逗号分隔 1/3/4 通道 /
/// CMYK→RGB / 颜色空间与调色板 / 颜色空间感知渐变 / CMYK 源空间插值 / ICC 变换），
/// 供托管编译器、托管 PDF/SVG 导出器等不依赖 SkiaSharp 的链路使用。</para>
/// </summary>
public static class ManagedColorUtil
{
    /// <summary>解析 CT_Color，失败回退 fallback。</summary>
    public static RasterColor ToColor(CT_Color? color, RasterColor fallback)
    {
        if (color is null) return fallback;
        var value = color.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            var seg = FirstSegmentColor(color);
            if (seg is not null) return ToColor(seg, fallback);
            return fallback;
        }
        value = value.Trim();
        if (value.StartsWith("#", StringComparison.Ordinal))
            return ParseHex(value) is { } hex ? WithAlpha(hex, color.Alpha) : fallback;

        var parts = value
            .Split(new[] { ' ', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(STBase.ToDouble)
            .ToArray();
        byte alpha = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;
        switch (parts.Length)
        {
            case 1:
                byte g = Clamp(parts[0]);
                return new RasterColor(g, g, g, alpha);
            case 3:
                return new RasterColor(Clamp(parts[0]), Clamp(parts[1]), Clamp(parts[2]), alpha);
            case >= 4:
                double c = parts[0] / 255.0, m = parts[1] / 255.0,
                           y = parts[2] / 255.0, k = parts[3] / 255.0;
                return new RasterColor(
                    Clamp(255 * (1 - c) * (1 - k)),
                    Clamp(255 * (1 - m) * (1 - k)),
                    Clamp(255 * (1 - y) * (1 - k)), alpha);
            default:
                return fallback;
        }
    }

    /// <summary>颜色空间感知解析。</summary>
    public static RasterColor ToColor(CT_Color? color, RasterColor fallback, ResourceManage? resMgt)
    {
        if (color is null) return fallback;
        if (color.ColorSpace is not null || color.Index is not null)
        {
            var rgb = ColorConvert.Rgb(resMgt, color);
            if (rgb is not null)
            {
                byte alpha = color.Alpha.HasValue ? Clamp(color.Alpha.Value) : (byte)255;
                return new RasterColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], alpha);
            }
        }
        return ToColor(color, fallback);
    }

    /// <summary>尝试解析颜色，失败（无可解析值）返回 null。</summary>
    public static RasterColor? ToColorOrNull(CT_Color? color)
    {
        if (color is null) return null;
        if (string.IsNullOrWhiteSpace(color.Value)) return null;
        var c = ToColor(color, Transparent);
        return c == Transparent ? null : c;
    }

    /// <summary>颜色空间感知的尝试解析。</summary>
    public static RasterColor? ToColorOrNull(CT_Color? color, ResourceManage? resMgt)
    {
        if (color is null) return null;
        if (string.IsNullOrWhiteSpace(color.Value)) return null;
        var c = ToColor(color, Transparent, resMgt);
        return c == Transparent ? null : c;
    }

    public static readonly RasterColor Transparent = new(0, 0, 0, 0);
    public static readonly RasterColor Black = new(0, 0, 0, 255);

    // ── 渐变色标（含 CMYK 源空间密集插值 / ICC） ─────────────────────
    /// <summary>
    /// 构造渐变色标，语义与 OfdColorUtil.BuildColorStops 一致。
    /// </summary>
    public static (RasterColor[] Colors, double[] Positions) BuildColorStops(
        List<Segment> segments, ResourceManage? resMgt)
    {
        if (segments.Count == 0) return (Array.Empty<RasterColor>(), Array.Empty<double>());
        var rawPos = new double[segments.Count];
        for (int i = 0; i < segments.Count; i++)
            rawPos[i] = segments[i].Position.HasValue
                ? Math.Max(0, Math.Min(1, segments[i].Position!.Value))
                : (double)i / Math.Max(1, segments.Count - 1);
        var colors = new List<RasterColor>(segments.Count);
        var pos = new List<double>(segments.Count);
        for (int i = 0; i < segments.Count; i++)
        {
            var c = segments[i].Color;
            colors.Add(ToColor(c, Black, resMgt));
            pos.Add(rawPos[i]);
            if (i + 1 < segments.Count && rawPos[i] < rawPos[i + 1])
            {
                var next = segments[i + 1].Color;
                double[] left = Array.Empty<double>(), right = Array.Empty<double>();
                var hasCmyk = OfdColorUtil.TryGetCmyk(c, resMgt, out left) &&
                              OfdColorUtil.TryGetCmyk(next, resMgt, out right);
                var hasIccCmyk = !hasCmyk &&
                    OfdColorUtil.TryGetCmykComponents(c, resMgt, out left) &&
                    OfdColorUtil.TryGetCmykComponents(next, resMgt, out right) &&
                    OfdColorUtil.TryIccCmykToRgb(c, resMgt, 0, 0, 0, 0, out _);
                if (hasCmyk || hasIccCmyk)
                    foreach (var (t, rgb) in InterpolateCmyk(left, right, hasIccCmyk ? c : null, resMgt))
                    {
                        colors.Add(rgb);
                        pos.Add(rawPos[i] + (rawPos[i + 1] - rawPos[i]) * t);
                    }
            }
        }
        return (colors.ToArray(), pos.ToArray());
    }

    private static List<(double t, RasterColor rgb)> InterpolateCmyk(double[] left, double[] right,
        CT_Color? color = null, ResourceManage? resMgt = null)
    {
        var result = new List<(double, RasterColor)>();
        var positions = new SortedSet<double> { 0d, 1d };
        double maxDelta = 0;
        for (int ch = 0; ch < 3; ch++)
        {
            double first = left[ch] + left[3];
            double last = right[ch] + right[3];
            double delta = last - first;
            maxDelta = Math.Max(maxDelta, 2 * Math.Abs(delta));
            if (Math.Abs(delta) > 1e-12)
            {
                double cut = (1 - first) / delta;
                if (cut > 0 && cut < 1) positions.Add(cut);
            }
        }
        double density = Math.Sqrt(Math.Max(maxDelta, 1e-9) * 255.0 / 2.0);
        var arr = positions.ToArray();
        for (int i = 1; i < arr.Length; i++)
        {
            double a = arr[i - 1], b = arr[i];
            int steps = Math.Max(1, (int)Math.Ceiling((b - a) * density));
            for (int s = 1; s < steps; s++)
            {
                double t = a + (b - a) * s / steps;
                var comp = new double[4];
                for (int ch = 0; ch < 4; ch++) comp[ch] = left[ch] * (1 - t) + right[ch] * t;
                int[] rgb;
                if (color is not null && OfdColorUtil.TryIccCmykToRgb(color, resMgt, comp[0], comp[1], comp[2], comp[3], out var iccRgb))
                    rgb = iccRgb;
                else
                    rgb = ColorConvert.CmykToRgb(
                        (int)Math.Round(comp[0] * 255), (int)Math.Round(comp[1] * 255),
                        (int)Math.Round(comp[2] * 255), (int)Math.Round(comp[3] * 255));
                result.Add((t, new RasterColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], 255)));
            }
        }
        return result;
    }

    private static RasterColor? ParseHex(string value)
    {
        // 对齐 SKColor.Parse：#RGB / #ARGB / #RRGGBB / #AARRGGBB
        var h = value.AsSpan(1);
        try
        {
            uint v;
            if (h.Length == 3)
            {
                v = uint.Parse(h.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint r = (v >> 8) & 0xF, g = (v >> 4) & 0xF, b = v & 0xF;
                return new RasterColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
            }
            if (h.Length == 4)
            {
                v = uint.Parse(h.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                uint a = (v >> 12) & 0xF, r = (v >> 8) & 0xF, g = (v >> 4) & 0xF, b = v & 0xF;
                return new RasterColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
            }
            if (h.Length == 6 || h.Length == 8)
            {
                v = uint.Parse(h.ToString(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (h.Length == 6)
                    return new RasterColor((byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF), 255);
                return new RasterColor((byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF), (byte)((v >> 24) & 0xFF));
            }
        }
        catch { }
        return null;
    }

    private static RasterColor WithAlpha(RasterColor c, int? alpha)
        {
        if (!alpha.HasValue) return c;
        return new RasterColor(c.R, c.G, c.B, Clamp(alpha.Value));
    }

    private static byte Clamp(double v) =>
        (byte)Math.Max(0, Math.Min(255, (int)Math.Round(v)));

    private static CT_Color? FirstSegmentColor(CT_Color color)
    {
        var cluster = color.GetColorCluster();
        if (cluster is not CT_Shd shd) return null;
        var segs = shd.GetSegments();
        if (segs.Count == 0) return null;
        var segColor = segs[0].Color;
        return segColor is not null && !string.IsNullOrWhiteSpace(segColor.Value) ? segColor : null;
    }
}
