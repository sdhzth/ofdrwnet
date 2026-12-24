using System;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>K1 深化：轴向/径向渐变在 RasterPaint 中的无损表达与后端渲染。</summary>
public class GradientCommandTest
{
    [Fact]
    public void BuildRasterPaint_Axial_HasStopsAndPositions()
    {
        var color = new CT_Color();
        var axial = new CT_AxialShd(0, 0, 10, 0);
        axial.AddSegment(0, CT_Color.Red);
        axial.AddSegment(0.5, CT_Color.Green);
        axial.AddSegment(1, CT_Color.Blue);
        color.SetColorCluster(axial);
        // 测试不依赖 OFD 包：null 资源下纯色段可直接解析。
        var paint = GraphicLevelCompiler.BuildRasterPaint(color, null!, null, ManagedColorUtil.Black);
        Assert.NotNull(paint.Gradient);
        Assert.Equal(RasterGradientKind.Axial, paint.Gradient!.Kind);
        Assert.Equal(3, paint.Gradient.Stops.Count);
        Assert.Equal(0, paint.Gradient.Stops[0].Position);
        Assert.Equal(0.5, paint.Gradient.Stops[1].Position);
        Assert.Equal(1, paint.Gradient.Stops[2].Position);
        Assert.Equal(new RasterPoint(0, 0), paint.Gradient.Start);
        Assert.Equal(new RasterPoint(10, 0), paint.Gradient.End);
    }

    [Fact]
    public void BuildRasterPaint_Radial_HasRadii()
    {
        var color = new CT_Color();
        var radial = new CT_RadialShd { StartRadius = 2, EndRadius = 8 };
        radial.StartPoint = new NetOfd.Core.BasicType.STPos(1, 1);
        radial.EndPoint = new NetOfd.Core.BasicType.STPos(9, 9);
        radial.AddSegment(0, CT_Color.White);
        radial.AddSegment(1, CT_Color.Black);
        color.SetColorCluster(radial);
        var paint = GraphicLevelCompiler.BuildRasterPaint(color, null!, null, ManagedColorUtil.Black);
        Assert.NotNull(paint.Gradient);
        Assert.Equal(RasterGradientKind.Radial, paint.Gradient!.Kind);
        Assert.Equal(2, paint.Gradient.R0);
        Assert.Equal(8, paint.Gradient.R1);
    }

    [Fact]
    public void DefaultBackend_RendersAxialGradient()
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
                        new RasterSegment(RasterVerb.Move, new RasterPoint(0, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(10, 0)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(10, 10)),
                        new RasterSegment(RasterVerb.Line, new RasterPoint(0, 10)),
                        new RasterSegment(RasterVerb.Close, default),
                    },
                    Paint = new RasterPaint(new RasterColor(255, 255, 255, 255), new RasterGradient(
                        RasterGradientKind.Axial,
                        new[] { new RasterStop(new RasterColor(255, 0, 0, 255), 0), new RasterStop(new RasterColor(0, 0, 255, 255), 1) },
                        new RasterPoint(0, 5), new RasterPoint(10, 5))),
                }
            }
        };
        var bmp = new DefaultRasterBackend().Render(page);
        Assert.NotNull(bmp);
        Assert.True(bmp!.Pixels[(5 * 10 + 1) * 4] > bmp.Pixels[(5 * 10 + 8) * 4]); // 左红右蓝
        Assert.True(bmp.Pixels[(5 * 10 + 8) * 4 + 2] > bmp.Pixels[(5 * 10 + 1) * 4 + 2]);
    }
}
