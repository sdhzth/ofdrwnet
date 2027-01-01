using NetOfd.Converter.ManagedSkia;
using NetOfd.Core.Rendering;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// SKCanvas → RasterPage → ManagedRasterBackend 尺寸往返一致性：
/// PixelWidth 用 Ceiling(Width·Dpi/25.4) 计算，Width=1451、Dpi=25.4 时浮点噪声
/// （1451×25.4/25.4 = 1451.0000000000002）曾把页面尺寸算成 1452，
/// 与画布 1451 不一致导致 FlushToTarget 丢弃整页 → PNG 全白（Apple 报告实证）。
/// </summary>
public class RasterCanvasSizeTest
{
    [Theory]
    [InlineData(1451, 816)]
    [InlineData(1451, 1)]
    [InlineData(1449, 811)]
    [InlineData(1280, 720)]
    public void RasterPage_PixelSize_IdentityAtDpi25Point4(int w, int h)
    {
        var page = new RasterPage { Width = w, Height = h, Dpi = 25.4 };
        Assert.Equal(w, page.PixelWidth);
        Assert.Equal(h, page.PixelHeight);
    }

    [Fact]
    public void SkCanvas_FlushToBitmap_KeepsDrawnPixels_ForNoisyPageWidth()
    {
        using var bmp = new SKBitmap(1451, 816);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(255, 255, 255, 255));
        using var paint = new SKPaint { Color = new SKColor(107, 147, 172, 255), Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(10, 10, 100, 100), paint);

        // 画布渲染页尺寸必须与位图一致，FlushToTarget 才会计入位图
        var page = canvas.ToPage();
        Assert.Equal(1451, page.PixelWidth);
        Assert.Equal(816, page.PixelHeight);

        var px = bmp.GetPixel(50, 50);
        Assert.Equal(107, px.Red);
        Assert.Equal(147, px.Green);
        Assert.Equal(172, px.Blue);
        Assert.Equal(255, px.Alpha);

        // 矩形外仍为 Clear 的白色
        var outside = bmp.GetPixel(500, 500);
        Assert.Equal(255, outside.Red);
        Assert.Equal(255, outside.Green);
        Assert.Equal(255, outside.Blue);
    }
}
