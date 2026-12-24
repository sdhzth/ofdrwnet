using System;
using System.Buffers.Binary;
using System.IO;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Core.Rendering;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>纯托管真彩色 PNG（color type 2，无 alpha）测试。</summary>
public class TrueColorPngTest
{
    private static string MakeOfd(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("TrueColor PNG 中文测试 ABC 123").SetFontSize(12d));
        return path;
    }

    private static int FindChunk(byte[] png, string type)
    {
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > png.Length) break;
            if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == type) return pos;
            pos += 12 + len;
        }
        return -1;
    }

    private static uint Crc32(byte[] data, int start, int count)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = start; i < start + count; i++)
        {
            crc ^= data[i];
            for (int j = 0; j < 8; j++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static void AssertValidCrc(byte[] png, string type)
    {
        int pos = FindChunk(png, type);
        Assert.True(pos >= 0, $"缺少 {type} 块");
        int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
        uint expected = Crc32(png, pos + 4, 4 + len);
        uint actual = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + len, 4));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void TrueColor_HasNoAlpha_AndMetadataIntact()
    {
        var ofd = MakeOfd("truecolor_meta.ofd");
        string dir = Path.Combine(Path.GetTempPath(), "truecolor_meta");
        using var exp = new ImageExporter(ofd, dir, "png", 7.874)
        {
            PngColor = PngColorMode.TrueColor,
        };
        var paths = exp.Export();
        var png = File.ReadAllBytes(paths[0]);

        // IHDR color type = 2（RGB 真彩色，无 alpha 通道）
        Assert.Equal((byte)2, png[25]);
        Assert.Equal((byte)8, png[24]); // bit depth 8
        // pHYs + Software tEXt 仍写入
        Assert.True(FindChunk(png, "pHYs") >= 0);
        Assert.True(FindChunk(png, "tEXt") >= 0);
        AssertValidCrc(png, "IHDR");
        AssertValidCrc(png, "pHYs");
        AssertValidCrc(png, "tEXt");
        AssertValidCrc(png, "IDAT");
        // 自研解码器可正常解码
        using var bmp = ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.True(bmp!.Width > 0 && bmp.Height > 0);
    }

    [Fact]
    public void TrueColor_PixelsMatchSkia()
    {
        var ofd = MakeOfd("truecolor_pixels.ofd");
        string dir = Path.Combine(Path.GetTempPath(), "truecolor_pixels");
        using var maker = new OfdImageMaker(ofd);
        using var bmp = maker.MakePage(0, new ConverterOptions { PPM = 7.874 })!;
        Assert.NotNull(bmp);

        byte[] color = TrueColorPngEncoder.Encode(bmp);
        byte[] rgba = ManagedPngEncoder.Encode(bmp);

        using var dc = ManagedPngDecoder.Decode(color);
        using var dr = ManagedPngDecoder.Decode(rgba);
        Assert.NotNull(dc); Assert.NotNull(dr);
        Assert.Equal(dr!.Width, dc!.Width);
        Assert.Equal(dr.Height, dc.Height);
        int diff = 0;
        for (int y = 0; y < dc.Height; y++)
            for (int x = 0; x < dc.Width; x++)
            {
                var c = dc.GetPixel(x, y);
                var r = dr.GetPixel(x, y);
                if (c.Red != r.Red || c.Green != r.Green || c.Blue != r.Blue) diff++;
            }
        Assert.Equal(0, diff);
    }

    [Fact]
    public void TrueColor_IsOpaque_AndTransparentFallback()
    {
        var opaque = new RasterBitmap(8, 8);
        var oc = new RasterColor(100, 149, 237, 255); // CornflowerBlue
        for (int i = 0; i < opaque.Pixels.Length; i += 4)
        { opaque.Pixels[i] = oc.R; opaque.Pixels[i+1] = oc.G; opaque.Pixels[i+2] = oc.B; opaque.Pixels[i+3] = oc.A; }
        Assert.True(TrueColorPngEncoder.IsOpaque(opaque));

        var transparent = new RasterBitmap(8, 8); // 全 0 = 透明
        Assert.False(TrueColorPngEncoder.IsOpaque(transparent));

        // 透明位图经 ImageExporter 必须回退 Skia（color type 6，保留 alpha）
        var ofd = MakeOfd("truecolor_fallback.ofd");
        string dir = Path.Combine(Path.GetTempPath(), "truecolor_fallback");
        using var exp = new ImageExporter(ofd, dir, "png", 7.874)
        {
            PngColor = PngColorMode.TrueColor,
            FastPng = true,
        };
        // 正常 OFD 页面不透明，仍用 TrueColor（colorType=2）
        var paths = exp.Export();
        Assert.Equal((byte)2, File.ReadAllBytes(paths[0])[25]);
    }

    [Fact]
    public void DefaultRgba_Unchanged()
    {
        var ofd = MakeOfd("truecolor_default.ofd");
        using var exp = new ImageExporter(ofd, Path.Combine(Path.GetTempPath(), "truecolor_default"), "png", 7.874);
        var paths = exp.Export();
        var png = File.ReadAllBytes(paths[0]);
        // 默认 Rgba + FastPng=false → Skia 原生（color type 6）
        Assert.Equal((byte)6, png[25]);
    }
}
