using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-PERF1/2 回归：渲染缓存必须受预算约束并淘汰最久未用项。
/// </summary>
public class BoundedLruCacheTest
{
    [Fact]
    public void Lru_ShouldEvictLeastRecentlyUsed_WhenWeightExceedsBudget()
    {
        var cache = new BoundedLruCache<int, string>(maxWeight: 3, weigh: _ => 1);
        cache.GetOrAdd(1, _ => "a");
        cache.GetOrAdd(2, _ => "b");
        cache.GetOrAdd(3, _ => "c");
        Assert.Equal("a", cache.GetOrAdd(1, _ => "new")); // 刷新 1 为最近使用
        cache.GetOrAdd(4, _ => "d"); // 触发淘汰：应淘汰 2 而非 1
        Assert.Equal(3, cache.Count);
        Assert.Equal("a", cache.GetOrAdd(1, _ => "new"));
        Assert.Equal("new", cache.GetOrAdd(2, k => k == 2 ? "new" : "?")); // 2 已被淘汰，重新生成
        Assert.Equal("new", cache.GetOrAdd(3, k => k == 3 ? "new" : "?"));
    }

    [Fact]
    public void Lru_ShouldKeepAtLeastCurrentItem_EvenIfWeightExceedsBudget()
    {
        var cache = new BoundedLruCache<int, string>(maxWeight: 10, weigh: _ => 100);
        var v = cache.GetOrAdd(1, _ => "heavy");
        Assert.Equal("heavy", v);
        Assert.Equal(1, cache.Count);
        Assert.Equal(100, cache.Weight);
    }

    [Fact]
    public void Lru_ZeroBudget_MeansUnbounded()
    {
        var cache = new BoundedLruCache<int, int>(maxWeight: 0, weigh: _ => 1);
        for (int i = 0; i < 100; i++) cache.GetOrAdd(i, k => k);
        Assert.Equal(100, cache.Count);
    }
}
