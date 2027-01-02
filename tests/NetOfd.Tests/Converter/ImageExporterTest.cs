using NetOfd.Converter.ManagedSkia;
using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Layout.Element.Canvas;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// OFD → 图像 导出测试（对应 Java ofdrw-converter ImageExporter 功能）。
/// 验证：生成 OFD → 渲染为 PNG → 文件存在且尺寸正确。
/// </summary>
public class ImageExporterTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_converter_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Out(string name) => Path.Combine(OutDir(), name);

    // ── 1. 通过布局引擎生成含文字的 OFD，并渲染为 PNG ─────────────
    [Fact]
    public void LayoutDoc_ExportToPng_ShouldProduceImage()
    {
        var ofdPath = Out("layout_export.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.Add(new Paragraph().AddText("你好，OFD 图像导出测试！").SetFontSize(12d));
            doc.Add(new Paragraph().AddText("English text rendering check.").SetFontSize(8d));
            doc.Add(new Paragraph().AddText("第二段：这是 netofd .NET 移植版渲染验证").SetFontSize(6d));
        }

        var imgDir = Path.Combine(Out("imgs_layout"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 15);
        var paths = exporter.Export();

        Assert.Single(paths);
        Assert.True(File.Exists(paths[0]), "应生成 PNG 文件");

        // 210mm * 15ppm = 3150; 297mm * 15ppm = 4455
        var info = SKBitmapLoader.Load(paths[0]);
        Assert.Equal(3150, info.Width);
        Assert.Equal(4455, info.Height);
    }

    // ── 2. 通过 DrawContext 生成含路径/文字的 OFD，并渲染 ─────────
    [Fact]
    public void CanvasDoc_ExportToPng_ShouldRenderShapes()
    {
        var ofdPath = Out("canvas_export.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.AddPage();
            var ctx = doc.CreateDrawContext(new STBox(0, 0, 210, 297));

            // 填充矩形
            ctx.FillStyle = "#ff0000";
            ctx.FillRect(10, 10, 100, 50);
            // 描边矩形
            ctx.StrokeStyle = "#0000ff";
            ctx.LineWidth = 1;
            ctx.StrokeRect(10, 80, 100, 50);
            // 文字（DrawContext 路径不带 Boundary，使用绝对坐标）
            ctx.FillStyle = "#000000";
            ctx.Font = "12mm SimSun";
            ctx.FillText("测试矩形与文字", 10, 160);
        }

        var imgDir = Path.Combine(Out("imgs_canvas"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 10);
        var paths = exporter.Export();

        Assert.Single(paths);
        Assert.True(File.Exists(paths[0]));

        // 210*10=2100; 297*10=2970
        var info = SKBitmapLoader.Load(paths[0]);
        Assert.Equal(2100, info.Width);
        Assert.Equal(2970, info.Height);

        // 验证红色填充矩形确实渲染到画布上（按像素统计，避免依赖具体坐标翻转）
        using var bmp = SKBitmap.Decode(paths[0]);
        Assert.NotNull(bmp);
        int redCount = 0;
        for (int y = 0; y < bmp.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (px.Red > 200 && px.Green < 60 && px.Blue < 60) redCount++;
            }
        Assert.True(redCount > 100, $"应渲染出红色填充矩形，实际红色像素数: {redCount}");
    }

    // ── 3. 自定义 DPI / PPM ────────────────────────────────────
    [Fact]
    public void Export_WithCustomPPM_ShouldMatchDimensions()
    {
        var ofdPath = Out("ppm_export.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.Add(new Paragraph().AddText("分辨率测试").SetFontSize(10d));
        }

        var imgDir = Path.Combine(Out("imgs_ppm"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 8);
        exporter.SetDPI(200); // 200 DPI ≈ 7.874 ppm
        var paths = exporter.Export();

        Assert.Single(paths);
        var info = SKBitmapLoader.Load(paths[0]);
        // 210 * 7.874 ≈ 1653.5 -> 1654; 297 * 7.874 ≈ 2338.6 -> 2339
        Assert.Equal(1654, info.Width);
        Assert.Equal(2339, info.Height);
    }

    // ── 4. 多页文档逐页导出 ────────────────────────────────────
    [Fact]
    public void MultiPageDoc_ExportAllPages_ShouldProduceOnePerPage()
    {
        var ofdPath = Out("multipage_export.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            // 第 1 页
            doc.AddPage();
            var ctx0 = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
            ctx0.FillText("第 1 页内容", 10, 50);
            // 第 2 页
            doc.AddPage();
            var ctx1 = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
            ctx1.FillText("第 2 页内容", 10, 50);
        }

        var imgDir = Path.Combine(Out("imgs_multi"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 15);
        var paths = exporter.Export();

        Assert.Equal(2, paths.Count);
        Assert.All(paths, p => Assert.True(File.Exists(p)));
        Assert.Equal(3150, SKBitmapLoader.Load(paths[0]).Width);
        Assert.Equal(4455, SKBitmapLoader.Load(paths[1]).Height);
    }

    // ── 并行导出：多页文档应产出与页数一致且有效的 PNG ─────────────
    [Fact]
    public void ParallelExport_MultiPage_ShouldProduceAllPages()
    {
        var ofdPath = Out("parallel_export.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.AddPage();
            doc.AddPage();
            doc.AddPage();
            doc.Add(new Paragraph().AddText("并行导出测试").SetFontSize(10d));
        }

        var imgDir = Path.Combine(Out("imgs_parallel"));
        using var exporter = new ImageExporter(ofdPath, imgDir, "png", ppm: 8) { ParallelExport = true };
        var paths = exporter.Export();

        Assert.Equal(3, paths.Count);
        Assert.All(paths, p => Assert.True(File.Exists(p), "应生成 PNG 文件"));
        Assert.All(paths, p => Assert.True(SKBitmapLoader.Load(p).Width > 0, "PNG 应可解码"));
    }

    // ── DPI 元数据（PNG pHYs / JPEG JFIF APP0）────────────────────
    [Fact]
    public void ExportPng_ShouldWritePhysChunk()
    {
        var ofdPath = Out("dpi_png.ofd");
        using (var doc = new OFDDoc(ofdPath))
            doc.Add(new Paragraph().AddText("DPI 元数据").SetFontSize(12d));

        var dir = Out("dpi_png_imgs");
        var ppm = 7.874; // ≈200 DPI
        var paths = ConvertHelper.ToImage(ofdPath, dir, "png", ppm);
        var bytes = File.ReadAllBytes(paths[0]);

        // PNG 签名(8) + IHDR(4len+4type+13data+4crc=25) 之后应为 pHYs 块
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        Assert.Equal("pHYs"u8.ToArray(), bytes[37..41]);
        int pxPerMeter = (int)((bytes[41] << 24) | (bytes[42] << 16) | (bytes[43] << 8) | bytes[44]);
        Assert.Equal(7874, pxPerMeter); // ppm × 1000
        Assert.Equal(7874, (int)((bytes[45] << 24) | (bytes[46] << 16) | (bytes[47] << 8) | bytes[48]));
        Assert.Equal(1, bytes[49]);     // unit = meter（X/Y 各 4 字节之后）
        Assert.True(SKBitmapLoader.Load(paths[0]).Width > 0, "写入 pHYs 后仍可正常解码");
    }

    // ── ToImageFast（并行 + FastPng）：像素须与默认路径逐像素一致 ──
    [Fact]
    public void ToImageFast_PixelsIdenticalToDefault()
    {
        var ofdPath = Out("fast_pixels.ofd");
        using (var doc = new OFDDoc(ofdPath))
        {
            doc.AddPage();
            doc.AddPage();
            doc.Add(new Paragraph().AddText("快速导出像素一致性验证 ABC 123").SetFontSize(11d));
            doc.Add(new Paragraph().AddText("第二页：中文与 English mixed 8.5").SetFontSize(9d));
        }

        var ppm = 7.874;
        var normalDir = Out("fast_pixels_normal");
        var fastDir = Out("fast_pixels_fast");
        var normal = ConvertHelper.ToImage(ofdPath, normalDir, "png", ppm);
        var fast = ConvertHelper.ToImageFast(ofdPath, fastDir, "png", ppm);

        Assert.Equal(normal.Count, fast.Count);
        Assert.Equal(2, fast.Count);

        for (int i = 0; i < normal.Count; i++)
        {
            using var a = SKBitmap.Decode(normal[i]);
            using var b = SKBitmap.Decode(fast[i]);
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.Equal(a!.Width, b!.Width);
            Assert.Equal(a.Height, b.Height);
            for (int y = 0; y < a.Height; y++)
                for (int x = 0; x < a.Width; x++)
                    Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
        }
    }

    // ── ToImageFast：PNG 快速编码仍须写入 pHYs DPI 元数据 ──────────
    [Fact]
    public void ToImageFast_PngStillWritesDpi()
    {
        var ofdPath = Out("fast_dpi.ofd");
        using (var doc = new OFDDoc(ofdPath))
            doc.Add(new Paragraph().AddText("快速编码 DPI").SetFontSize(12d));

        var paths = ConvertHelper.ToImageFast(ofdPath, Out("fast_dpi_imgs"), "png", 7.874);
        var bytes = File.ReadAllBytes(paths[0]);
        Assert.Equal("pHYs"u8.ToArray(), bytes[37..41]);
        int pxPerMeter = (int)((bytes[41] << 24) | (bytes[42] << 16) | (bytes[43] << 8) | bytes[44]);
        Assert.Equal(7874, pxPerMeter);
    }

    [Fact]
    public void ExportJpeg_ShouldWriteJfifDensity()
    {
        var ofdPath = Out("dpi_jpg.ofd");
        using (var doc = new OFDDoc(ofdPath))
            doc.Add(new Paragraph().AddText("JFIF 密度").SetFontSize(12d));

        var dir = Out("dpi_jpg_imgs");
        var paths = ConvertHelper.ToImage(ofdPath, dir, "jpg", 7.874);
        var bytes = File.ReadAllBytes(paths[0]);

        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xD8, bytes[1]); // SOI
        Assert.Equal(0xE0, bytes[3]); // APP0
        Assert.Equal("JFIF"u8.ToArray(), bytes[6..10]);
        Assert.Equal(1, bytes[13]);   // units = dpi（'J' 后 7 字节）
        int dpi = (bytes[14] << 8) | bytes[15];
        Assert.Equal(200, dpi);       // 7.874 × 25.4 ≈ 200
        Assert.True(SKBitmapLoader.Load(paths[0]).Width > 0, "写入 JFIF 后仍可正常解码");
    }
}

/// <summary>
/// 轻量帮助类：读取 PNG 尺寸（避免在本测试直接依赖 SKBitmap 的 Dispose 细节）。
/// </summary>
internal static class SKBitmapLoader
{
    public static (int Width, int Height) Load(string path)
    {
        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream);
        Assert.NotNull(codec);
        var info = codec.Info;
        return (info.Width, info.Height);
    }
}
