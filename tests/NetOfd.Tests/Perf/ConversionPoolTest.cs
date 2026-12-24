using System.Diagnostics;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Perf;

/// <summary>统一转换池：并行度上限、图像内存账本、独占与取消语义，以及 ImageExporter 接入后的字节一致性。</summary>
public class ConversionPoolTest
{
    [Fact]
    public async Task Parallelism_Limit_IsEnforced()
    {
        var pool = new ConversionPool(new ConversionPoolOptions { Parallelism = 2 });
        var watcher = new PeakWatcher();
        var tasks = Enumerable.Range(0, 12).Select(_ => Task.Run(() =>
        {
            using var lease = pool.AcquireConversion();
            watcher.Enter(); Thread.Sleep(5); watcher.Exit();
        })).ToArray();
        await Task.WhenAll(tasks);
        Assert.True(watcher.Peak <= 2, $"峰值并发 {watcher.Peak} 超过池上限 2");
        Assert.True(watcher.Peak >= 1);
        Assert.Equal(0, pool.ActiveConversions); // 全部释放
    }

    private sealed class PeakWatcher
    {
        private int _cur, _peak;
        public int Peak => Volatile.Read(ref _peak);
        public void Enter() { int n = Interlocked.Increment(ref _cur); int p; while (n > (p = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, n, p) != p) { } }
        public void Exit() => Interlocked.Decrement(ref _cur);
    }

    [Fact]
    public void ImageMemoryBudget_IsBookkept_AndReleased()
    {
        var pool = new ConversionPool(new ConversionPoolOptions { Parallelism = 2, MemoryLimit = 100 });
        var l1 = pool.AcquireImage(60, TestContext.Current.CancellationToken);
        Assert.Equal(60, pool.MemoryBytes);
        var l2 = pool.AcquireImage(40, TestContext.Current.CancellationToken);
        Assert.Equal(100, pool.MemoryBytes);
        Assert.Equal(2, pool.ActiveImages);
        l1.Dispose();
        Assert.Equal(40, pool.MemoryBytes);
        l2.Dispose();
        Assert.Equal(0, pool.MemoryBytes);
        Assert.Equal(0, pool.ActiveImages);
    }

    [Fact]
    public void SingleOversizedImage_CanRunExclusively()
    {
        // 工作集 > 预算：无同类任务在跑时应允许独占（Go 的 "超预算图像可独占运行"）
        var pool = new ConversionPool(new ConversionPoolOptions { Parallelism = 1, MemoryLimit = 10 });
        using var lease = pool.AcquireImage(1000, TestContext.Current.CancellationToken);
        Assert.Equal(1000, pool.MemoryBytes);
    }

    [Fact]
    public void Acquire_RespectsCancellation()
    {
        var pool = new ConversionPool(new ConversionPoolOptions { Parallelism = 1 });
        using var held = pool.AcquireConversion(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(100);
        // 持有一个槽位且上限=1 → 第二个 acquire 应超时抛 OperationCanceledException
        Assert.ThrowsAny<OperationCanceledException>(() => pool.AcquireConversion(cts.Token));
    }

    [Fact]
    public void ImageExporter_WithPool_OutputByteIdentical_AndNoLeak()
    {
        // 构造 3 页 OFD（不能复用 ConvertHelper 以免缓存串味）
        var ofd = Path.Combine(Path.GetTempPath(), "pool_export.ofd");
        using (var doc = new NetOfd.Layout.OFDDoc(ofd))
        {
            doc.AddPage(); doc.AddPage(); doc.AddPage();
            doc.Add(new NetOfd.Layout.Element.Paragraph().AddText("统一调度池测试").SetFontSize(10d));
        }
        var pool = new ConversionPool(new ConversionPoolOptions { Parallelism = 2, MemoryLimit = 512L * 1024 * 1024 });
        string dir1 = Path.Combine(Path.GetTempPath(), "pool_out_1");
        string dir2 = Path.Combine(Path.GetTempPath(), "pool_out_2");
        using (var exp = new ImageExporter(ofd, dir1, "png", 8) { ParallelExport = true, Pool = pool })
            Assert.Equal(3, exp.Export().Count);
        Assert.Equal(0, pool.ActiveImages);
        Assert.Equal(0, pool.MemoryBytes);
        using (var exp = new ImageExporter(ofd, dir2, "png", 8) { ParallelExport = true })
            Assert.Equal(3, exp.Export().Count);
        for (int i = 0; i < 3; i++)
            Assert.Equal(File.ReadAllBytes(Path.Combine(dir1, $"{i}.png")), File.ReadAllBytes(Path.Combine(dir2, $"{i}.png")));
    }

    [Fact]
    public void AvailableMemoryCallback_ShrinksLimit()
    {
        long available = 50;
        var pool = new ConversionPool(new ConversionPoolOptions { MemoryLimit = 1000, AvailableMemory = () => available });
        Assert.Equal(50, pool.MemoryLimit);
        available = 20;
        Assert.Equal(20, pool.MemoryLimit);
    }
}
