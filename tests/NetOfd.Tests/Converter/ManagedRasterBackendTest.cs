using System;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P0：纯托管光栅后端对照测试。与 Skia 默认后端逐像素比对（需处理 BGRA/RGBA 通道序）。
/// </summary>
public class ManagedRasterBackendTest
{
    private static RasterPage FillPage() => new()
    {
        Width = 10, Height = 10, Dpi = 25.4,
        Commands = new[]
        {
            new RasterCommand
            {
                Path = new[]
                {
                    new RasterSegment(RasterVerb.Move, new RasterPoint(2, 2)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(8, 2)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(8, 8)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(2, 8)),
                    new RasterSegment(RasterVerb.Close, default),
                },
                Paint = new RasterPaint(new RasterColor(255, 0, 0, 255)),
            }
        }
    };

    private static RasterPage GradientPage() => new()
    {
        Width = 10, Height = 10, Dpi = 25.4,
        Commands = new[]
        {
            new RasterCommand
            {
                Path = new[]
                {
                    new RasterSegment(RasterVerb.Move, new RasterPoint(1, 1)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(9, 1)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(9, 9)),
                    new RasterSegment(RasterVerb.Line, new RasterPoint(1, 9)),
                    new RasterSegment(RasterVerb.Close, default),
                },
                Paint = new RasterPaint(new RasterColor(0, 0, 0, 255), new RasterGradient(
                    RasterGradientKind.Axial,
                    new[] { new RasterStop(new RasterColor(255, 0, 0, 255), 0),
                            new RasterStop(new RasterColor(0, 0, 255, 255), 1) },
                    new RasterPoint(1, 1), new RasterPoint(9, 1))),
            }
        }
    };

