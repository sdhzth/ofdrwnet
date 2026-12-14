using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Reader;
using NetOfd.PdfWriter;
using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>OFD 图像 / 印章 → 自研 PDF Image XObject。</summary>
internal static class OwnPdfImageRenderer
{
    public static void Draw(NativePdfCanvas canvas, CTImage image, ResourceManage resMgt,
        double alpha, bool hasCtm)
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
            // OFD 规范：图像先归一化到单位正方形 (0,0)-(1,1)，由当前 CTM 映射
            DrawBytes(canvas, raw, 0, 0, 1, 1);
        }
        else
        {
            var b = image.Boundary;
            DrawBytes(canvas, raw, b?.TopLeftX ?? 0, b?.TopLeftY ?? 0,
                b?.Width ?? 0, b?.Height ?? 0);
        }
    }

    /// <summary>印章：按原图宽高比缩放并在 Boundary 内居中。</summary>
    public static void DrawStamp(NativePdfCanvas canvas, byte[] picture, STBox boundary,
        double ppm, string pictureType)
    {
        if (boundary.Width <= 0 || boundary.Height <= 0 || picture is null || picture.Length == 0) return;
        try
        {
            byte[] actual = picture;
            bool isVector = (picture.Length > 1 && picture[0] == 0x50 && picture[1] == 0x4B)
                || "ofd".Equals(pictureType, StringComparison.OrdinalIgnoreCase);
            if (isVector)
            {
                var png = RenderVectorStamp(picture, ppm);
                if (png is null) return;
                actual = png;
            }
            using var bitmap = SKBitmap.Decode(actual);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return;
            double scale = Math.Min(boundary.Width / bitmap.Width, boundary.Height / bitmap.Height);
            double dw = bitmap.Width * scale, dh = bitmap.Height * scale;
            double dx = boundary.TopLeftX + (boundary.Width - dw) / 2;
            double dy = boundary.TopLeftY + (boundary.Height - dh) / 2;
            DrawBytes(canvas, actual, dx, dy, dw, dh);
        }
        catch { /* 不支持的印章格式跳过 */ }
    }

    private static void DrawBytes(NativePdfCanvas canvas, byte[] picture,
        double x, double y, double w, double h)
    {
        if (picture is null || picture.Length == 0 || w <= 0 || h <= 0) return;
        try
        {
            // JPEG 直接以 DCTDecode 嵌入，避免解码成 RGBA 后体积膨胀 6~10 倍
            // （intro.ofd 图像原字节共 6.4MB，RGBA 重编码后 PDF 达 40MB）
            if (picture.Length > 3 && picture[0] == 0xFF && picture[1] == 0xD8 && picture[2] == 0xFF)
            {
                using var jpegBitmap = SKBitmap.Decode(picture);
                if (jpegBitmap is not null && jpegBitmap.Width > 0 && jpegBitmap.Height > 0)
                {
                    string jhash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture))[..24];
                    if (!canvas.ImageCache.TryGetValue(jhash, out var jcached))
                    {
                        var jref = PdfImageFactory.CreateJpeg(canvas.Document, picture, jpegBitmap.Width, jpegBitmap.Height);
                        jcached = (jref, "Im" + jhash);
                        canvas.ImageCache[jhash] = jcached;
                    }
                    canvas.Page.AddResource("XObject", jcached.Name, jcached.Reference);
                    DrawImageXObject(canvas, jcached.Name, x, y, w, h);
                    return;
                }
            }

            using var bitmap = SKBitmap.Decode(picture);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return;

            // 照片类 PNG/JPEGless 图：重编码为 JPEG（DCTDecode）。
            // 背景：地理/扫描类文档把照片存成 PNG（73MB 级），RGBA+Flate 后 PDF 体积爆炸
            // （实测 84MB OFD → 74.9MB PDF，其中 imgRGBA 68.5MB）；JPEG 质量 85 仅为其 1/5~1/10。
            if (IsPhotographic(bitmap))
            {
                using var image = SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 85);
                byte[] jpeg = encoded.ToArray();
                string jhash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(jpeg))[..24];
                if (!canvas.ImageCache.TryGetValue(jhash, out var jcached))
                {
                    var jref = PdfImageFactory.CreateJpeg(canvas.Document, jpeg, bitmap.Width, bitmap.Height);
                    jcached = (jref, "Im" + jhash);
                    canvas.ImageCache[jhash] = jcached;
                }
                canvas.Page.AddResource("XObject", jcached.Name, jcached.Reference);
                DrawImageXObject(canvas, jcached.Name, x, y, w, h);
                return;
            }

            // 非 JPEG 图像统一转成 RGBA8888：用 GCHandle 固定目标数组，ReadPixels 到目标 Pixmap
            var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            int rowBytes = info.RowBytes;
            var rgba = new byte[rowBytes * bitmap.Height];
            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(rgba, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                using var target = new SKPixmap(info, pinned.AddrOfPinnedObject(), rowBytes);
                using var sourcePixmap = bitmap.PeekPixels();
                if (sourcePixmap is null || !sourcePixmap.ReadPixels(target)) return;
            }
            finally { pinned.Free(); }
            RenderInto(canvas, rgba, bitmap.Width, bitmap.Height, x, y, w, h);
        }
        catch { /* 图像解码失败跳过 */ }
    }

    /// <summary>
    /// 判定是否照片类图像（适合 JPEG 有损编码）。
    /// <para>条件：无有效透明像素（JPEG 无法携带 alpha）、尺寸 ≥ 64px、采样网格上
    /// 量化颜色数 ≥ 256。图标/图表/截图类扁平图像保持 RGBA 无损路径。</para>
    /// </summary>
    internal static bool IsPhotographic(SKBitmap bitmap)
    {
        if (bitmap.Width < 64 || bitmap.Height < 64) return false;

        int step = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height) / 64);
        var colors = new HashSet<int>();
        int minY = bitmap.RowBytes / bitmap.Info.BytesPerPixel > 0 ? 0 : 0; // 逐像素访问经 PeekPixels
        using var pixmap = bitmap.PeekPixels();
        if (pixmap is null) return false;
        bool opaque = true;
        for (int y = 0; y < bitmap.Height; y += step)
        {
            for (int x = 0; x < bitmap.Width; x += step)
            {
                var c = pixmap.GetPixelColor(x, y);
                if (c.Alpha < 250) opaque = false;
                // 每通道量化到 5 位，抑制 JPEG/滤波噪声造成的伪多色
                colors.Add((c.Red >> 3 << 10) | (c.Green >> 3 << 5) | (c.Blue >> 3));
                if (colors.Count >= 256 && opaque) return true;
                if (!opaque) return false;
            }
        }
        return false;
    }

    private static void RenderInto(NativePdfCanvas canvas, byte[] rgba,
        int width, int height, double x, double y, double w, double h)
    {
        // 按图像字节去重：同一图像跨页只嵌入一次（intro.ofd 大量重复图像）
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rgba))[..24];
        if (!canvas.ImageCache.TryGetValue(hash, out var cached))
        {
            string newName = "Im" + hash;
            var newRef = PdfImageFactory.Create(canvas.Document, rgba, width, height);
            cached = (newRef, newName);
            canvas.ImageCache[hash] = cached;
        }
        // 每页资源字典都要登记该 XObject（PDF 页面资源是页级的）
        canvas.Page.AddResource("XObject", cached.Name, cached.Reference);
        DrawImageXObject(canvas, cached.Name, x, y, w, h);
    }

    private static void DrawImageXObject(NativePdfCanvas canvas, string name,
        double x, double y, double w, double h)
    {
        // PDF 图像绘制在单位正方形 [0,1]²（Y 向上），用 cm 映射到目标矩形。
        // 关键：经 canvas.ToPdf 取左上角与右下角的 PDF 坐标差作为实际尺寸，
        // 不能直接用 w*PPM——有 CTM 时 w=1 是「单位正方形」，实际尺寸由 CTM 决定。
        var (x0, yTop) = canvas.ToPdf(x, y);
        var (x1, yBottom) = canvas.ToPdf(x + w, y + h);
        double wpt = x1 - x0;
        double hpt = yTop - yBottom;
        if (wpt <= 0 || hpt <= 0) return;
        canvas.Content.Save();
        canvas.Content.Concat(wpt, 0, 0, hpt, x0, yBottom);
        canvas.Content.DrawXObject(name);
        canvas.Content.Restore();
    }

    private static byte[]? RenderVectorStamp(byte[] picture, double ppm)
    {
        try
        {
            using var ms = new MemoryStream(picture);
            using var reader = new OFDReader(ms);
            var page = reader.GetPage(0);
            if (page is null) return null;
            var (wmm, hmm) = PageSizeUtil.GetPageSize(reader, 0);
            // 4 倍超采样（单边封顶约 1500px）：宿主 PPM 下章体仅 ~85×57 px，印文小字模糊
            double factor = Math.Clamp(1500.0 / Math.Max(1.0, Math.Max(wmm, hmm) * ppm), 1.0, 4.0);
            var opts = new ConverterOptions { PPM = ppm * factor, Background = SKColors.Transparent };
            using var bmp = OfdPageRenderer.Render(page, reader.GetResourceManager(), wmm, hmm, opts);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
        catch { return null; }
    }
}
