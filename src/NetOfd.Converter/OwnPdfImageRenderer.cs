using System.Collections.Concurrent;
using NetOfd.Core.Rendering;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Reader;
using NetOfd.PdfWriter;
using NetOfd.Layout.Element.Canvas;

namespace NetOfd.Converter;

/// <summary>并行预编码结果：原图字节已转为可直接 DCTDecode 嵌入的 JPEG。</summary>
internal sealed record PreEncodedImage(byte[] Bytes, int Width, int Height);

/// <summary>OFD 图像 / 印章 → 自研 PDF Image XObject（纯托管，零 SkiaSharp）。</summary>
internal static class OwnPdfImageRenderer
{
    /// <summary>
    /// 导出前并行预编码全部图像资源（decode + 照片判定 + JPEG 编码）。
    /// 图像编码是纯 CPU、无共享状态，12 核并行可把串行 6.6s 压到接近 1s。
    /// <para>缓存 key = 原图字节 SHA256 前 24 位（内容寻址），保证去重语义与运行时一致。</para>
    /// </summary>
    internal static ConcurrentDictionary<string, PreEncodedImage> BuildParallelCache(
        ResourceManage resMgt, int maxDegree = 0)
    {
        var cache = new ConcurrentDictionary<string, PreEncodedImage>(StringComparer.Ordinal);
        var rawItems = new List<byte[]>();
        foreach (var mm in resMgt.GetMultiMediaMap().Values)
        {
            byte[]? raw;
            try { raw = resMgt.GetImageData(mm); }
            catch { continue; }
            if (raw is null || raw.Length == 0) continue;
            rawItems.Add(raw);
        }
        if (rawItems.Count == 0) return cache;

        if (maxDegree <= 0) maxDegree = Math.Max(1, Environment.ProcessorCount);
        Parallel.ForEach(rawItems,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegree },
            raw =>
            {
                string key = RawHash(raw);
                if (cache.ContainsKey(key)) return;
                try
                {
                    // JPEG 原图：直通，仅探测宽高
                    if (IsJpeg(raw))
                    {
                        var size = ImageSizeProbe.TryGetPixelSize(raw);
                        if (size is { Width: > 0, Height: > 0 })
                            cache[key] = new PreEncodedImage(raw, size.Value.Width, size.Value.Height);
                        return;
                    }
                    var bitmap = ManagedImageUtil.Decode(raw);
                    if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return;
                    if (!IsPhotographic(bitmap)) return; // 非照片走原路径（RGBA 无损）
                    int w = bitmap.Width, h = bitmap.Height;
                    byte[] encoded = ManagedJpegEncoder.Encode(bitmap, 0.85);
                    cache[key] = new PreEncodedImage(encoded, w, h);
                }
                catch { /* 解码失败：渲染时走原路径 */ }
            });
        return cache;
    }

    private static string RawHash(byte[] data) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))[..24];

    private static bool IsJpeg(byte[] data) =>
        data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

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

        // P1-P6：显式 ImageMask 引用 → 加载蒙版资源字节，作为 /SMask 挂到主图。
        // 与 Java ImageRendererImpl 一致：蒙版缺失时按无蒙版绘制（不破坏主图）。
        byte[]? maskRaw = null;
        if (image.ImageMask is { } maskRef)
        {
            try
            {
                var maskMm = resMgt.GetMultiMedia(maskRef);
                if (maskMm is not null) maskRaw = resMgt.GetImageData(maskMm);
            }
            catch { maskRaw = null; }
        }

        if (hasCtm)
        {
            // OFD 规范：图像先归一化到单位正方形 (0,0)-(1,1)，由当前 CTM 映射
            DrawBytes(canvas, raw, 0, 0, 1, 1, maskRaw);
        }
        else
        {
            var b = image.Boundary;
            DrawBytes(canvas, raw, b?.TopLeftX ?? 0, b?.TopLeftY ?? 0,
                b?.Width ?? 0, b?.Height ?? 0, maskRaw);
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
            var bitmap = ManagedImageUtil.Decode(actual);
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
        double x, double y, double w, double h, byte[]? maskRaw = null)
    {
        if (picture is null || picture.Length == 0 || w <= 0 || h <= 0) return;
        try
        {
            // P1-P6：显式 ImageMask → 主图与蒙版都解码为 RGBA，走 CreateWithMask
            // 生成带 /SMask 的 XObject（绕过 JPEG 直通/预编码快速路径，避免丢失蒙版）。
            if (maskRaw is not null && maskRaw.Length > 0)
            {
                var mainBmp = ManagedImageUtil.Decode(picture);
                var maskBmp = ManagedImageUtil.Decode(maskRaw);
                if (mainBmp is not null && maskBmp is not null && mainBmp.Width > 0 && mainBmp.Height > 0)
                {
                    int mw = mainBmp.Width, mh = mainBmp.Height;
                    var (mainRgba, maskRgba) = DecodePairToRgba(mainBmp, maskBmp, mw, mh);
                    if (mainRgba is not null && maskRgba is not null)
                    {
                        string mhash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mainRgba))[..24]
                            + "_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(maskRgba))[..24];
                        if (!canvas.ImageCache.TryGetValue(mhash, out var mcached))
                        {
                            var mref = PdfImageFactory.CreateWithMask(canvas.Document, mainRgba, maskRgba, mw, mh);
                            mcached = (mref, "Im" + mhash);
                            canvas.ImageCache[mhash] = mcached;
                        }
                        canvas.Page.AddResource("XObject", mcached.Name, mcached.Reference);
                        DrawImageXObject(canvas, mcached.Name, x, y, w, h);
                        return;
                    }
                }
                // 蒙版解码失败：继续走无蒙版正常路径（与 Java「蒙版缺失按无蒙版绘制」一致）
            }

            // 命中并行预编码缓存：JPEG 字节 + 宽高已就绪，跳过串行 decode + photo 判定 + encode。
            // 缓存 key 与原图 SHA256 一致（BuildParallelCache 用同一 RawHash），
            // value.Bytes 是最终 DCTDecode 数据，因此 jhash 用 value.Bytes 计算，去重语义不变。
            if (canvas.PreEncodedImages is not null &&
                canvas.PreEncodedImages.TryGetValue(RawHash(picture), out var pre))
            {
                string jhash = RawHash(pre.Bytes);
                if (!canvas.ImageCache.TryGetValue(jhash, out var jcached))
                {
                    var jref = PdfImageFactory.CreateJpeg(canvas.Document, pre.Bytes, pre.Width, pre.Height);
                    jcached = (jref, "Im" + jhash);
                    canvas.ImageCache[jhash] = jcached;
                }
                canvas.Page.AddResource("XObject", jcached.Name, jcached.Reference);
                DrawImageXObject(canvas, jcached.Name, x, y, w, h);
                return;
            }

            // JPEG 直接以 DCTDecode 嵌入，避免解码成 RGBA 后体积膨胀 6~10 倍
            // （intro.ofd 图像原字节共 6.4MB，RGBA 重编码后 PDF 达 40MB）
            if (IsJpeg(picture))
            {
                var size = ImageSizeProbe.TryGetPixelSize(picture);
                if (size is { Width: > 0, Height: > 0 })
                {
                    string jhash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(picture))[..24];
                    if (!canvas.ImageCache.TryGetValue(jhash, out var jcached))
                    {
                        var jref = PdfImageFactory.CreateJpeg(canvas.Document, picture, size.Value.Width, size.Value.Height);
                        jcached = (jref, "Im" + jhash);
                        canvas.ImageCache[jhash] = jcached;
                    }
                    canvas.Page.AddResource("XObject", jcached.Name, jcached.Reference);
                    DrawImageXObject(canvas, jcached.Name, x, y, w, h);
                    return;
                }
            }

            var bitmap = ManagedImageUtil.Decode(picture);
            if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return;

            // 照片类 PNG/JPEGless 图：重编码为 JPEG（DCTDecode），控制 PDF 体积。
            // 背景：地理/扫描类文档把照片存成 PNG（73MB 级），RGBA+Flate 后 PDF 体积爆炸
            // （实测 84MB OFD → 74.9MB PDF，其中 imgRGBA 68.5MB）；JPEG 质量 85 仅为其 1/5~1/10。
                if (IsPhotographic(bitmap))
                {
                    int bw = bitmap.Width, bh = bitmap.Height;
                    byte[] jpeg = ManagedJpegEncoder.Encode(bitmap, 0.85);
                    string jhash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(jpeg))[..24];
                    if (!canvas.ImageCache.TryGetValue(jhash, out var jcached))
                    {
                        var jref = PdfImageFactory.CreateJpeg(canvas.Document, jpeg, bw, bh);
                    jcached = (jref, "Im" + jhash);
                    canvas.ImageCache[jhash] = jcached;
                }
                canvas.Page.AddResource("XObject", jcached.Name, jcached.Reference);
                DrawImageXObject(canvas, jcached.Name, x, y, w, h);
                return;
            }

            // 非 JPEG 图像统一转成 RGBA8888（RasterBitmap 即 RGBA8888）
            RenderInto(canvas, bitmap.Pixels, bitmap.Width, bitmap.Height, x, y, w, h);
        }
        catch { /* 图像解码失败跳过 */ }
    }

    /// <summary>
    /// 把主图与蒙版解码为同尺寸 RGBA8888（蒙版尺寸不同时用纯托管双线性重采样到主图尺寸）。
    /// </summary>
    private static (byte[]? Main, byte[]? Mask) DecodePairToRgba(
        RasterBitmap mainBmp, RasterBitmap maskBmp, int width, int height)
    {
        static byte[] ToRgba(RasterBitmap bmp, int width, int height)
        {
            if (bmp.Width != width || bmp.Height != height)
                bmp = ManagedImageUtil.Resample(bmp, width, height);
            return bmp.Pixels;
        }
        return (ToRgba(mainBmp, width, height), ToRgba(maskBmp, width, height));
    }

    /// <summary>
    /// 判定是否照片类图像（适合 JPEG 有损编码）。
    /// <para>条件：无有效透明像素（JPEG 无法携带 alpha）、尺寸 ≥ 64px、采样网格上
    /// 量化颜色数 ≥ 256。图标/图表/截图类扁平图像保持 RGBA 无损路径。</para>
    /// </summary>
    internal static bool IsPhotographic(RasterBitmap bitmap)
    {
        if (bitmap.Width < 64 || bitmap.Height < 64) return false;

        int step = Math.Max(1, Math.Min(bitmap.Width, bitmap.Height) / 64);
        var colors = new HashSet<int>();
        var pixels = bitmap.Pixels;
        for (int y = 0; y < bitmap.Height; y += step)
        {
            for (int x = 0; x < bitmap.Width; x += step)
            {
                int k = (y * bitmap.Width + x) * 4;
                if (pixels[k + 3] < 250) return false;
                // 每通道量化到 5 位，抑制 JPEG/滤波噪声造成的伪多色
                colors.Add((pixels[k] >> 3 << 10) | (pixels[k + 1] >> 3 << 5) | (pixels[k + 2] >> 3));
                if (colors.Count >= 256) return true;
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
        // 取三个角（左上/右上/左下）经 canvas.ToPdf 得到完整仿射：画布含旋转/斜切 CTM 时
        // （如旋转扫描页），只取两角差会算出轴对齐矩形（错位/变形），旋转 90° 时甚至得到负宽高而整图不画。
        var (p0x, p0y) = canvas.ToPdf(x, y);          // OFD 左上角 → 图像 (0,1) 角
        var (p1x, p1y) = canvas.ToPdf(x + w, y);      // OFD 右上角 → 图像 (1,1) 角
        var (p3x, p3y) = canvas.ToPdf(x, y + h);      // OFD 左下角 → 图像 (0,0) 角
        // cm：u 轴 = P0→P1，v 轴 = P3→P0，原点 = P3
        double a = p1x - p0x, b = p1y - p0y;
        double c = p0x - p3x, d = p0y - p3y;
        if (Math.Abs(a) < 1e-9 && Math.Abs(b) < 1e-9) return;
        if (Math.Abs(c) < 1e-9 && Math.Abs(d) < 1e-9) return;
        canvas.Content.Save();
        canvas.Content.Concat(a, b, c, d, p3x, p3y);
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
            var opts = new ConverterOptions { PPM = ppm * factor, Background = new RasterColor(0, 0, 0, 0) };
            var source = new DefaultPageCompiler.PageSource(
                page, reader.GetResourceManager(), wmm, hmm, opts);
            // 矢量章必须走整页位图编译：图形级编译器在无字体后端时把文字画成矩形近似，
            // 导致 GB/T 38540 章内「国家税务总局」等红色文字变成黑色色块（999.ofd）。
            using var bmp = OfdRendererFacade.Render(source, OfdRendererFacade.Backends(),
                opts.PPM * 25.4);
            return bmp is null ? null : ManagedPngEncoder.Encode(bmp);
        }
        catch { return null; }
    }
}
