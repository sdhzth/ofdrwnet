using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 渲染页级位图缓存（对齐 ofdgo <c>render_cache.go</c> 的分片 LRU + 内存预算）。
/// <para>
/// 同一页 + 同一组渲染参数重复渲染时直接复用已绘制的位图，省去整页图元解析与 Skia 绘制。
/// 缓存项以<b>像素副本</b>保存（<c>(byte[])Pixels.Clone()</c>）：调用方对 MakePage 返回的位图
/// 拥有所有权并会 Dispose，因此命中时必须返回拷贝，避免共享可变位图导致释放后悬空。
/// </para>
/// <para>线程安全：分片独立锁（默认 16 片），读写只锁命中片；预算逐片按比例分配，超限按 LRU 淘汰。</para>
/// <para><b>性能提示</b>：实测 4800×3600 页单次渲染约 32–62ms，而 <c>Copy()</c> 一张同尺寸位图约 35–43ms
/// （66MB 像素拷贝）。因此对普通页，本缓存命中收益有限甚至为负。需要缓存导出结果时，优先使用
/// <see cref="EncodedPageCache"/>（经 <see cref="ImageExporter.EncodedCache"/> 接入，命中可省去渲染 + 编码，
/// 实测次轮导出约 20× 提速）。本缓存适用于"渲染远贵于像素拷贝"的场景（如超大页、复杂合成/渐变、重复调用 MakePage）。</para>
/// </summary>
public sealed class RenderCache : IDisposable
{
    private readonly int _shardCount;
    private readonly int _shardMask;
    private readonly long _maxBytes;
    private readonly Shard[] _shards;
    private long _hits, _misses, _evictions;
    private bool _disposed;

    private const long MinShardBytes = 4L * 1024 * 1024;

    /// <param name="maxBytes">总内存预算（字节）；≤0 表示不按字节淘汰（仅受页数限制）。默认 256MB。</param>
    /// <param name="shards">分片数，向上取整到 2 的幂；默认 16。</param>
    /// <param name="maxPages">最大缓存页数（全局），默认 64；≤0 表示不限。</param>
    public RenderCache(long maxBytes = 256L * 1024 * 1024, int shards = 16, int maxPages = 64)
    {
        int p = 1;
        while (p < Math.Max(1, shards)) p <<= 1;
        _shardCount = p;
        _shardMask = p - 1;
        _maxBytes = maxBytes;
        MaxPages = maxPages;
        long per = maxBytes > 0 ? Math.Max(MinShardBytes, maxBytes / p) : long.MaxValue;
        _shards = new Shard[p];
        for (int i = 0; i < p; i++) _shards[i] = new Shard(per);
    }

    /// <summary>全局最多缓存页数。</summary>
    public int MaxPages { get; }
    /// <summary>总内存预算（字节）。</summary>
    public long MaxBytes => _maxBytes;
    /// <summary>缓存命中次数。</summary>
    public long Hits => Interlocked.Read(ref _hits);
    /// <summary>缓存未命中次数。</summary>
    public long Misses => Interlocked.Read(ref _misses);
    /// <summary>因预算/页数淘汰的次数。</summary>
    public long Evictions => Interlocked.Read(ref _evictions);
    /// <summary>当前缓存字节数。</summary>
    public long Bytes { get { long n = 0; foreach (var s in _shards) n += s.Bytes; return n; } }
    /// <summary>当前缓存页数。</summary>
    public int Count { get { int n = 0; foreach (var s in _shards) n += s.Count; return n; } }

    /// <summary>尝试取缓存位图的副本；未命中返回 null。</summary>
    public RasterBitmap? TryGet(RenderCacheKey key)
    {
        if (_disposed) return null;
        var shard = _shards[ShardIndex(key)];
        lock (shard.Sync)
        {
            if (!shard.Map.TryGetValue(key, out var node))
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
            shard.Touch(node);
            Interlocked.Increment(ref _hits);
            var src = node.Value.Bitmap;
            return new RasterBitmap(src.Width, src.Height, (byte[])src.Pixels.Clone());
        }
    }

