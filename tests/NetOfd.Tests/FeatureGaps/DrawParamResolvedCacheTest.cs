using System;
using System.Collections.Generic;
using System.Reflection;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.FeatureGaps;

/// <summary>
/// ResourceManage 绘制参数继承链缓存测试（对齐 Java GraphicsStateResolver.chainCache）。
/// 同一 reader 内资源池稳定，解析结果应被缓存；缓存命中后再次解析返回同一实例。
/// </summary>
public class DrawParamResolvedCacheTest
{
    private static ResourceManage NewResourceManage()
    {
        // 绕过构造注入最小资源池，避免依赖真实 OFD 文件。
        var rm = (ResourceManage)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(ResourceManage));
        typeof(ResourceManage).GetField("_drawParamMap", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(rm, new Dictionary<long, CT_DrawParam>());
        typeof(ResourceManage).GetField("_drawParamMapIncludesPageRes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(rm, true);
        return rm;
    }

    [Fact]
    public void ResolvedResult_IsCached_SameInstanceOnSecondCall()
    {
        var rm = NewResourceManage();
        var map = rm.GetDrawParamMap();
        var child = new CT_DrawParam { Id = "11", ParentID = "10", LineWidth = 0.5 };
        map[11] = child;

        var first = rm.GetDrawParamResolved(new STRefID(11));

        // 修改源池后再次解析：缓存命中应返回首次结果（同一实例、值不变）。
        child.LineWidth = 9.9;
        var second = rm.GetDrawParamResolved(new STRefID(11));

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(0.5, second!.LineWidth);
    }

    [Fact]
    public void MissingId_IsCached_AsNull()
    {
        var rm = NewResourceManage();
        Assert.Null(rm.GetDrawParamResolved(new STRefID(404)));
        // 补入资源后再次查询仍为 null（已缓存未找到）——验证 null 结果也被缓存。
        rm.GetDrawParamMap()[404] = new CT_DrawParam { Id = "404", LineWidth = 1.0 };
        Assert.Null(rm.GetDrawParamResolved(new STRefID(404)));
    }

    [Fact]
    public void NullId_ReturnsNull_WithoutCaching()
    {
        var rm = NewResourceManage();
        Assert.Null(rm.GetDrawParamResolved(null));
    }
}
