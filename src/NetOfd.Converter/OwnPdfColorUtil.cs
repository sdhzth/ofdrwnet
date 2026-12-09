using NetOfd.Core.PageDescription.Color;
using NetOfd.Reader;
using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>把 OFD 颜色转换为 PDF RGB（0~1），复用既有 OfdColorUtil 的解析能力。</summary>
internal static class OwnPdfColorUtil
{
    public static (double r, double g, double b) ToRgb(CT_Color? src, ResourceManage resMgt)
        => ToRgb(src, resMgt, (0, 0, 0));

    public static (double r, double g, double b) ToRgb(CT_Color? src, ResourceManage resMgt,
        (double r, double g, double b) fallback)
    {
        if (src is null) return fallback;
        try
        {
            var fb = new SKColor((byte)(fallback.r * 255), (byte)(fallback.g * 255), (byte)(fallback.b * 255), 255);
            var c = OfdColorUtil.ToSKColor(src, fb, resMgt);
            return (c.Red / 255.0, c.Green / 255.0, c.Blue / 255.0);
        }
        catch { return fallback; }
    }
}
