using NetOfd.Core.Rendering;
using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// 印章白底清理（对齐 Java ofdrw-reader ImageUtils.clearWhiteBackground / renderMask）。
/// 使用 Java 的亮度公式 gray = (r*19595 + g*38469 + b*7472) &gt;&gt; 16，
/// 灰度 ≥ 阈值的像素 alpha 置 0，其余像素原样保留（含原有 alpha）。
/// <para>纯托管实现直接操作 <see cref="RasterBitmap"/> 的 RGBA8888 像素，零 SkiaSharp 依赖。</para>
/// </summary>
public static class StampBackgroundCleaner
{
    /// <summary>公共核心：对 RGBA8888 像素执行白底清理，返回是否真的修改。</summary>
    private static bool ClearCore(byte[] pixels, int width, int height, int threshold)
    {
        if (threshold <= 0 || threshold >= 256 || pixels is null) return false;
        bool changed = false;
        int n = width * height;
        for (int i = 0, p = 0; i < n; i++, p += 4)
        {
            int gray = (pixels[p] * 19595 + pixels[p + 1] * 38469 + pixels[p + 2] * 7472) >> 16;
            if (gray >= threshold)
            {
                pixels[p + 3] = 0; // alpha 置 0，RGB 原样保留（与 SKColor(r,g,b,0) 一致）
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>纯托管重载：对 RGBA8888 位图清理白底，返回是否真的修改。</summary>
    public static bool Clear(RasterBitmap bitmap, int threshold)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        return ClearCore(bitmap.Pixels, bitmap.Width, bitmap.Height, threshold);
    }

    /// <summary>
    /// 兼容旧 Skia 路径的薄适配层：把 SKBitmap 转为 RasterBitmap 调用纯托管核心。
    /// TODO: 随 OfdPageRenderer 一起移除（去 SkiaSharp 最终目标）。
    /// </summary>
    public static bool Clear(SKBitmap bitmap, int threshold)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        var result = new RasterBitmap(bitmap.Width, bitmap.Height);
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                var c = bitmap.GetPixel(x, y);
                int d = (y * bitmap.Width + x) * 4;
                result.Pixels[d] = c.Red;
                result.Pixels[d + 1] = c.Green;
                result.Pixels[d + 2] = c.Blue;
                result.Pixels[d + 3] = c.Alpha;
            }
        bool changed = ClearCore(result.Pixels, bitmap.Width, bitmap.Height, threshold);
        if (changed)
        {
            for (int y = 0; y < bitmap.Height; y++)
                for (int x = 0; x < bitmap.Width; x++)
                {
                    int d = (y * bitmap.Width + x) * 4;
                    var c = new SKColor(result.Pixels[d], result.Pixels[d + 1],
                        result.Pixels[d + 2], result.Pixels[d + 3]);
                    bitmap.SetPixel(x, y, c);
                }
        }
        return changed;
    }

    /// <summary>直接对 RGBA8888 像素数组清理（供解码器/测试使用）。</summary>
    public static bool Clear(byte[] rgbaPixels, int width, int height, int threshold)
    {
        if (rgbaPixels is null) throw new ArgumentNullException(nameof(rgbaPixels));
        if (rgbaPixels.Length < checked(width * height * 4)) throw new ArgumentException("像素数组长度不足", nameof(rgbaPixels));
        return ClearCore(rgbaPixels, width, height, threshold);
    }
}