    /// <summary>放入一份位图副本；调用方可随后释放传入位图。</summary>
    public void Put(RenderCacheKey key, RasterBitmap bitmap)
    {
        if (_disposed || bitmap is null) return;
        var shard = _shards[ShardIndex(key)];
        var copy = new RasterBitmap(bitmap.Width, bitmap.Height, (byte[])bitmap.Pixels.Clone());
        long bytes = copy.Pixels.LongLength;
        if (bytes > shard.MaxBytes) { copy.Dispose(); return; } // 单片超预算：不缓存
        lock (shard.Sync)
        {
            if (shard.Map.TryGetValue(key, out var old)) shard.Remove(old);
            while (shard.Bytes + bytes > shard.MaxBytes && shard.Lru is not null)
            {
                shard.EvictLast();
                Interlocked.Increment(ref _evictions);
            }
            while (MaxPages > 0 && TotalCount() >= MaxPages && shard.Lru is not null)
            {
                shard.EvictLast();
                Interlocked.Increment(ref _evictions);
            }
            shard.AddFirst(key, copy, bytes);
        }
    }

    /// <summary>清空所有缓存条目（不释放缓存对象本身）。</summary>
    public void Clear()
    {
        foreach (var s in _shards) lock (s.Sync) { s.ClearAll(); }
        Interlocked.Exchange(ref _hits, 0);
        Interlocked.Exchange(ref _misses, 0);
        Interlocked.Exchange(ref _evictions, 0);
    }

    private int ShardIndex(RenderCacheKey key)
        => (int)((uint)key.GetHashCode() & (uint)_shardMask);

    // 调用方已持有某片锁；这里只累加其它片的计数（不取它们的锁，避免死锁）
    private int TotalCount()
    {
        int n = 0;
        foreach (var s in _shards) n += s.Count;
        return n;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var s in _shards) lock (s.Sync) { s.ClearAll(); }
        GC.SuppressFinalize(this);
    }

    private sealed class Entry(RenderCacheKey key, RasterBitmap bitmap, long bytes)
    {
        public readonly RenderCacheKey Key = key;
        public readonly RasterBitmap Bitmap = bitmap;
        public readonly long Bytes = bytes;
    }

    private sealed class Shard(long maxBytes)
    {
        public readonly object Sync = new();
        public readonly long MaxBytes = maxBytes;
        public readonly Dictionary<RenderCacheKey, LinkedListNode<Entry>> Map = new();
        public readonly LinkedList<Entry> List = new();
        public long Bytes;
        public int Count => Map.Count;
        public LinkedListNode<Entry>? Lru => List.Last;

        public void Touch(LinkedListNode<Entry> node)
        {
            List.Remove(node);
            List.AddFirst(node);
        }
        public void AddFirst(RenderCacheKey key, RasterBitmap bitmap, long bytes)
        {
            var node = List.AddFirst(new Entry(key, bitmap, bytes));
            Map[key] = node;
            Bytes += bytes;
        }
        public void Remove(LinkedListNode<Entry> node)
        {
            List.Remove(node);
            Map.Remove(node.Value.Key);
            Bytes -= node.Value.Bytes;
            node.Value.Bitmap.Dispose();
        }
        public void EvictLast()
        {
            var node = List.Last!;
            Remove(node);
        }
        public void ClearAll()
        {
            foreach (var e in List) e.Bitmap.Dispose();
            List.Clear();
            Map.Clear();
            Bytes = 0;
        }
    }
}

/// <summary>渲染缓存键：页码 + 所有影响位图像素的输出参数（不含仅作用于 PDF/SVG 的选项）。</summary>
public readonly record struct RenderCacheKey(
    int PageIndex, double Ppm, double TextSizeScale, uint BackgroundArgb, bool AntiAlias);
