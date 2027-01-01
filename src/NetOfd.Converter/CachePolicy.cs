using System;

namespace NetOfd.Converter;

/// <summary>
/// 转换侧统一缓存策略（缓存默认开、可显式关闭）。
/// <para>
/// 三个缓存设施各有用途、互不替代：
/// <list type="bullet">
/// <item><see cref="EncodedPageCache"/>：缓存最终文件字节，命中省去渲染 + 编码，收益最大；</item>
/// <item><see cref="RenderCache"/>：缓存页位图，命中仍需像素拷贝（普通页收益有限）；</item>
/// <item><see cref="NetOfd.Reader.PageTextCache"/>：缓存抽取文本，避免重复解析 Content.xml。</item>
/// </list>
/// 本策略把它们集中到一个配置对象，默认全开（其中位图/文本缓存此前默认 null，此处只提供预算，
/// 是否实例化仍由各调用方决定，避免改变既有渲染行为）。
/// </para>
/// </summary>
public sealed class CachePolicy
{
    /// <summary>默认策略：编码缓存开（512MB），位图 256MB，文本页数 256。</summary>
    public static CachePolicy Default { get; } = new();

    /// <summary>是否启用默认编码缓存。设 false 关闭；也可把 <see cref="ImageExporter.EncodedCache"/> 显式设 null 关闭单个导出器。</summary>
    public bool EncodedCacheEnabled { get; init; } = true;

    /// <summary>默认编码缓存总字节预算（≤0 不限）。默认 512MB。</summary>
    public long MaxEncodedBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>渲染位图缓存默认预算（≤0 不限）。默认 256MB。</summary>
    public long MaxRenderBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>渲染位图缓存默认最大页数（≤0 不限）。默认 64。</summary>
    public int MaxRenderPages { get; init; } = 64;

    /// <summary>文本缓存默认最大页数（≤0 不限）。默认 256。</summary>
    public int MaxTextPages { get; init; } = 256;

    /// <summary>字形路径缓存默认最大条目数（P1-PERF1，≤0 不限）。默认 2048。</summary>
    public int MaxGlyphPathEntries { get; init; } = 2048;

    /// <summary>图像解码缓存默认最大字节数（P1-PERF2，≤0 不限）。默认 64MB。</summary>
    public long MaxImageDecodeBytes { get; init; } = 64L * 1024 * 1024;

    // ── P1-性能：此前无界静态缓存的统一预算（≤0 不限）────────────
    /// <summary>OfdFontCache 按字体名缓存的 SKTypeface 最大条目数。默认 512。</summary>
    public int MaxFontTypefaces { get; init; } = 512;

    /// <summary>OfdFontCache 已解析字体（FontKey）最大条目数。默认 512。</summary>
    public int MaxResolvedFonts { get; init; } = 512;

    /// <summary>OfdFontCache 内嵌字体字节 SKData 最大条目数。默认 128。</summary>
    public int MaxEmbeddedFontData { get; init; } = 128;

    /// <summary>ICC profile 解析结果最大条目数（每份 profile 字节通常数 KB～数十 KB）。默认 128。</summary>
    public int MaxIccProfiles { get; init; } = 128;

    /// <summary>PDF 字体注册表缓存的最大条目数（字体字节 + TrueTypeReader 各一份）。默认 256。</summary>
    public int MaxPdfFontEntries { get; init; } = 256;

    /// <summary>PDF 系统字体字节缓存的最大字节数（权重 = 字节长度）。默认 128MB。
    /// <para>注意与 <see cref="MaxPdfFontEntries"/> 分开：字体字节缓存按字节计权，
    /// 若误用条目数 256 作预算，单份 9.7MB 的 simhei.ttf 也会立刻被淘汰，导致每次解析字体重新读盘。</para>
    /// </summary>
    public long MaxPdfFontBytes { get; init; } = 32L * 1024 * 1024;

    /// <summary>创建一个关闭全部缓存的策略（兼容旧行为）。</summary>
    public static CachePolicy Disabled { get; } = new()
    {
        EncodedCacheEnabled = false,
    };

    /// <summary>
    /// 把策略中的预算应用到全局静态缓存（P1-性能）。
    /// <para>字体/ICC/PDF 字体缓存此前无界，现可用本方法按预算重建；
    /// 重建只丢弃缓存引用、不 Dispose 值，避免并发 Skia UAF。</para>
    /// </summary>
    public static void ApplyGlobal(CachePolicy policy)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        OfdFontCache.Configure(policy);
        Icc.IccTransformCache.Configure(policy);
        OwnPdfFontRegistry.Configure(policy);
        // P1-D：此前 ApplyGlobal 漏了这两项配置，MaxGlyphPathEntries/MaxImageDecodeBytes 形同虚设。
        OfdPageRenderer.ConfigureGlyphCache(policy);
    }
}

/// <summary>扩展方法：按策略创建缓存实例，便于调用方一行接入。</summary>
public static class CachePolicyExtensions
{
    /// <summary>按策略预算创建 <see cref="RenderCache"/>。</summary>
    public static RenderCache CreateRenderCache(this CachePolicy policy)
        => new(policy.MaxRenderBytes, maxPages: policy.MaxRenderPages);

    /// <summary>按策略预算创建 <see cref="NetOfd.Reader.PageTextCache"/>。</summary>
    public static NetOfd.Reader.PageTextCache CreatePageTextCache(this CachePolicy policy)
        => new(policy.MaxTextPages);
}
