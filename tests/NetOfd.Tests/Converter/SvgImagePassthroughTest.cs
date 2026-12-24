using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using NetOfd.Core.BasicType;
using NetOfd.Layout;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// SVG 图片直通回归（慢/吃内存修复）：
/// SkiaSharp 的 SKSvgCanvas 会把 DrawBitmap 的图片重编码为 PNG base64，
/// 直通选项改用原始字节 href，避免编码开销与体积膨胀。
/// </summary>
public class SvgImagePassthroughTest
{
    private static string Dir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_svg_passthrough_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] MakeJpeg(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        using (var canvas = new SKCanvas(bmp))
            canvas.Clear(new SKColor(180, 40, 60, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    private static string MakeOfd(byte[] imageBytes)
    {
        string img = Path.Combine(Dir(), "photo.jpg");
        File.WriteAllBytes(img, imageBytes);
        string ofd = Path.Combine(Dir(), "svgimage.ofd");
        using var doc = new OFDDoc(ofd);
        doc.AddPage();
        var ctx = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
        ctx.DrawImageFromFile(img, 10, 10, 120, 90);
        return ofd;
    }

    private static string Svg(OfdSvgMaker maker, int page = 0) => maker.MakePage(page);

    [Fact]
    public void Passthrough_ShouldEmbedRawJpegBytes()
    {
        var jpeg = MakeJpeg(64, 48);
        var ofd = MakeOfd(jpeg);
        using var maker = new OfdSvgMaker(ofd);
        maker.Options.SvgImagePassthrough = true;
        string svg = Svg(maker);

        string b64 = Convert.ToBase64String(jpeg);
        Assert.Contains("data:image/jpeg;base64,", svg);
        Assert.True(svg.Contains(b64, StringComparison.Ordinal), "SVG 应内嵌 OFD 原始 JPEG 字节（base64）");
        Assert.False(svg.Contains("data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAEAAAAAw", StringComparison.Ordinal));
    }

    [Fact]
    public void Disabled_ShouldUseSkiaPngReencode()
    {
        var jpeg = MakeJpeg(64, 48);
        var ofd = MakeOfd(jpeg);
        using var maker = new OfdSvgMaker(ofd);
        maker.Options.SvgImagePassthrough = false;
        string svg = Svg(maker);

        Assert.Contains("data:image/png;base64,", svg);
        Assert.False(svg.Contains(Convert.ToBase64String(jpeg), StringComparison.Ordinal), "关闭直通时应走 Skia 的 PNG 重编码");
    }

    [Fact]
    public void Passthrough_DefaultEnabled_AndGeometriesMatch()
    {
        var jpeg = MakeJpeg(64, 48);
        var ofd = MakeOfd(jpeg);
        using var maker = new OfdSvgMaker(ofd);
        Assert.True(maker.Options.SvgImagePassthrough, "直通选项默认应开启");

        string on = Svg(maker);
        maker.Options.SvgImagePassthrough = false;
        string off = Svg(maker);

        // 几何（画布尺寸、变换矩阵、use 引用）必须与旧路径完全一致
        Assert.Equal(ExtractGeometry(off), ExtractGeometry(on));
    }

    [Fact]
    public void Passthrough_DuplicateImageRefs_EachGetOwnDef()
    {
        var jpeg = MakeJpeg(8, 8);
        string img = Path.Combine(Dir(), "dup.jpg");
        File.WriteAllBytes(img, jpeg);
        string ofd = Path.Combine(Dir(), "dup.ofd");
        using (var doc = new OFDDoc(ofd))
        {
            doc.AddPage();
            var ctx = doc.CreateDrawContext(new STBox(0, 0, 210, 297));
            ctx.DrawImageFromFile(img, 10, 10, 30, 30);
            ctx.DrawImageFromFile(img, 60, 10, 30, 30);
        }
        using var maker = new OfdSvgMaker(ofd);
        string svg = Svg(maker);
        int count = System.Text.RegularExpressions.Regex.Matches(svg, "data:image/jpeg;base64,").Count;
        Assert.True(count == 2, "两次 DrawBitmap 应各生成一个独立 <image> defs");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(svg, "<use ").Count);
    }

    [Fact]
    public void Passthrough_Base64IsValid()
    {
        var jpeg = MakeJpeg(64, 48);
        var ofd = MakeOfd(jpeg);
        using var maker = new OfdSvgMaker(ofd);
        string svg = Svg(maker);
        var m = System.Text.RegularExpressions.Regex.Match(svg, @"data:image/jpeg;base64,([^""]+)");
        Assert.True(m.Success);
        string b64 = m.Groups[1].Value;
        Assert.True(b64.Length % 4 == 0, "base64 长度必须是 4 的倍数");
        byte[] decoded = Convert.FromBase64String(b64);
        Assert.Equal(jpeg.Length, decoded.Length);
        Assert.Equal(jpeg, decoded);
    }

    private static string ExtractGeometry(string svg)
    {
        // 去掉所有 data URI 内容后应完全一致（只比较几何与属性）
        return System.Text.RegularExpressions.Regex.Replace(
            svg, @"data:image/\w+;base64,[^""]+", "data:IMAGE");
    }
}
