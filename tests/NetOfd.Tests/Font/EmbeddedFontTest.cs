using NetOfd.Font;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>内置中文字体（思源黑体/宋体）资源与渲染验证。</summary>
public class EmbeddedFontTest
{
    [Fact]
    public void EmbeddedFonts_ShouldLoadAndRenderChinese()
    {
        Assert.True(EmbeddedFonts.IsAvailable, "内置中文字体资源应可用");
        foreach (var bytes in new[] { EmbeddedFonts.SansBytes, EmbeddedFonts.SerifBytes })
        {
            Assert.NotNull(bytes);
            using var tf = SKTypeface.FromData(SKData.CreateCopy(bytes!));
            Assert.NotNull(tf);
            using var bmp = new SKBitmap(200, 50);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.White);
            using var font = new SKFont(tf, 24);
            using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            canvas.DrawText("中文", 5, 32, font, paint);

            int painted = 0;
            for (int y = 0; y < bmp.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                    if (bmp.GetPixel(x, y) != SKColors.White) painted++;
            Assert.True(painted > 100, $"{tf!.FamilyName} 应能绘制中文（实际像素 {painted}）");
        }
        Assert.NotEqual(
            SKTypeface.FromData(SKData.CreateCopy(EmbeddedFonts.SansBytes!))!.FamilyName,
            SKTypeface.FromData(SKData.CreateCopy(EmbeddedFonts.SerifBytes!))!.FamilyName);
    }
}
