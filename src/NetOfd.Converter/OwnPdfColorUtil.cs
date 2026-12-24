using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>把 OFD 颜色转换为 PDF RGB（0~1），复用纯托管 OfdColorUtil.ToRasterColor 解析。</summary>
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
            var fb = new RasterColor(
                (byte)(fallback.r * 255), (byte)(fallback.g * 255), (byte)(fallback.b * 255), 255);
            var c = OfdColorUtil.ToRasterColor(src, fb, resMgt);
            return (c.R / 255.0, c.G / 255.0, c.B / 255.0);
        }
        catch { return fallback; }
    }
}
