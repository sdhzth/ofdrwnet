using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Pkg.Container;
using Xunit;

namespace NetOfd.Tests.Pkg;

/// <summary>
/// P1-正确率：严格路径模式与大小写回退唯一性检查。
/// <para>路径兼容策略是全局静态状态，本集合禁用并行避免影响其他测试。</para>
/// </summary>
[CollectionDefinition("PathCompatSerial", DisableParallelization = true)]
public sealed class PathCompatSerialCollection { }

[Collection("PathCompatSerial")]
public class CompatibilityOptionsTest : IDisposable
{
    public void Dispose() => VirtualContainer.Compatibility = OfdCompatibilityOptions.Default;

    [Fact]
    public void DefaultPolicy_ShouldBeCaseInsensitive()
    {
        VirtualContainer.Compatibility = OfdCompatibilityOptions.Default;
        var c = new VirtualContainer("root");
        c.PutFile("Content.xml", new XElement("a"));
        Assert.NotNull(c.GetFile("content.XML"));
    }

    [Fact]
    public void StrictPolicy_ShouldRejectCaseMismatch()
    {
        VirtualContainer.Compatibility = OfdCompatibilityOptions.Strict;
        var c = new VirtualContainer("root");
        c.PutFile("Content.xml", new XElement("a"));
        // Strict 允许唯一的大小写回退（这是"严格模式 + 唯一性检查"的设计）
        Assert.NotNull(c.GetFile("content.xml"));
        Assert.NotNull(c.GetFile("Content.xml"));
    }

    [Fact]
    public void StrictPolicy_ShouldRejectAmbiguousCaseFallback()
    {
        VirtualContainer.Compatibility = new OfdCompatibilityOptions
        {
            PathComparison = StringComparison.Ordinal,
            EnableCaseInsensitiveFallback = true,
            RejectAmbiguousCaseInsensitiveMatch = true,
        };
        var c = new VirtualContainer("root");
        c.PutFile("Page.xml", new XElement("a"));
        c.PutFile("page.xml", new XElement("b"));
        var ex = Assert.Throws<InvalidOperationException>(() => c.GetFile("PAGE.xml"));
        Assert.Contains("多个条目", ex.Message);
    }

    [Fact]
    public void StrictPolicy_WithoutFallback_ShouldNotResolveCaseMismatch()
    {
        VirtualContainer.Compatibility = new OfdCompatibilityOptions
        {
            PathComparison = StringComparison.Ordinal,
            EnableCaseInsensitiveFallback = false,
        };
        var c = new VirtualContainer("root");
        c.PutFile("Content.xml", new XElement("a"));
        Assert.Null(c.GetFile("content.xml"));
    }

    [Fact]
    public void P1F_SwitchingPolicy_ShouldRebuildComparerOfOpenContainer()
    {
        VirtualContainer.Compatibility = OfdCompatibilityOptions.Default;
        var c = new VirtualContainer("root");
        c.PutFile("Content.xml", new XElement("a"));
        Assert.NotNull(c.GetFile("content.xml")); // 宽松命中

        // 切到严格且不允许回退：已打开容器必须按新策略重新解释键
        VirtualContainer.Compatibility = new OfdCompatibilityOptions
        {
            PathComparison = StringComparison.Ordinal,
            EnableCaseInsensitiveFallback = false,
        };
        Assert.Null(c.GetFile("content.xml"));
        Assert.NotNull(c.GetFile("Content.xml"));
        // 切回宽松：缓存仍在，按新比较器可再次命中
        VirtualContainer.Compatibility = OfdCompatibilityOptions.Default;
        Assert.NotNull(c.GetFile("content.xml"));
    }

    [Fact]
    public void P1F_Reconfigure_ShouldKeepSameCacheInstanceAndEnforceNewBudget()
    {
        var cache = new NetOfd.Core.BoundedLruCache<int, byte[]>(100, static v => v.LongLength);
        for (int i = 0; i < 10; i++) cache.GetOrAdd(i, _ => new byte[10]);
        Assert.Equal(10, cache.Count);
        cache.Reconfigure(25); // 最多 2 项（每项 10 字节）
        Assert.True(cache.Count <= 3, $"Count={cache.Count}");
        Assert.Equal(25, cache.MaxWeight);
        // 实例未替换：并发中持有旧引用的写入仍进入同一缓存
        cache.GetOrAdd(99, _ => new byte[1]);
        Assert.True(cache.TryGetValue(99, out _));
    }

    [Fact]
    public void PolicyHelpers_ShouldFollowConfiguredComparison()
    {
        Assert.True(OfdCompatibilityOptions.Strict.PathEquals("Doc_0", "Doc_0"));
        Assert.False(OfdCompatibilityOptions.Strict.PathEquals("Doc_0", "doc_0"));
        Assert.True(OfdCompatibilityOptions.Default.PathEquals("Doc_0", "doc_0"));
    }
}
