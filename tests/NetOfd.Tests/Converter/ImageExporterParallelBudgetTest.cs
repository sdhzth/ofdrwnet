using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// ImageExporter 并行度内存预算约束测试（对齐 ofdgo planRasterParallelWorkersMode）。
/// </summary>
public class ImageExporterParallelBudgetTest
{
    private static string MakeOfd(string name, int pages)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        using var doc = new OFDDoc(path);
        for (int i = 0; i < pages; i++)
        {
            doc.AddPage();
            doc.Add(new Paragraph().AddText($"第 {i + 1} 页").SetFontSize(10d));
        }
        return path;
    }

    private static ImageExporter NewExporter(string ofd, long budget, int maxPar, double ppm = 15)
        => new(ofd, Path.Combine(Path.GetTempPath(), "budget_imgs"), "png", ppm)
        {
            ParallelMemoryBudgetBytes = budget,
            MaxParallelism = maxPar,
        };

    [Fact]
    public void AutoParallelism_IsConstrainedByMemoryBudget()
    {
        var ofd = MakeOfd("budget_auto.ofd", 3);
        // A4 210×297mm @15ppm = 3150×4455×4B ≈ 56MB/页；×5 工作集 ≈ 280MB
        // 预算 120MB → 1 路；预算 1500MB → 5 路（受处理器数上限）
        using var small = NewExporter(ofd, 120L * 1024 * 1024, 0);
        using var large = NewExporter(ofd, 1500L * 1024 * 1024, 0);
        int s = small.EffectiveMaxParallelism(0, 3);
        int l = large.EffectiveMaxParallelism(0, 3);
        Assert.True(s >= 1 && s <= 2);
        Assert.True(l > s);
        Assert.True(l <= Environment.ProcessorCount);
    }

    [Fact]
    public void ExplicitMaxParallelism_IsHonored()
    {
        var ofd = MakeOfd("budget_explicit.ofd", 3);
        using var exp = NewExporter(ofd, 1024L * 1024 * 1024, 3);
        Assert.Equal(3, exp.EffectiveMaxParallelism(0, 3));
    }

    [Fact]
    public void SinglePage_AlwaysReturnsOne()
    {
        var ofd = MakeOfd("budget_single.ofd", 1);
        using var exp = NewExporter(ofd, 1024L * 1024 * 1024, 8);
        Assert.Equal(1, exp.EffectiveMaxParallelism(0, 1));
    }

    [Fact]
    public void ZeroBudget_DisablesConstraint()
    {
        var ofd = MakeOfd("budget_zero.ofd", 3);
        using var exp = NewExporter(ofd, 0, 2);
        Assert.Equal(2, exp.EffectiveMaxParallelism(0, 3));
    }

    [Fact]
    public void DefaultBudget_IsMemoryBound_NotProcessorCount()
    {
        var ofd = MakeOfd("budget_default.ofd", 3);
        using var exp = new ImageExporter(ofd, Path.Combine(Path.GetTempPath(), "budget_imgs"), "png", 15);
        Assert.True(exp.ParallelMemoryBudgetBytes > 0);
        Assert.Equal(0, exp.MaxParallelism);
        int effective = exp.EffectiveMaxParallelism(0, 3);
        Assert.True(effective >= 1 && effective <= Environment.ProcessorCount);
    }
}
