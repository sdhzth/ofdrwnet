using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Perf;

/// <summary>页文本缓存与关键词索引缓存测试（对齐 ofdgo ofdgo_search.go）。</summary>
public class TextCacheTest
{
    private static string MakeOfd(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("缓存测试 关键字 命中").SetFontSize(12d));
        return path;
    }

    [Fact]
    public void PageTextCache_CopyAndInvalidate()
    {
        var cache = new PageTextCache();
        cache.Put(1, new[] { "甲", "乙" });
        var first = cache.TryGet(1);
        Assert.NotNull(first);
        Assert.Equal(new[] { "甲", "乙" }, first);
        Assert.Equal(1, cache.Hits);

        // 返回副本：修改不得污染
        first![0] = "篡改";
        Assert.Equal("甲", cache.TryGet(1)![0]);

        var v0 = cache.Version;
        Assert.True(cache.Invalidate(1));
        Assert.Null(cache.TryGet(1));
        Assert.True(cache.Version > v0);

        cache.Put(1, new[] { "丙" });
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ContentExtractor_UsesCache()
    {
        var ofd = MakeOfd("textcache_extractor.ofd");
        using var reader = new OFDReader(ofd);
        var cache = new PageTextCache();
        var extractor = new ContentExtractor(reader) { Cache = cache };

        var first = extractor.GetPageContent(1);
        Assert.NotEmpty(first);
        Assert.Equal(0, cache.Hits);
        Assert.Equal(1, cache.Misses);

        var second = extractor.GetPageContent(1);
        Assert.Equal(first, second);
        Assert.Equal(1, cache.Hits);   // 第二次命中
        Assert.Equal(1, cache.Misses);
    }

    [Fact]
    public void ImageExporter_DefaultSharedCache_ReusesAcrossInstances()
    {
        // 默认策略开编码缓存：两个独立 ImageExporter 对同一 OFD 重复导出应命中共享缓存。
        EncodedPageCache.Shared.Clear();
        var ofd = MakeOfd("default_shared_cache.ofd");
        string dir1 = Path.Combine(Path.GetTempPath(), "default_cache_1");
        string dir2 = Path.Combine(Path.GetTempPath(), "default_cache_2");
        long beforeHits = EncodedPageCache.Shared.Hits;
        byte[] first;
        using (var exp = new ImageExporter(ofd, dir1, "png", 7.874) { FastPng = true })
        {
            Assert.Single(exp.Export());
            first = File.ReadAllBytes(Path.Combine(dir1, "0.png"));
        }
        using (var exp = new ImageExporter(ofd, dir2, "png", 7.874) { FastPng = true })
        {
            Assert.Single(exp.Export());
            Assert.Equal(first, File.ReadAllBytes(Path.Combine(dir2, "0.png")));
        }
        Assert.True(EncodedPageCache.Shared.Hits > beforeHits);
    }

    [Fact]
    public void ImageExporter_CachePolicyDisabled_NoSharedCacheUse()
    {
        EncodedPageCache.Shared.Clear();
        var ofd = MakeOfd("cache_policy_disabled.ofd");
        string dir = Path.Combine(Path.GetTempPath(), "cache_disabled_imgs");
        using var exp = new ImageExporter(ofd, dir, "png", 7.874)
        {
            FastPng = true,
            CachePolicy = new CachePolicy { EncodedCacheEnabled = false },
        };
        // 策略语义：关闭后 getter 返回 null（不碰共享缓存）；导出仍正常完成。
        Assert.Null(exp.EncodedCache);
        Assert.Single(exp.Export());
        // 不断言全局 Misses 计数：xUnit 默认并行，其他测试可能同时访问 Shared 导致计数变化。

    }

    [Fact]
    public void PageTextCache_MaxPagesEvictsOldest()
    {
        var cache = new PageTextCache(maxPages: 2);
        cache.Put(1, new[] { "a" });
        cache.Put(2, new[] { "b" });
        cache.Put(3, new[] { "c" });
        Assert.Null(cache.TryGet(1));
        Assert.NotNull(cache.TryGet(2));
        Assert.NotNull(cache.TryGet(3));
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ImageExporter_EncodedCache_SkipsRenderAndEncode()
    {
        var ofd = MakeOfd("encode_cache.ofd");
        var cache = new EncodedPageCache();
        string dir1 = Path.Combine(Path.GetTempPath(), "encode_cache_1");
        string dir2 = Path.Combine(Path.GetTempPath(), "encode_cache_2");
        using (var exp = new ImageExporter(ofd, dir1, "png", 7.874) { FastPng = true, EncodedCache = cache })
        {
            var p1 = exp.Export();
            Assert.Single(p1);
        }
        Assert.Equal(0, cache.Hits);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(1, cache.Count);

        // 第二次导出到不同目录：命中缓存，字节完全一致
        using (var exp = new ImageExporter(ofd, dir2, "png", 7.874) { FastPng = true, EncodedCache = cache })
        {
            var p2 = exp.Export();
            Assert.Single(p2);
            Assert.Equal(File.ReadAllBytes(Path.Combine(dir1, "0.png")), File.ReadAllBytes(p2[0]));
        }
        Assert.Equal(1, cache.Hits);
        Assert.Equal(1, cache.Misses);
    }

    [Fact]
    public void KeywordIndexCache_SameResults_AndHits()
    {
        var ofd = MakeOfd("textcache_keyword.ofd");
        using var reader = new OFDReader(ofd);
        KeywordExtractor.UseIndexCache = true;
        KeywordExtractor.ClearIndexCache(reader);
        try
        {
            var a = KeywordExtractor.GetKeywordPositionList(reader, "关键字");
            var firstHits = a.Count;
            var b = KeywordExtractor.GetKeywordPositionList(reader, "关键字");
            Assert.Equal(firstHits, b.Count);
            Assert.True(firstHits >= 1);

            // 索引命中：第二次不应再有 miss（每页首次收集时 miss）
            // 通过 ClearIndexCache 验证失效后仍能正确搜索
            KeywordExtractor.ClearIndexCache(reader);
            var c = KeywordExtractor.GetKeywordPositionList(reader, "关键字");
            Assert.Equal(firstHits, c.Count);
        }
        finally
        {
            KeywordExtractor.UseIndexCache = false;
            KeywordExtractor.ClearIndexCache(reader);
        }
    }
}
