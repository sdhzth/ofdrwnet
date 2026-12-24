using System;
using System.Linq;
using System.Threading.Tasks;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using Xunit;

namespace NetOfd.Tests.Perf;

/// <summary>渲染页级位图缓存测试（分片 LRU + 预算 + 副本隔离）。</summary>
public class RenderCacheTest
{
    private static RasterBitmap MakeBitmap(int w = 32, int h = 24)
    {
        var bmp = new RasterBitmap(w, h);
        var c = new RasterColor(100, 149, 237, 255); // CornflowerBlue
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
        { bmp.Pixels[i] = c.R; bmp.Pixels[i+1] = c.G; bmp.Pixels[i+2] = c.B; bmp.Pixels[i+3] = c.A; }
        return bmp;
    }

    private static bool Same(RasterBitmap a, RasterBitmap b)
    {
        if (a.Width != b.Width || a.Height != b.Height) return false;
        return a.Pixels.SequenceEqual(b.Pixels);
    }

    private static RenderCacheKey Key(int page = 0) => new(page, 15, 1.0, new RasterColor(255,255,255,255).ToArgb(), true);

    [Fact]
    public void PutThenGet_ReturnsIndependentCopy()
    {
        using var cache = new RenderCache();
        var key = Key();
        using var src = MakeBitmap();
        cache.Put(key, src);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.Bytes > 0);
        using var first = cache.TryGet(key);
        Assert.NotNull(first);
        Assert.True(Same(src, first!));
        Assert.Equal(1, cache.Hits);
        Assert.Equal(0, cache.Misses);

        // 修改命中副本不得污染缓存
        first!.Pixels[0] = 255; first!.Pixels[1] = 0; first!.Pixels[2] = 0; first!.Pixels[3] = 255;
        using var second = cache.TryGet(key);
        Assert.NotNull(second);
        Assert.Equal(src.GetPixel(0, 0).Red, second!.GetPixel(0, 0).Red);
    }

    [Fact]
    public void Miss_And_InvalidKeyParams()
    {
        using var cache = new RenderCache();
        Assert.Null(cache.TryGet(Key(1)));
        Assert.Equal(1, cache.Misses);

        using var bmp = MakeBitmap();
        cache.Put(Key(1), bmp);
        // 参数不同 → 不同 key，未命中
        Assert.Null(cache.TryGet(new RenderCacheKey(1, 20, 1.0, new RasterColor(255,255,255,255).ToArgb(), true)));
        Assert.Null(cache.TryGet(new RenderCacheKey(1, 15, 0.5, new RasterColor(255,255,255,255).ToArgb(), true)));
        Assert.Null(cache.TryGet(new RenderCacheKey(1, 15, 1.0, new RasterColor(0,0,0,255).ToArgb(), true)));
        Assert.Null(cache.TryGet(new RenderCacheKey(1, 15, 1.0, new RasterColor(255,255,255,255).ToArgb(), false)));
    }

    [Fact]
    public void BudgetAndPageLimit_EvictLru()
    {
        // MaxPages=2 保证按页数淘汰（预算留足避免提前按字节淘汰）
        using var cache = new RenderCache(maxBytes: 1024 * 1024, shards: 1, maxPages: 2);
        using var bmp = MakeBitmap();
        cache.Put(Key(1), bmp);
        cache.Put(Key(2), bmp);
        Assert.Equal(2, cache.Count);
        // 命中 page1 使其变为 MRU
        using (var hit = cache.TryGet(Key(1))) Assert.NotNull(hit);
        cache.Put(Key(3), bmp);
        Assert.Equal(2, cache.Count);
        Assert.True(cache.Evictions >= 1);
        Assert.Null(cache.TryGet(Key(2)));   // LRU 被淘汰
        Assert.NotNull(cache.TryGet(Key(1))); // MRU 保留
    }

    [Fact]
    public void Clear_And_Dispose()
    {
        var cache = new RenderCache();
        using var bmp = MakeBitmap();
        cache.Put(Key(1), bmp);
        Assert.Equal(1, cache.Count);
        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Bytes);
        Assert.Equal(0, cache.Hits);
        cache.Put(Key(1), bmp);
        cache.Dispose();
        Assert.Equal(0, cache.Count);
        Assert.Null(cache.TryGet(Key(1)));
    }

    [Fact]
    public void EncodedCache_HitAndBudget()
    {
        var cache = new EncodedPageCache(maxBytes: 100);
        var key = new EncodedPageKey("src", 1, "png", 15, true, PngFilterStrategy.Speed, PngColorMode.Rgba, true, true, true);
        Assert.Null(cache.TryGet(key));
        Assert.Equal(1, cache.Misses);
        byte[] bytes = new byte[40];
        cache.Put(key, bytes);
        Assert.Same(bytes, cache.TryGet(key));
        Assert.Equal(1, cache.Hits);
        Assert.Equal(40, cache.Bytes);

        // 放入超过预算的第二项 → 淘汰最久未访问的第一项
        cache.Put(new EncodedPageKey("src", 2, "png", 15, true, PngFilterStrategy.Speed, PngColorMode.Rgba, true, true, true), new byte[70]);
        Assert.True(cache.Evictions >= 1);
        Assert.True(cache.Bytes <= 100);
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ConcurrentPutGet_IsThreadSafe()
    {
        using var cache = new RenderCache(shards: 16, maxPages: 100);
        using var bmp = MakeBitmap();
        Parallel.For(0, 64, i =>
        {
            var key = Key(i);
            cache.Put(key, bmp);
            using var got = cache.TryGet(key);
            Assert.NotNull(got);
        });
        Assert.Equal(64, cache.Count);
    }
}
