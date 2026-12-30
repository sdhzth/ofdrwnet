using System;
using System.Diagnostics;
using NetOfd.Core.Rendering;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>P0-性能：ManagedRasterBackend 轴对齐整数矩形自适应单采样，像素等价且更快。</summary>
public class AdaptiveSupersampleTest
{
    private static RasterSegment[] Rect(double x, double y, double w, double h) => new[]
    {
        new RasterSegment(RasterVerb.Move, new RasterPoint(x, y)),
        new RasterSegment(RasterVerb.Line, new RasterPoint(x + w, y)),
        new RasterSegment(RasterVerb.Line, new RasterPoint(x + w, y + h)),
        new RasterSegment(RasterVerb.Line, new RasterPoint(x, y + h)),
        new RasterSegment(RasterVerb.Close, new RasterPoint(x, y))
    };

    private static RasterPage Page(RasterSegment[] path, int pxW = 200, int pxH = 200)
        => new()
        {
            // 96dpi → 1mm = 96/25.4 ≈ 3.7795px；取 25.4mm 对应 96px，方便整数对齐验证
            Width = pxW * 25.4 / 96,
            Height = pxH * 25.4 / 96,
            Dpi = 96,
            Commands = new[]
            {
                new RasterCommand
                {
                    IsBackground = true,
                    Paint = new RasterPaint(new RasterColor(255, 255, 255, 255))
                },
                new RasterCommand
                {
                    Path = path,
                    Paint = new RasterPaint(new RasterColor(220, 30, 40, 255))
                }
            }
        };

    [Fact]
    public void AlignedSolidRect_IsExactAndFast()
    {
        var backend = new ManagedRasterBackend();
        // 使用恒等变换且坐标已是像素（RasterSegment 直接给像素坐标）
        var page = Page(Rect(20, 20, 100, 80));
        var bmp = backend.Render(page)!;
        Assert.Equal(200, bmp.Width);
        Assert.Equal(200, bmp.Height);
        Assert.Equal((220, 30, 40, 255), bmp.GetPixel(50, 50));
        Assert.Equal((255, 255, 255, 255), bmp.GetPixel(19, 50));
        Assert.Equal((255, 255, 255, 255), bmp.GetPixel(120, 50));

        // 大块填充（自适应单采样）耗时应低于 300ms 量级
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++) backend.Render(page);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 3000, $"20 次大矩形渲染耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void NonAlignedRect_KeepsAntialiasing()
    {
        var backend = new ManagedRasterBackend();
        var page = Page(Rect(20.25, 20.25, 40, 40));
        var bmp = backend.Render(page)!;
        // 非整数边界不得走单采样：边界像素应产生部分覆盖（非纯白、非纯红）
        var edge = bmp.GetPixel(20, 30);
        Assert.NotEqual((255, 255, 255, 255), edge);
        Assert.NotEqual((220, 30, 40, 255), edge);
        Assert.Equal((220, 30, 40, 255), bmp.GetPixel(40, 40));
    }

    [Fact]
    public void GradientRect_StillUsesSupersampling()
    {
        var backend = new ManagedRasterBackend();
        var grad = new RasterGradient(
            RasterGradientKind.Axial,
            new[] { new RasterStop(new RasterColor(255, 0, 0, 255), 0), new RasterStop(new RasterColor(0, 0, 255, 255), 1) },
            new RasterPoint(20, 20), new RasterPoint(120, 20),
            Spread: new RasterSpread(0));
        var page = new RasterPage
        {
            Width = 200 * 25.4 / 96, Height = 200 * 25.4 / 96, Dpi = 96,
            Commands = new[]
            {
                new RasterCommand { IsBackground = true, Paint = new RasterPaint(new RasterColor(255,255,255,255)) },
                new RasterCommand { Path = Rect(20, 20, 100, 80), Paint = new RasterPaint(new RasterColor(255,0,0,255), grad) }
            }
        };
        var bmp = backend.Render(page)!;
        var left = bmp.GetPixel(30, 50);
        var right = bmp.GetPixel(110, 50);
        Assert.True(left.Red > right.Red + 100, $"左红右蓝：{left} vs {right}");
        Assert.True(right.Blue > left.Blue + 100, $"左红右蓝：{left} vs {right}");
    }
}
