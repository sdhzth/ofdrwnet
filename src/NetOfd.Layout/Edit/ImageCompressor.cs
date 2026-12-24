using NetOfd.Core.Imaging;
using NetOfd.Core.Rendering;

namespace NetOfd.Layout.Edit;

/// <summary>图片资源重编码（供 OFD 写出压缩使用）。按扩展名识别格式，使用纯托管解码/编码（零 SkiaSharp / 零平台 API）。</summary>
internal static class ImageCompressor
{
    /// <summary>尝试重编码图片字节；非图片或处理失败时返回 null（调用方保留原字节）。</summary>
    public static byte[]? TryRecompress(string entryName, byte[] bytes, CompressionOptions opt)
    {
        var fmt = DetectFormat(entryName, bytes);
        if (fmt is null) return null;
        if (opt.Mode == OfdCompressionMode.Unchanged) return null;

        using var bitmap = ManagedImageUtil.Decode(bytes);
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

        RasterBitmap? target = bitmap;
        if (w != bitmap.Width || h != bitmap.Height)
        {
            try
            {
                target = ManagedImageUtil.Resample(bitmap, w, h);
            }
            catch
            {
                target = null; // 缩放失败则保留原字节，不引入半处理状态
            }
            if (target is null) return bytes;
        }
        try
        {
            if (opt.Mode == OfdCompressionMode.Lossless)
            {
                // 无损：统一 PNG（color type 6，保留 alpha），纯托管 PNG 编码无损
                return ManagedPngEncoder.Encode(target);
            }
            // 有损：JPEG 质量；含透明像素时 JPEG 会丢 alpha，回退 PNG 无损
            if (HasAlpha(target)) return ManagedPngEncoder.Encode(target);
            return ManagedJpegEncoder.Encode(target, Math.Clamp(opt.Quality, 1, 100) / 100.0);
        }
        catch
        {
            return bytes; // 编码失败时原样返回，绝不让 OFD 写出中断
        }
        finally
        {
            if (!ReferenceEquals(target, bitmap)) target.Dispose();
        }
    }

    private static bool HasAlpha(RasterBitmap bmp)
    {
        var pixels = bmp.Pixels;
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] < 255) return true;
        return false;
    }

    private static ImgFormat? DetectFormat(string name, byte[] bytes)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg") return ImgFormat.Jpeg;
        if (ext == ".png") return ImgFormat.Png;
        if (ext is ".bmp" or ".gif" or ".webp") return null; // 保持原格式字节不变（有损模式也不转这些）
        // 无扩展名时按魔数判断
        if (bytes.Length > 3)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xD8) return ImgFormat.Jpeg;
            if (bytes[0] == 0x89 && bytes[1] == 0x50) return ImgFormat.Png;
        }
        return null;
    }

    private enum ImgFormat { Jpeg, Png }
}
