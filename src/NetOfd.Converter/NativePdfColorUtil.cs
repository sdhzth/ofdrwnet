using NetOfd.Core.PageDescription.Color;
using NetOfd.Reader;
using PdfSharp.Drawing;
using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>把 OFD 颜色（含资源引用、灰度/CMYK）转换为 PdfSharp 颜色，并施加透明度。</summary>
internal static class NativePdfColorUtil
{
    public static XColor ToXColor(CT_Color? src, XColor fallback, ResourceManage resMgt, double alpha)
    {
        SKColor c;
        try
        {
            var fb = new SKColor(fallback.R, fallback.G, fallback.B, (byte)255);
            c = src is not null ? OfdColorUtil.ToSKColor(src, fb, resMgt) : fb;
        }
        catch
        {
            c = new SKColor(fallback.R, fallback.G, fallback.B, (byte)255);
        }
        int a = (int)Math.Round(c.Alpha / 255.0 * alpha * 255);
        return XColor.FromArgb(Math.Clamp(a, 0, 255), c.Red, c.Green, c.Blue);
    }
}
