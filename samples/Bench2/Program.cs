using NetOfd.Converter;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using System.Diagnostics;

var ticket = @"D:/ofd-fixtures-main/testdata/ofdrw/999_test.ofd";
double ppm = 7.874;
var sw = Stopwatch.StartNew();

sw.Restart();
ConvertHelper.ToSvg(ticket, @"C:/Users/Administrator/.workbuddy/bench_svg_f", ppm);
Console.WriteLine($"ToSvg(矢量): {sw.ElapsedMilliseconds} ms");

sw.Restart();
ConvertHelper.ToHtml(ticket, @"C:/Users/Administrator/.workbuddy/bench_html_f.html");
Console.WriteLine($"ToHtml(位图): {sw.ElapsedMilliseconds} ms, {new FileInfo(@"C:/Users/Administrator/.workbuddy/bench_html_f.html").Length / 1024} KB");

sw.Restart();
ConvertHelper.ToPdf(ticket, @"C:/Users/Administrator/.workbuddy/bench_pdf_f.pdf");
Console.WriteLine($"ToPdf: {sw.ElapsedMilliseconds} ms");

sw.Restart();
ConvertHelper.ToImage(ticket, @"C:/Users/Administrator/.workbuddy/bench_png_f", "png", ppm);
Console.WriteLine($"ToImage(顺序): {sw.ElapsedMilliseconds} ms");

// PNG vs v1.4.0 基准
for (int i = 0; i < 5; i++)
{
    using var ia = SKBitmap.Decode($@"C:/Users/Administrator/.workbuddy/bench_png_f/{i}.png");
    using var ib = SKBitmap.Decode($@"D:/ofd-fixtures-main/testdata/ofdrw/999_png/{i}.png");
    long diff = 0, big = 0, total = 0;
    for (int y = 0; y < ia.Height; y += 2)
        for (int x = 0; x < ia.Width; x += 2)
        {
            total++;
            var ca = ia.GetPixel(x, y); var cb = ib.GetPixel(x, y);
            if (ca != cb)
            {
                diff++;
                int d = Math.Max(Math.Max(Math.Abs(ca.Red - cb.Red), Math.Abs(ca.Green - cb.Green)), Math.Abs(ca.Blue - cb.Blue));
                if (d > 8) big++;
            }
        }
    Console.WriteLine($"png {i} vs 基准: diff={diff} ({(double)diff / total:P4}), 非微差={big}");
}
