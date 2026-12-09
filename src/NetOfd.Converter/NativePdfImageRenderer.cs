using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Reader;
using PdfSharp.Drawing;

namespace NetOfd.Converter;

/// <summary>OFD 图像 / 印章 → PdfSharp XImage。</summary>
internal static class NativePdfImageRenderer
{
    public static void Draw(XGraphics gfx, CTImage image, ResourceManage resMgt, double alpha, bool hasCtm)
    {
        if (image.ResourceID is null) return;
        var mm = resMgt.GetMultiMedia(image.ResourceID.Value);
        if (mm is null) return;
        byte[]? raw;
        try { raw = resMgt.GetImageData(mm); }
        catch { return; }
        if (raw is null || raw.Length == 0) return;

        if (hasCtm)
        {
            // OFD 规范：图像数据先归一化到单位正方形 (0,0)-(1,1)，
            // 再由 CTM 映射到容器坐标系（当前 gfx 矩阵已含 CTM）。
            DrawBytes(gfx, raw, 0, 0, 1, 1, alpha);
        }
        else
        {
            var b = image.Boundary;
            double x = b?.TopLeftX ?? 0, y = b?.TopLeftY ?? 0;
            double w = b?.Width ?? 0, h = b?.Height ?? 0;
            DrawBytes(gfx, raw, x, y, w, h, alpha);
        }
    }

    public static void DrawBytes(XGraphics gfx, byte[] picture, STBox boundary, double ppm)
        => DrawBytes(gfx, picture, boundary.TopLeftX * ppm, boundary.TopLeftY * ppm,
            boundary.Width * ppm, boundary.Height * ppm, 1.0);

    /// <summary>印章：按图像原始宽高比缩放并在 Boundary 内居中（对齐 OfdPageRenderer.DrawStamp）。</summary>
    public static void DrawStamp(XGraphics gfx, byte[] picture, STBox boundary, double ppm, string pictureType)
    {
        if (boundary.Width <= 0 || boundary.Height <= 0 || picture is null || picture.Length == 0) return;
        try
        {
            byte[] actual = picture;
            // GB/T 38540 矢量章（zip 迷你 OFD 包）→ 用 Skia 离屏渲染为透明 PNG
            bool isVector = (picture.Length > 1 && picture[0] == 0x50 && picture[1] == 0x4B)
                || "ofd".Equals(pictureType, StringComparison.OrdinalIgnoreCase);
            if (isVector)
            {
                var png = RenderVectorStamp(picture, ppm);
                if (png is null) return;
                actual = png;
            }

            using var probe = SkiaSharp.SKBitmap.Decode(actual);
            if (probe is null || probe.Width <= 0 || probe.Height <= 0) return;
            double scale = Math.Min(boundary.Width / probe.Width, boundary.Height / probe.Height);
            double dw = probe.Width * scale, dh = probe.Height * scale;
            double dx = boundary.TopLeftX + (boundary.Width - dw) / 2;
            double dy = boundary.TopLeftY + (boundary.Height - dh) / 2;
            using var ms = new MemoryStream(actual);
            using var img = XImage.FromStream(ms);
            gfx.DrawImage(img, (float)(dx * ppm), (float)(dy * ppm), (float)dw, (float)dh);
        }
        catch { /* 不支持的印章格式跳过 */ }
    }

    private static void DrawBytes(XGraphics gfx, byte[] picture,
        double x, double y, double w, double h, double alpha)
    {
        if (picture is null || picture.Length == 0) return;
        try
        {
            // 先用 Skia 解码校验：PdfSharp 对某些格式（JBIG2/EMF 等）会画出黑块
            using var probe = SkiaSharp.SKBitmap.Decode(picture);
            if (probe is null || probe.Width <= 0 || probe.Height <= 0) return;
            using var ms = new MemoryStream(picture);
            using var img = XImage.FromStream(ms);
            gfx.DrawImage(img, (float)x, (float)y, (float)Math.Max(0.001, w), (float)Math.Max(0.001, h));
        }
        catch
        {
            // 不支持的图像格式跳过，不中断整页
        }
    }

    /// <summary>矢量章（迷你 OFD 包）→ 透明 PNG，复用 OfdPageRenderer 的 Skia 渲染。</summary>
    private static byte[]? RenderVectorStamp(byte[] picture, double ppm)
    {
        try
        {
            using var ms = new MemoryStream(picture);
            using var reader = new NetOfd.Reader.OFDReader(ms);
            var page = reader.GetPage(0);
            if (page is null) return null;
            var (wmm, hmm) = PageSizeUtil.GetPageSize(reader, 0);
            var opts = new ConverterOptions { PPM = ppm, Background = SkiaSharp.SKColors.Transparent };
            using var bmp = OfdPageRenderer.Render(page, reader.GetResourceManager(), wmm, hmm, opts);
            using var img = SkiaSharp.SKImage.FromBitmap(bmp);
            using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
        catch { return null; }
    }

}
