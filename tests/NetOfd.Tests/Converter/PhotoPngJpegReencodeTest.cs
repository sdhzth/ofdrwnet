using NetOfd.Converter;
using NetOfd.Core.Rendering;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 照片类 PNG → JPEG 有损重编码（OFD→PDF 体积优化）。
/// 背景：地理/扫描类文档把照片存成 PNG，RGBA+Flate 后 PDF 体积爆炸
/// （实测 84MB OFD → 74.9MB PDF，imgRGBA 68.5MB）；照片判定后转 JPEG 85 → 28.3MB。
/// </summary>
public class PhotoPngJpegReencodeTest(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _out = output;

    // ── IsPhotographic 判定 ──────────────────────────────────────────

    [Fact]
    public void NoiseBitmap_IsPhotographic()
    {
        using var bmp = PhotoRaster(300, 200);
        Assert.True(OwnPdfImageRenderer.IsPhotographic(bmp));
    }

    [Fact]
    public void FlatColorBitmap_IsNotPhotographic()
    {
        var bmp = new RasterBitmap(300, 200);
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
        {
            bmp.Pixels[i] = 30; bmp.Pixels[i + 1] = 90; bmp.Pixels[i + 2] = 160; bmp.Pixels[i + 3] = 255;
        }
        Assert.False(OwnPdfImageRenderer.IsPhotographic(bmp));
    }

    [Fact]
    public void BitmapWithAlpha_IsNotPhotographic()
    {
        // 噪声图案但带透明像素：JPEG 无法携带 alpha，必须走 RGBA+SMask 无损路径
        var bmp = new RasterBitmap(300, 200);
        var rnd = new Random(42);
        for (int y = 0; y < bmp.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
            {
                int k = (y * bmp.Width + x) * 4;
                bmp.Pixels[k] = (byte)rnd.Next(256);
                bmp.Pixels[k + 1] = (byte)rnd.Next(256);
                bmp.Pixels[k + 2] = (byte)rnd.Next(256);
                bmp.Pixels[k + 3] = (x + y) % 7 == 0 ? (byte)128 : (byte)255;
            }
        Assert.False(OwnPdfImageRenderer.IsPhotographic(bmp));
    }

    [Fact]
    public void TinyImage_IsNotPhotographic()
    {
        // 小图标：即使颜色杂也保持无损（尺寸阈值 64px）
        using var bmp = PhotoRaster(32, 32);
        Assert.False(OwnPdfImageRenderer.IsPhotographic(bmp));
    }

    // ── 端到端：照片 PNG → DCTDecode，扁平 PNG → RGBA+Flate ─────────

    [Fact]
    public void PhotoPng_BecomesDctDecode_FlatPngStaysFlate()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_photo_tests");
        Directory.CreateDirectory(dir);
        var ofdPath = Path.Combine(dir, "photo_mix.ofd");

        using (var doc = new NetOfd.Graphics2D.OFDGraphicsDocument(ofdPath))
        {
            using (var g = doc.NewPage(210, 297))
            {
                byte[] photoPng = PhotoPngBytes(320, 240);
                g.DrawImage(doc.AddImage(photoPng, "PNG"), 10, 10, 80, 60);

                using (var flat = new SKBitmap(120, 90))
                {
                    using (var fc = new SKCanvas(flat)) fc.Clear(new SKColor(200, 30, 30));
                    byte[] flatPng = FlatPng(flat);
                    g.DrawImage(doc.AddImage(flatPng, "PNG"), 10, 80, 40, 30);
                }
                doc.NewId();
                doc.NewId();
            }
        }

        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using (var exporter = new NativePdfExporter(ofdPath))
                exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var raw = System.Text.Encoding.ASCII.GetString(pdf);

        // 照片 → JPEG (DCTDecode)；扁平 → RGBA Flate
        Assert.True(raw.Contains("DCTDecode"), $"照片 PNG 应转 JPEG/DCTDecode，pdf={pdf.Length}B");
        Assert.True(raw.Contains("FlateDecode"), "扁平 PNG 应保持 FlateDecode");

        // 照片 JPEG 应明显小于无损 RGBA 编码（320×240 RGBA 原始 307KB）
        Assert.True(pdf.Length < 240 * 1024, $"照片 JPEG 后总体积应远小于无损路径，实际 {pdf.Length}B");
        _out.WriteLine($"pdf={pdf.Length}B");
    }

    // ── 辅助 ─────────────────────────────────────────────────────────

    /// <summary>随机噪声位图（照片特征：颜色丰富、无透明）。</summary>
    private static RasterBitmap PhotoRaster(int w, int h)
    {
        var rnd = new Random(42);
        var bmp = new RasterBitmap(w, h);
        for (int i = 0; i < bmp.Pixels.Length; i += 4)
        {
            bmp.Pixels[i] = (byte)rnd.Next(256);
            bmp.Pixels[i + 1] = (byte)rnd.Next(256);
            bmp.Pixels[i + 2] = (byte)rnd.Next(256);
            bmp.Pixels[i + 3] = 255;
        }
        return bmp;
    }

    private static SKBitmap PhotoPng(int w, int h)
    {
        var rnd = new Random(42);
        var bmp = new SKBitmap(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                bmp.SetPixel(x, y, new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
        return bmp;
    }

    private static byte[] PhotoPngBytes(int w, int h)
    {
        using var bmp = PhotoPng(w, h);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] FlatPng(SKBitmap bmp)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
