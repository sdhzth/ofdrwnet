namespace NetOfd.Converter;

/// <summary>
/// 转换任务统一调度池（对齐 Go ofdgo <c>ConversionPool</c>，ofdgo_convert.go:140-1808）：
/// 进程级共享的并行度上限 + 图像工作集内存账本，acquire/release 记账。
/// <para>
/// 两类任务：普通转换（conversion）只受并行度约束；图像任务（image）额外受内存预算约束。
/// 与 Go 一致的"独占"语义：当无其它同类任务在跑时允许单个任务超预算独占执行，
/// 避免"工作集大于预算"的任务永久饥饿。
/// </para>
/// 本池仅做调度与记账，不限制 CLR/解析器的实际内存分配。
/// </summary>
public sealed class ConversionPool
{
    private readonly ConversionPoolOptions _options;
    private readonly object _sync = new();
    private int _active;          // 普通转换在途数
    private int _images;         // 图像任务在途数
    private long _memory;         // 图像任务已记账字节

    /// <summary>进程级共享池（零配置 = CPU 核数 / 不限内存）。可按需要整体替换。</summary>
    public static ConversionPool Shared { get; set; } = new();

    public ConversionPool(ConversionPoolOptions? options = null) => _options = options ?? new();

    /// <summary>当前有效并行上限（0 配置回退处理器数）。</summary>
    public int Parallelism => _options.Parallelism > 0 ? _options.Parallelism : Math.Max(1, Environment.ProcessorCount);

    /// <summary>当前图像内存预算（字节）。-1 = 不限；回调 AvailableMemory 与 MemoryLimit 取较小者。</summary>
    public long MemoryLimit
    {
        get
        {
            long limit = _options.MemoryLimit > 0 ? _options.MemoryLimit : -1;
            if (_options.AvailableMemory is { } cb)
            {
                long available = Math.Max(0, cb());
                if (limit < 0 || available < limit) limit = available;
            }
            return limit;
        }
    }

    /// <summary>当前在途普通转换数。</summary>
    public int ActiveConversions { get { lock (_sync) return _active; } }
    /// <summary>当前在途图像任务数。</summary>
    public int ActiveImages { get { lock (_sync) return _images; } }
    /// <summary>当前已记账的图像工作集字节。</summary>
    public long MemoryBytes { get { lock (_sync) return _memory; } }

    /// <summary>等待并占用一个普通转换槽位；返回 disposable 释放（保证一次）。</summary>
    public IDisposable AcquireConversion(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long limit = MemoryLimit;
                // 预算为 0 时仍允许一个任务推进（否则死锁）；其余受并行度约束。
                if (_active < Parallelism && (_active == 0 || limit != 0))
                {
                    _active++;
                    return new Lease(this, image: false, 0);
                }
                Monitor.Wait(_sync, 250);
            }
        }
    }

    /// <summary>等待并占用一个图像任务槽位；<paramref name="size"/> 为估算工作集字节。</summary>
    public IDisposable AcquireImage(long size, CancellationToken cancellationToken = default)
    {
        if (size < 0) size = 0;
        lock (_sync)
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long limit = MemoryLimit;
                // 无同类任务时可超预算独占；否则需满足并行度 + 内存账本
                bool allowed = _images < Parallelism
                    && (_images == 0 || limit < 0 || size <= limit - _memory);
                if (allowed)
                {
                    _images++;
                    _memory += size;
                    return new Lease(this, image: true, size);
                }
                Monitor.Wait(_sync, 250);
            }
        }
    }

    /// <summary>
    /// 按单任务工作集估算池允许的并行度（供 ImageExporter 无池路径的旧逻辑对照/测试用）。
    /// </summary>
    public int EstimateParallelism(long bytesPerTask)
    {
        long limit = MemoryLimit;
        int cap = Parallelism;
        if (limit < 0 || bytesPerTask <= 0) return cap;
        return Math.Max(1, (int)Math.Clamp(limit / bytesPerTask, 1, cap));
    }

    private void Release(bool image, long size)
    {
        lock (_sync)
        {
            if (image) { _images--; _memory -= size; }
            else _active--;
            Monitor.PulseAll(_sync);
        }
    }

    private sealed class Lease(ConversionPool pool, bool image, long size) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) pool.Release(image, size);
        }
    }
}

/// <summary>转换池配置（对齐 Go ConversionPoolOptions）。</summary>
public sealed class ConversionPoolOptions
{
    /// <summary>并行上限；≤0 表示使用处理器数。</summary>
    public int Parallelism { get; init; }
    /// <summary>图像工作集内存预算（字节）；≤0 表示不限。</summary>
    public long MemoryLimit { get; init; }
    /// <summary>动态可用内存回调（如读系统可用内存），与 MemoryLimit 取较小值。须支持并发调用。</summary>
    public Func<long>? AvailableMemory { get; init; }
}
