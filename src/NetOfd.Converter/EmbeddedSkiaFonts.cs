using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// Converter 侧薄适配层：把 <see cref="NetOfd.Font.EmbeddedFonts"/> 提供的字体字节
/// 转换为 SkiaSharp 的 SKTypeface，供仍依赖 Skia 的旧渲染路径使用。
/// <para>目标：随 OfdPageRenderer / SkiaFontBackend / PdfGraphicsConverter 一起移除。</para>
/// </summary>
internal static class EmbeddedSkiaFonts
{
    private static SKTypeface? _sans;
    private static SKTypeface? _serif;
    private static readonly object Sync = new();

    /// <summary>思源黑体（无衬线）；每次返回独立实例，调用方可安全 Dispose。</summary>
    public static SKTypeface? Sans => Create(NetOfd.Font.EmbeddedFonts.SansBytes, ref _sans);

    /// <summary>思源宋体（衬线）；每次返回独立实例，调用方可安全 Dispose。</summary>
    public static SKTypeface? Serif => Create(NetOfd.Font.EmbeddedFonts.SerifBytes, ref _serif);

    /// <summary>按衬线偏好返回内置字体。</summary>
    public static SKTypeface? ForSerif(bool serif) => serif ? Serif : Sans;

    private static SKTypeface? Create(byte[]? bytes, ref SKTypeface? cache)
    {
        if (bytes is null) return null;
        SKTypeface? cached = cache;
        if (cached is null)
        {
            lock (Sync)
            {
                if (cache is null)
                {
                    try { cache = SKTypeface.FromData(SKData.CreateCopy(bytes)); }
                    catch { cache = null; }
                }
                cached = cache;
            }
        }
        // 缓存实例仅供 FamilyName 等元数据查询；返回独立实例避免调用方 Dispose 后污染缓存。
        if (cached is null) return null;
        try { return SKTypeface.FromData(SKData.CreateCopy(bytes)); }
        catch { return null; }
    }
}
