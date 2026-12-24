using System.Diagnostics;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Perf;

/// <summary>
/// 默认编码缓存 A/B 基准：同一 OFD 连续导出两次，对比冷/热缓存耗时与字节一致性。
/// <para>不设硬断言（CI 机器性能差异大），仅输出实测数据；需要语料时设置
/// NETOFD_CORPUS_ROOT 环境变量，否则用测试 Resource 样本。</para>
/// </summary>
public class DefaultCacheBench
{
    private readonly ITestOutputHelper _out;
    public DefaultCacheBench(ITestOutputHelper output) => _out = output;

    [Fact]
    public void DefaultEncodedCache_SecondExportIsFaster_AndByteIdentical()
    {
        var corpus = Environment.GetEnvironmentVariable("NETOFD_CORPUS_ROOT");
        var ofd = corpus is not null
            ? Path.Combine(corpus, "ofdrw-converter/src/test/resources/intro-数科.ofd")
            : Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd");
        if (!File.Exists(ofd))
        {
            _out.WriteLine($"跳过：样本不存在 {ofd}");
            return;
        }

        EncodedPageCache.Shared.Clear();
        var dir = Path.Combine(Path.GetTempPath(), "netofd_default_cache_bench");
        Directory.CreateDirectory(dir);

        static (long Ms, byte[] Bytes) Export(string ofd, string dir)
        {
            var sw = Stopwatch.StartNew();
            using var exp = new ImageExporter(ofd, dir, "png", 7.874) { FastPng = true, PngFilter = PngFilterStrategy.Speed };
            var paths = exp.Export();
            sw.Stop();
            Assert.NotEmpty(paths);
            return (sw.ElapsedMilliseconds, File.ReadAllBytes(paths[0]));
        }

        var cold = Export(ofd, dir);
        var warm = Export(ofd, dir);
        _out.WriteLine($"冷导出 {cold.Ms} ms / 热导出 {warm.Ms} ms / 加速比 {(double)cold.Ms / Math.Max(1, warm.Ms):F1}×");
        Assert.Equal(cold.Bytes, warm.Bytes);
    }
}
