using System.Collections.Concurrent;

namespace NetOfd.Reader;

/// <summary>
/// 页文本缓存（对齐 ofdgo <c>ofdgo_search.go</c> 的 PageText 缓存思路）：
/// 按页码缓存已抽取的文本片段，避免同一页被反复解析 Content.xml 图层。
/// <para>线程安全（ConcurrentDictionary）；支持按页/全量失效，便于文档变更后刷新。</para>
/// </summary>
public sealed class PageTextCache
{
    private readonly ConcurrentDictionary<int, List<string>> _pages = new();
    private long _hits, _misses;
    private int _version;

    /// <summary>缓存版本号：每次 Invalidate 后 +1，可用于外部感知失效。</summary>
    public int Version => Volatile.Read(ref _version);
    /// <summary>命中次数。</summary>
    public long Hits => Interlocked.Read(ref _hits);
    /// <summary>未命中次数。</summary>
    public long Misses => Interlocked.Read(ref _misses);
    /// <summary>当前缓存页数。</summary>
    public int Count => _pages.Count;

    /// <summary>取缓存；未命中返回 null（调用方负责抽取后 <see cref="Put"/>）。</summary>
    public List<string>? TryGet(int pageNum)
        => _pages.TryGetValue(pageNum, out var v) ? Snapshot(v) : Miss();

    private List<string>? Miss()
    {
        Interlocked.Increment(ref _misses);
        return null;
    }

    private List<string> Snapshot(List<string> src)
    {
        Interlocked.Increment(ref _hits);
        return new List<string>(src); // 返回副本，防止调用方修改污染缓存
    }

    /// <summary>写入某页文本（内部存副本）。</summary>
    public void Put(int pageNum, IEnumerable<string> lines)
        => _pages[pageNum] = new List<string>(lines);

    /// <summary>使指定页失效。</summary>
    public bool Invalidate(int pageNum) => _pages.TryRemove(pageNum, out _) && BumpVersion();

    /// <summary>清空缓存。</summary>
    public void Clear()
    {
        _pages.Clear();
        BumpVersion();
    }

    private bool BumpVersion()
    {
        Interlocked.Increment(ref _version);
        return true;
    }
}
