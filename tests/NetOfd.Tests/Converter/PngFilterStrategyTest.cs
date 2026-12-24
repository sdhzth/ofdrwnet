using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// PNG 行滤波策略测试：Speed(SubUp/level3) 与 Default(NoFilters/level1) 像素须完全一致。
/// </summary>
public class PngFilterStrategyTest
{
    private static string MakeOfd(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("PNG 滤波策略像素一致性 ABC 123").SetFontSize(11d));
        return path;
    }

    [Fact]
    public void DefaultStrategy_IsSpeed()
    {
        var ofd = MakeOfd("pngfilter_default.ofd");
        using var exp = new ImageExporter(ofd, Path.Combine(Path.GetTempPath(), "pngfilter_d"), "png", 7.874);
        Assert.Equal(PngFilterStrategy.Speed, exp.PngFilter);
    }

    [Fact]
    public void SpeedAndDefault_PixelsAreIdentical()
    {
        var ofd = MakeOfd("pngfilter_pixels.ofd");
        var dir = Path.Combine(Path.GetTempPath(), "pngfilter_pixels");
        using var fast = new ImageExporter(ofd, Path.Combine(dir, "s"), "png", 7.874)
        { FastPng = true, PngFilter = PngFilterStrategy.Speed };
        using var normal = new ImageExporter(ofd, Path.Combine(dir, "d"), "png", 7.874)
        { FastPng = true, PngFilter = PngFilterStrategy.Default };
        var a = fast.Export();
        var b = normal.Export();
        Assert.Single(a);
        Assert.Single(b);
        using var ba = SKBitmap.Decode(a[0]);
        using var bb = SKBitmap.Decode(b[0]);
        Assert.NotNull(ba); Assert.NotNull(bb);
        Assert.Equal(ba!.Width, bb!.Width);
        Assert.Equal(ba.Height, bb.Height);
        for (int y = 0; y < ba.Height; y++)
            for (int x = 0; x < ba.Width; x++)
                Assert.Equal(ba.GetPixel(x, y), bb.GetPixel(x, y));
    }

    [Fact]
    public void SpeedPng_StillWritesDpi()
    {
        var ofd = MakeOfd("pngfilter_dpi.ofd");
        using var exp = new ImageExporter(ofd, Path.Combine(Path.GetTempPath(), "pngfilter_dpi"), "png", 7.874)
        { FastPng = true, PngFilter = PngFilterStrategy.Speed };
        var paths = exp.Export();
        var bytes = File.ReadAllBytes(paths[0]);
        Assert.Equal("pHYs"u8.ToArray(), bytes[37..41]);
        int pxPerMeter = (bytes[41] << 24) | (bytes[42] << 16) | (bytes[43] << 8) | bytes[44];
        Assert.Equal(7874, pxPerMeter);
    }
}
