using NetOfd.Font;
using NetOfd.Converter.ManagedSkia;
Console.WriteLine($"embedded available={EmbeddedFonts.IsAvailable}");
foreach (var (name, bytes) in new[] { ("sans", EmbeddedFonts.SansBytes), ("serif", EmbeddedFonts.SerifBytes) })
{
    using var tf = bytes is null ? null : SKTypeface.FromData(SKData.CreateCopy(bytes));
    if (tf is null) { Console.WriteLine($"{name}: NULL"); continue; }
    using var bmp = new SKBitmap(300, 60);
    using var canvas = new SKCanvas(bmp);
    canvas.Clear(SKColors.White);
    using var font = new SKFont(tf, 28);
    using var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
    canvas.DrawText("中文测试 ABC", 5, 40, font, paint);
    int nonwhite = 0;
    for (int y = 0; y < bmp.Height; y++) for (int x = 0; x < bmp.Width; x++) if (bmp.GetPixel(x, y) != SKColors.White) nonwhite++;
    Console.WriteLine($"{name}: family={tf.FamilyName} glyphs drawn, nonwhite={nonwhite}");
}
