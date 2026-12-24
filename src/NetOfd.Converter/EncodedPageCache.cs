using System.Collections.Concurrent;

namespace NetOfd.Converter;

/// <summary>
/// 已编码页面字节缓存（对齐 ofdgo <c>render_cache.go</c> 的"缓存最终产物"思路）：
/// 缓存 ImageExporter 最终写入文件的完整字节（含 pHYs/tEXt 等元数据）。
/// <para>
/// 与位图级缓存不同，编码字节缓存的命中可省去<b>渲染 + PNG/JPEG 编码</b>两步（实测单页 4800×3600
/// 渲染约 32–62ms、编码约 100–400ms，而写文件仅数毫秒），收益明确。适用于同一文档多次导出
/// （不同 DPI/格式/滤波策略各自独立缓存）。
/// </para>
/// 线程安全（ConcurrentDictionary），支持 LRU 近似淘汰与预算约束。
/// </summary>
public sealed class EncodedPageCache
{
    /// <summary>
    /// 进程级共享缓存（CachePolicy 默认开启时使用）。
    /// <para>跨 ImageExporter 实例共享，使"同一 OFD 多次导出"无需手动传递缓存即可命中；
    /// key 中的 <see cref="EncodedPageKey.SourceId"/> 保证不同文档互不串味。</para>
    /// </summary>
    public static EncodedPageCache Shared { get; } = new(CachePolicy.Default.MaxEncodedBytes);

    private readonly ConcurrentDictionary<EncodedPageKey, Entry> _map = new();
    private readonly long _maxBytes;
    private long _currentBytes;
    private long _hits, _misses, _evictions;

    /// <param name="maxBytes">总字节预算，默认 512MB；≤0 不限。</param>
    public EncodedPageCache(long maxBytes = 512L * 1024 * 1024) => _maxBytes = maxBytes;

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long Bytes => Interlocked.Read(ref _currentBytes);
    public int Count => _map.Count;

    /// <summary>取已编码字节；未命中返回 null。返回的是同一 byte[] 引用（调用方只读写入文件）。</summary>
    public byte[]? TryGet(EncodedPageKey key)
    {
        if (_map.TryGetValue(key, out var e))
        {
            e.LastAccess = DateTime.UtcNow.Ticks;
            Interlocked.Increment(ref _hits);
            return e.Bytes;
        }
        Interlocked.Increment(ref _misses);
        return null;
    }

    /// <summary>存入已编码字节（内部直接持有引用，调用方不要修改）。</summary>
    public void Put(EncodedPageKey key, byte[] bytes)
    {
        if (bytes is null) return;
        if (_maxBytes > 0 && bytes.Length > _maxBytes) return;
        var entry = new Entry(bytes, DateTime.UtcNow.Ticks);
        if (_map.TryAdd(key, entry))
        {
            Interlocked.Add(ref _currentBytes, bytes.Length);
            Trim();
        }
        else
        {
            long oldLen = _map.TryGetValue(key, out var prev) ? prev.Bytes.Length : 0;
            _map[key] = entry;
            Interlocked.Add(ref _currentBytes, bytes.Length - oldLen);
            Trim();
        }
    }

    /// <summary>清空全部缓存。</summary>
    public void Clear()
    {
        _map.Clear();
        Interlocked.Exchange(ref _currentBytes, 0);
    }

    // 超预算时淘汰最久未访问的若干项（近似 LRU，避免逐次排序全表）
    private void Trim()
    {
        if (_maxBytes <= 0) return;
        while (Interlocked.Read(ref _currentBytes) > _maxBytes && !_map.IsEmpty)
        {
            EncodedPageKey? oldestKey = null;
            long oldestAt = long.MaxValue;
            foreach (var kv in _map)
            {
                if (kv.Value.LastAccess < oldestAt)
                {
                    oldestAt = kv.Value.LastAccess;
                    oldestKey = kv.Key;
                }
            }
            if (oldestKey is null) break;
            if (_map.TryRemove(oldestKey.Value, out var removed))
            {
                Interlocked.Add(ref _currentBytes, -removed.Bytes.Length);
                Interlocked.Increment(ref _evictions);
            }
        }
    }

    private sealed class Entry(byte[] bytes, long last)
    {
        public readonly byte[] Bytes = bytes;
        public long LastAccess = last;
    }
}

/// <summary>编码页缓存键：文档身份 + 页码 + 所有影响最终文件字节的导出参数。</summary>
public readonly record struct EncodedPageKey(
    string SourceId, int PageIndex, string ImageType, double Ppm,
    bool FastPng, PngFilterStrategy PngFilter, PngColorMode PngColor,
    bool PdfTextAsPath, bool SvgTextAsPath, bool SvgImagePassthrough,
    double TextSizeScale = 1.0, uint BackgroundArgb = 0xFFFFFFFF, bool AntiAlias = true,
    bool ReuseTemplatePicture = true, int Rotation = 0, double JpegQuality = 0.92,
    bool ClearStampBackground = false, int StampBackgroundGrayThreshold = 244)
{
    /// <summary>不带文档身份的旧构造（仅供手工测试/单文档场景；跨文档共享缓存时请用含 SourceId 的构造）。</summary>
    public EncodedPageKey(int pageIndex, string imageType, double ppm,
        bool fastPng, PngFilterStrategy pngFilter, PngColorMode pngColor,
        bool pdfTextAsPath, bool svgTextAsPath, bool svgImagePassthrough)
        : this("", pageIndex, imageType, ppm, fastPng, pngFilter, pngColor,
              pdfTextAsPath, svgTextAsPath, svgImagePassthrough) { }
}
