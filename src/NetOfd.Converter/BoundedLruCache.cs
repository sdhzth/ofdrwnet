namespace NetOfd.Converter;

/// <summary>
/// 兼容别名：LRU 实现已上移至 <see cref="NetOfd.Core.BoundedLruCache{TKey,TValue}"/>，
/// 使 Font / Converter / Icc 等各模块可共用同一套带预算缓存设施。
/// </summary>
internal sealed class BoundedLruCache<TKey, TValue> : NetOfd.Core.BoundedLruCache<TKey, TValue>
    where TKey : notnull
{
    public BoundedLruCache(long maxWeight, Func<TValue, long> weigh, int capacity = 64)
        : base(maxWeight, weigh, capacity) { }
}
