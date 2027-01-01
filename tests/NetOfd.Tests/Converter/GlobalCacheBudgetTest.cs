using NetOfd.Converter.ManagedSkia;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-性能：此前无界的 5 处静态缓存纳入 CachePolicy 预算并可统一重置。
/// </summary>
public class GlobalCacheBudgetTest
{
    [Fact]
    public void DefaultPolicy_ShouldDefineBudgetsForAllLegacyUnboundedCaches()
    {
        var p = CachePolicy.Default;
        Assert.True(p.MaxFontTypefaces > 0);
        Assert.True(p.MaxResolvedFonts > 0);
        Assert.True(p.MaxEmbeddedFontData > 0);
        Assert.True(p.MaxIccProfiles > 0);
        Assert.True(p.MaxPdfFontEntries > 0);
    }

    [Fact]
    public void ApplyGlobal_ShouldResetAllStaticCaches()
    {
        // 先填充一些缓存项（miss 也算条目）
        _ = OwnPdfFontRegistry.LoadSystemFont("SimSun");
        Assert.True(OwnPdfFontRegistry.CacheCounts.Bytes > 0);

        CachePolicy.ApplyGlobal(new CachePolicy
        {
            MaxFontTypefaces = 1,
            MaxResolvedFonts = 1,
            MaxEmbeddedFontData = 1,
            MaxIccProfiles = 1,
            MaxPdfFontEntries = 1,
            MaxPdfFontBytes = 1,
        });

        // P1-F：缓存实例原地更新预算（不再整体替换），旧条目保留但受新预算约束。
        var (pdfBytes, pdfReaders) = OwnPdfFontRegistry.CacheCounts;
        Assert.True(pdfBytes <= 1 && pdfReaders <= 1, $"PDF 字体缓存超预算：{pdfBytes}/{pdfReaders}");
        var (typefaces, resolved, _) = OfdFontCache.CacheCounts;
        Assert.True(typefaces <= 1 && resolved <= 1, $"字体缓存超预算：{typefaces}/{resolved}");
        Assert.True(NetOfd.Converter.Icc.IccTransformCache.CacheCount <= 1);
    }

    [Fact]
    public void P1D_ApplyGlobal_ShouldApplyGlyphAndImageDecodeBudgets()
    {
        // P1-D：ApplyGlobal 必须把字形/图像解码预算应用到 OfdPageRenderer。
        CachePolicy.ApplyGlobal(new CachePolicy
        {
            MaxFontTypefaces = 512,
            MaxResolvedFonts = 512,
            MaxEmbeddedFontData = 128,
            MaxIccProfiles = 128,
            MaxPdfFontEntries = 256,
            MaxGlyphPathEntries = 2,
            MaxImageDecodeBytes = 16,
        });
        var cache = OfdPageRenderer.GlyphPathCache;
        for (int i = 0; i < 5; i++)
            cache.GetOrAdd(("F", 0, 0, 10f, (ushort)i), _ => new SKPath());
        Assert.Equal(2, cache.Count);
        // 恢复默认，避免后续测试受小预算影响
        CachePolicy.ApplyGlobal(CachePolicy.Default);
    }

    [Fact]
    public void ZeroBudget_ShouldBeTreatedAsUnlimited_ByLru()
    {
        // 约定：≤0 表示不限（与 CachePolicy 其他预算一致）
        var cache = new NetOfd.Core.BoundedLruCache<int, byte[]>(0, static v => v.LongLength);
        for (int i = 0; i < 100; i++) cache.GetOrAdd(i, _ => new byte[1024]);
        Assert.Equal(100, cache.Count);
    }
}
