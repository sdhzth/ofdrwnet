using NetOfd.Converter.ManagedSkia;
using System;
using System.IO;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// ImageExporter 默认 PNG/JPEG 路径已切到纯托管编码器后的回归测试：
/// 导出的字节必须能被自研解码器解码，且像素内容与 Skia 参考解码一致。
/// </summary>
public class ManagedExportPixelTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_managed_export_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeOfd(string name)
    {
        var path = Path.Combine(OutDir(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("纯托管导出像素验证 ABC 123").SetFontSize(12d));
        doc.Add(new Paragraph().AddText("第二行：中文渲染与图形导出").SetFontSize(9d));
        return path;
    }

    [Fact]
    public void Png_DefaultPath_DecodesWithManagedDecoder_AndMatchesSkiaPixels()
    {
        var ofd = MakeOfd("managed_png.ofd");
        var dir = Path.Combine(OutDir(), "png_out");
        using var exporter = new ImageExporter(ofd, dir, "png", ppm: 8);
        var paths = exporter.Export();
        Assert.Single(paths);

        var bytes = File.ReadAllBytes(paths[0]);
        var managed = ManagedPngDecoder.Decode(bytes);
        Assert.NotNull(managed);
        Assert.True(managed.Width > 0 && managed.Height > 0);

        // Skia 参考解码逐像素比对（PNG 无损，必须完全一致）
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.Equal(bmp.Width, managed.Width);
        Assert.Equal(bmp.Height, managed.Height);
        for (int y = 0; y < managed.Height; y += 7)
            for (int x = 0; x < managed.Width; x += 7)
            {
                var p = bmp.GetPixel(x, y);
                var q = managed.GetPixel(x, y);
                Assert.Equal((p.Red, p.Green, p.Blue, p.Alpha), (q.Red, q.Green, q.Blue, q.Alpha));
            }
    }

    [Fact]
    public void Jpeg_DefaultPath_DecodesWithManagedDecoder()
    {
        var ofd = MakeOfd("managed_jpg.ofd");
        var dir = Path.Combine(OutDir(), "jpg_out");
        using var exporter = new ImageExporter(ofd, dir, "jpg", ppm: 8) { JpegQuality = 0.9 };
        var paths = exporter.Export();
        Assert.Single(paths);

        var bytes = File.ReadAllBytes(paths[0]);
        Assert.True(ManagedJpegDecoder.IsJpeg(bytes));
        var managed = ManagedJpegDecoder.Decode(bytes);
        Assert.NotNull(managed);
        Assert.True(managed.Width > 0 && managed.Height > 0);

        // 有损 JPEG：与 Skia 解码比较，只允许小的量化误差
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.Equal(bmp.Width, managed.Width);
        Assert.Equal(bmp.Height, managed.Height);
        int checkedCount = 0, maxDiff = 0;
        for (int y = 0; y < managed.Height; y += 11)
            for (int x = 0; x < managed.Width; x += 11)
            {
                var p = bmp.GetPixel(x, y);
                var q = managed.GetPixel(x, y);
                maxDiff = Math.Max(maxDiff,
                    Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue))));
                checkedCount++;
            }
        Assert.True(checkedCount > 0);
        Assert.True(maxDiff <= 24, $"自研 JPEG 解码与 Skia 差异过大：{maxDiff}");
    }

    /// <summary>BMP / GIF / WebP 导出必须能被 Skia 解码，尺寸正确，且无损格式像素与 PNG 参考一致。</summary>
    [Theory]
    [InlineData("bmp")]
    [InlineData("webp")]
    public void LosslessFormats_ExportAndMatchPngPixels(string type)
    {
        var ofd = MakeOfd($"managed_{type}.ofd");
        var dir = Path.Combine(OutDir(), $"{type}_out");
        using var exporter = new ImageExporter(ofd, dir, type, ppm: 8);
        var paths = exporter.Export();
        Assert.Single(paths);

        var bytes = File.ReadAllBytes(paths[0]);
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.True(bmp.Width > 0 && bmp.Height > 0);

        // 同文档 PNG 导出作为像素参考（PNG 已验证为逐像素一致）
        var pngDir = Path.Combine(OutDir(), $"{type}_png_ref");
        using var pngExporter = new ImageExporter(ofd, pngDir, "png", ppm: 8);
        var pngPaths = pngExporter.Export();
        Assert.Single(pngPaths);
        using var png = SKBitmap.Decode(File.ReadAllBytes(pngPaths[0]));
        Assert.NotNull(png);
        Assert.Equal(png.Width, bmp.Width);
        Assert.Equal(png.Height, bmp.Height);

        int checkedCount = 0;
        for (int y = 0; y < bmp.Height; y += 5)
            for (int x = 0; x < bmp.Width; x += 5)
            {
                var p = bmp.GetPixel(x, y);
                var q = png.GetPixel(x, y);
                Assert.Equal((p.Red, p.Green, p.Blue, p.Alpha), (q.Red, q.Green, q.Blue, q.Alpha));
                checkedCount++;
            }
        Assert.True(checkedCount > 0);
    }

    [Fact]
    public void Gif_ExportDecodesWithCorrectSize()
    {
        var ofd = MakeOfd("managed_gif.ofd");
        var dir = Path.Combine(OutDir(), "gif_out");
        using var exporter = new ImageExporter(ofd, dir, "gif", ppm: 8);
        var paths = exporter.Export();
        Assert.Single(paths);

        var bytes = File.ReadAllBytes(paths[0]);
        Assert.True(bytes.Length >= 6);
        Assert.Equal("GIF89a", System.Text.Encoding.ASCII.GetString(bytes, 0, 6));
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.True(bmp.Width > 0 && bmp.Height > 0);
    }

    /// <summary>ManagedWebpEncoder 对单符号树/多符号简单树/大图必须逐像素一致。</summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(4, 4)]
    [InlineData(17, 13)]
    [InlineData(64, 48)]
    [InlineData(256, 192)]
    public void WebpEncoder_RandomRgba_PixelPerfect(int width, int height)
    {
        var rnd = new Random(width * 1000 + height);
        var src = new byte[width * height * 4];
        rnd.NextBytes(src);
        var raster = new NetOfd.Core.Rendering.RasterBitmap(width, height, src);
        var bytes = ManagedWebpEncoder.Encode(raster);

        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.Equal(width, bmp.Width);
        Assert.Equal(height, bmp.Height);
        for (int i = 0, p = 0; i < width * height; i++, p += 4)
        {
            var c = bmp.GetPixel(i % width, i / width);
            // Skia WebP 解码对半透明像素做 alpha 预乘，只核对 alpha 与不透明像素 RGB
            Assert.Equal(src[p + 3], c.Alpha);
            if (src[p + 3] == 255)
                Assert.Equal((src[p], src[p + 1], src[p + 2]), (c.Red, c.Green, c.Blue));
        }
    }

    /// <summary>
    /// 回归：无约束 Huffman 深度超过 VP8L 上限 15 时，旧实现用 Math.Min 硬截断
    /// 导致 Kraft 和 &gt; 1、canonical 码字重叠、位流从某像素起整体错位。
    /// 用 Fibonacci 频率构造强制超深的分布，验证仍逐像素无损。
    /// </summary>
    [Fact]
    public void WebpEncoder_DepthLimitedHuffman_PixelPerfect()
    {
        int width = 512, height = 256;
        var src = new byte[width * height * 4];
        var fib = new int[24];
        fib[0] = fib[1] = 1;
        for (int i = 2; i < fib.Length; i++) fib[i] = Math.Min(100000, fib[i - 1] + fib[i - 2]);
        int idx = 0;
        for (int i = 0; i < fib.Length; i++)
            for (int j = 0; j < fib[i] && idx < width * height; j++, idx++)
            {
                int p = idx * 4;
                src[p] = src[p + 1] = src[p + 2] = (byte)(i & 0xFF);
                src[p + 3] = 255;
            }
        for (; idx < width * height; idx++) { int p = idx * 4; src[p + 3] = 255; }

        var bytes = ManagedWebpEncoder.Encode(new NetOfd.Core.Rendering.RasterBitmap(width, height, src));
        using var bmp = SKBitmap.Decode(bytes);
        Assert.NotNull(bmp);
        Assert.Equal(width, bmp.Width);
        Assert.Equal(height, bmp.Height);
        for (int i = 0, p = 0; i < width * height; i++, p += 4)
        {
            var c = bmp.GetPixel(i % width, i / width);
            Assert.Equal((src[p], src[p + 1], src[p + 2], src[p + 3]),
                (c.Red, c.Green, c.Blue, c.Alpha));
        }
    }
}