    private static RasterPage ImagePage()
    {
        var pixels = new byte[2 * 2 * 4];
        for (int i = 0; i < 4; i++)
        {
            pixels[i * 4] = 255;       // R
            pixels[i * 4 + 3] = 255; // A
        }
        return new RasterPage
        {
            Width = 10, Height = 10, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Image = new RasterBitmap(2, 2, pixels),
                    Transform = RasterMatrix.Scale(3, 3),
                }
            }
        };
    }

    [Fact]
    public void ManagedBackend_FilledPath_MatchesSkiaClosely()
    {
        var skia = new DefaultRasterBackend().Render(FillPage())!;
        var managed = new ManagedRasterBackend().Render(FillPage())!;
        var (mean, max) = Diff(skia, managed);
        Assert.True(mean < 2, $"平均差 {mean:F2} 应 <2");
        Assert.Equal(0, max);
        Assert.True(max <= 255, $"最大差 {max} 越界");
        Assert.Equal((byte)255, managed.Pixels[(5 * 10 + 5) * 4]);
        Assert.Equal((byte)0, managed.Pixels[(5 * 10 + 5) * 4 + 1]);
        Assert.Equal((byte)0, managed.Pixels[3]);
    }

    [Fact]
    public void ManagedBackend_Gradient_MatchesSkiaClosely()
    {
        var skia = new DefaultRasterBackend().Render(GradientPage())!;
        var managed = new ManagedRasterBackend().Render(GradientPage())!;
        var (mean, _) = Diff(skia, managed);
        Assert.True(mean < 2, $"渐变平均差 {mean:F2} 应 <2");
    }

    [Fact]
    public void ManagedBackend_Image_RendersRedBlock()
    {
        var managed = new ManagedRasterBackend().Render(ImagePage())!;
        Assert.Equal((byte)255, managed.Pixels[(4 * 10 + 4) * 4]);
        Assert.Equal((byte)0, managed.Pixels[(4 * 10 + 4) * 4 + 1]);
        Assert.Equal((byte)255, managed.Pixels[(4 * 10 + 4) * 4 + 3]);
    }

    [Fact]
    public void ManagedBackend_MultiContourHole_NotFilled()
    {
        // 外框顺时针 + 内孔逆时针（nonzero winding）；孔中心必须保持背景色。
        // 回归：Flatten 曾把多子轮廓连成单一多边形，导致字形内孔被填成实心块。
        var page = new RasterPage
        {
            Width = 10, Height = 10, Dpi = 25.4,
            Commands = new[]
            {
                new RasterCommand
                {
                    Path = new[]
                    {
                        new RasterSegment(RasterVerb.Move, new RasterPoint(1, 1)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(9, 1)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(9, 9)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(1, 9)),
                        new RasterSegment(RasterVerb.Close, default),
                        new RasterSegment(RasterVerb.Move, new RasterPoint(4, 4)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(4, 6)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(6, 6)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(6, 4)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(255, 0, 0, 255)),
                }
            }
        };
        var managed = new ManagedRasterBackend().Render(page)!;
        Assert.Equal((byte)255, managed.Pixels[(2 * 10 + 2) * 4]);     // 外框内：红
        Assert.Equal((byte)0, managed.Pixels[(5 * 10 + 5) * 4]);       // 内孔：背景
        Assert.Equal((byte)0, managed.Pixels[(5 * 10 + 5) * 4 + 3]);    // 内孔：完全透明（未被填充）
    }

    [Fact]
    public void ManagedBackend_RegisteredUnderOwnName()
    {
        DefaultRenderBackends.RegisterManagedRaster();
        var b = RenderBackendRegistry.Create(RenderBackendNames.ManagedRaster);
        Assert.Equal(RenderBackendNames.ManagedRaster, b.Raster!.Name);
        Assert.IsType<ManagedRasterBackend>(b.Raster);
        Assert.IsType<ManagedRasterBackend>(b.Scene);
    }

    [Fact]
    public void ManagedBackend_HairlineStroke_DoesNotInflateToFullPixel()
    {
        // zsbk 等由 PDF 转 OFD 的文档用 LineWidth=0.003 + CTM=0.3528 绘制轮廓字路径，
        // 设备线宽约 0.004px；若把 half 下限设成 0.5px，路径描边会膨胀成 1px 粗线，
        // 与 TextObject 叠加后字形显著变粗（zsbk PNG PSNR 18.0→21.1dB 实证）。
        static int Ink(double strokeWidth)
        {
            var page = new RasterPage
            {
                Width = 20, Height = 20, Dpi = 25.4,
                Commands = new[]
                {
                    new RasterCommand
                    {
                        Path = new[]
                        {
                            new RasterSegment(RasterVerb.Move, new RasterPoint(2, 10.125)),
                            new RasterSegment(RasterVerb.Line, new RasterPoint(18, 10.125)),
                        },
                        Paint = new RasterPaint(new RasterColor(0, 0, 0, 255)),
                        Stroke = new StrokeOptions(strokeWidth, new RasterPaint(new RasterColor(0, 0, 0, 255))),
                    }
                }
            };
            var bmp = new ManagedRasterBackend().Render(page)!;
            int ink = 0;
            for (int i = 0; i < bmp.Pixels.Length; i += 4)
                ink += bmp.Pixels[i + 3];
            return ink;
        }

        int faint = Ink(0.004);   // zsbk 轮廓字实际设备线宽，应几乎不可见（绝不膨胀成 1px）
        int thin = Ink(0.15);     // 可见 hairline
        int normal = Ink(1.0);
        Assert.True(thin > 0, "hairline 应可见");
        Assert.True(faint < normal / 2, $"极细描边不应膨胀为整像素粗线：faint={faint}, normal={normal}");
        Assert.True(thin < normal / 3, $"hairline 不应膨胀为常规线宽：thin={thin}, normal={normal}");
    }

    [Fact]
    public void ManagedBackend_FractionalStrip_UsesExactAreaCoverage()
    {
        // 解析面积覆盖：宽 0.10px 的竖条在像素列 [2,3] 内只应得到 10% 覆盖率（alpha≈26），
        // 4×4 点采样会把落在条内的 2.375 子采样列判为整列命中（25%→alpha≈64），量化误差 15%。
        // 该测试锁定 FillPolygon 的「子扫描线填充区间 ∩ 像素列面积」语义。
        static byte AlphaAt(double x0, double x1)
        {
            var page = new RasterPage
            {
                Width = 10, Height = 10, Dpi = 25.4,
                Commands = new[]
                {
                    new RasterCommand
                    {
                        Path = new[]
                        {
                            new RasterSegment(RasterVerb.Move, new RasterPoint(x0, 2)),
                            new RasterSegment(RasterVerb.Line, new RasterPoint(x1, 2)),
                            new RasterSegment(RasterVerb.Line, new RasterPoint(x1, 8)),
                            new RasterSegment(RasterVerb.Line, new RasterPoint(x0, 8)),
                            new RasterSegment(RasterVerb.Close, default),
                        },
                        Paint = new RasterPaint(new RasterColor(0, 0, 0, 255)),
                    }
                }
            };
            var bmp = new ManagedRasterBackend().Render(page)!;
            return bmp.Pixels[(5 * 10 + 2) * 4 + 3];
        }

        int thin = AlphaAt(2.30, 2.40);   // 0.10px 宽 → 10%
        Assert.InRange(thin, 24, 28);
        int half = AlphaAt(2.0, 2.5);     // 0.50px 宽 → 50%（对齐列边界）
        Assert.InRange(half, 126, 130);
        int full = AlphaAt(2.0, 3.0);     // 1.00px 宽 → 100%
        Assert.Equal((byte)255, full);
    }

    [Fact]
    public void ManagedBackend_NoSkiaTypes_SceneRepeatableAndRenderInto()
    {
        var backend = new ManagedRasterBackend();
        Assert.Equal(RenderBackendNames.ManagedRaster, backend.Name);
        var page = FillPage();
        Assert.False(backend.RenderInto(page, new RasterBitmap(1, 1)));
        var target = new RasterBitmap(10, 10);
        Assert.True(backend.RenderInto(page, target));
        var scene = backend.Prepare(page, RasterColorSpace.Default);
        var a = scene.Render(); var b = scene.Render();
        Assert.NotSame(a, b);
        Assert.Equal(a.Pixels, b.Pixels);
    }

    /// <summary>两个后端均输出 RGBA8888（DefaultRasterBackend 已在读回时交换 R/B）。</summary>
    private static (double Mean, int Max) Diff(RasterBitmap skia, RasterBitmap managed)
    {
        Assert.Equal(skia.Width, managed.Width);
        Assert.Equal(skia.Height, managed.Height);
        long sum = 0; int max = 0, n = 0;
        for (int i = 0; i < skia.Pixels.Length; i += 4)
        {
            for (int c = 0; c < 4; c++)
            {
                int d = Math.Abs(skia.Pixels[i + c] - managed.Pixels[i + c]);
                sum += d; if (d > max) max = d; n++;
            }
        }
        return ((double)sum / n, max);
    }
}
