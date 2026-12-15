using SkiaSharp;

namespace NetOfd.Layout.Edit;

/// <summary>图片资源重编码（供 OFD 写出压缩使用）。按扩展名识别格式，使用 SkiaSharp 跨平台解码/编码。</summary>
internal static class ImageCompressor
{
    /// <summary>尝试重编码图片字节；非图片或处理失败时返回 null（调用方保留原字节）。</summary>
    public static byte[]? TryRecompress(string entryName, byte[] bytes, CompressionOptions opt)
    {
        var fmt = DetectFormat(entryName, bytes);
        if (fmt is null) return null;
        if (opt.Mode == OfdCompressionMode.Unchanged) return null;

        using var bitmap = SKBitmap.Decode(bytes);
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0) return null;

        int w = bitmap.Width, h = bitmap.Height;
        if (opt.Mode == OfdCompressionMode.Lossy && opt.MaxDpi > 0)
        {
            // MaxDPI 语义：以 96 DPI 为参考基准限制像素密度。OFD 内嵌图片通常无 DPI 元数据，
            // 故按 page 上 1 像素≈1/96 英寸估算；目标缩放比 = MaxDpi / 96（>1 时不放大）。
            double scale = Math.Min(1.0, opt.MaxDpi / 96.0);
            if (scale < 1.0)
            {
                w = Math.Max(1, (int)Math.Round(w * scale));
                h = Math.Max(1, (int)Math.Round(h * scale));
            }
        }

        SKBitmap? target = bitmap;
        if (w != bitmap.Width || h != bitmap.Height)
        {
            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            var resized = new SKBitmap(info);
            if (bitmap.ScalePixels(resized, SKFilterQuality.High))
                target = resized;
            else
                resized.Dispose();
        }
        try
        {
            if (opt.Mode == OfdCompressionMode.Lossless)
            {
                // 无损：统一 PNG（color type 6，保留 alpha），Skia PNG 编码无损
                using var image = SKImage.FromBitmap(target);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                return data?.ToArray();
            }
            // 有损：JPEG 质量；含透明像素时 JPEG 会丢 alpha，回退 PNG 无损
            if (HasAlpha(target))
            {
                using var pngImage = SKImage.FromBitmap(target);
                using var pngData = pngImage.Encode(SKEncodedImageFormat.Png, 100);
                return pngData?.ToArray();
            }
            using var image2 = SKImage.FromBitmap(target);
            using var data2 = image2.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(opt.Quality, 1, 100));
            return data2?.ToArray();
        }
        finally
        {
            if (!ReferenceEquals(target, bitmap)) target.Dispose();
        }
    }

    private static bool HasAlpha(SKBitmap bmp)
    {
        if (bmp.AlphaType == SKAlphaType.Opaque) return false;
        using var pix = bmp.PeekPixels();
        var span = pix.GetPixelSpan();
        int row = pix.RowBytes;
        for (int y = 0; y < bmp.Height; y++)
        {
            int a = y * row + 3;
            for (int x = 0; x < bmp.Width; x++)
                if (span[a + x * 4] < 255) return true;
        }
        return false;
    }

    private static SKEncodedImageFormat? DetectFormat(string name, byte[] bytes)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg") return SKEncodedImageFormat.Jpeg;
        if (ext == ".png") return SKEncodedImageFormat.Png;
        if (ext is ".bmp" or ".gif" or ".webp") return null; // 保持原格式字节不变（有损模式也不转这些）
        // 无扩展名时按魔数判断
        if (bytes.Length > 3)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xD8) return SKEncodedImageFormat.Jpeg;
            if (bytes[0] == 0x89 && bytes[1] == 0x50) return SKEncodedImageFormat.Png;
        }
        return null;
    }
}
