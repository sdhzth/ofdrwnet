using NetOfd.Converter;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using LT = NetOfd.Core.BasicStructure.PageObj.Layer.LayerType;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Converter.ManagedSkia;
using System.Diagnostics;

var ofd = @"D:/ofd-fixtures-main/testdata/ofdrw/999_test.ofd";
Console.WriteLine($"ProcessorCount={Environment.ProcessorCount}");
double ppm = 7.874;
var opts = new ConverterOptions { PPM = ppm };

for (int round = 0; round < 3; round++)
{
    var sw = Stopwatch.StartNew();
    using var reader = new OFDReader(ofd);
    var tOpen = sw.ElapsedMilliseconds; sw.Restart();

    var annots = reader.GetAnnotationEntities();
    var tAnnots = sw.ElapsedMilliseconds; sw.Restart();

    int n = reader.GetPageCount();
    double tParse = 0, tTpl = 0, tStamp = 0, tRender = 0, tEncode = 0;
    long px = 0;
    for (int i = 0; i < n; i++)
    {
        var s1 = Stopwatch.StartNew();
        var page = reader.GetPage(i);
        var pageId = reader.GetPageObjectId(i + 1)?.Value.ToString();
        s1.Stop(); tParse += s1.Elapsed.TotalMilliseconds;

        var s2 = Stopwatch.StartNew();
        var tpls = new List<(LT, PageObject)>();
        foreach (var t in page!.GetTemplates())
        {
            if (t.TemplateID is null) continue;
            var e = reader.GetTemplate(t.TemplateID.Value.ToString());
            if (e?.Page?.Content is not null) tpls.Add((t.ZOrder, e.Page));
        }
        s2.Stop(); tTpl += s2.Elapsed.TotalMilliseconds;

        var s3 = Stopwatch.StartNew();
        var stamps = StampExtractor.ExtractForPage(reader, pageId);
        s3.Stop(); tStamp += s3.Elapsed.TotalMilliseconds;

        var (w, h) = PageSizeUtil.GetPageSize(reader, i);
        var s4 = Stopwatch.StartNew();
        var bmp = OfdPageRenderer.Render(page, reader.GetResourceManager(), w, h, opts, annots, tpls, stamps);
        s4.Stop(); tRender += s4.Elapsed.TotalMilliseconds;
        px += (long)bmp.Width * bmp.Height;

        var s5 = Stopwatch.StartNew();
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        s5.Stop(); tEncode += s5.Elapsed.TotalMilliseconds;
        bmp.Dispose();
    }
    Console.WriteLine($"round{round}: open={tOpen}ms annots={tAnnots}ms | parse={tParse:F1} tpl={tTpl:F1} stamp={tStamp:F1} render={tRender:F1} encode={tEncode:F1} ms | {n} pages, {px / 1e6:F1} MP");
}

// 整体门面对比：顺序 vs 并行
var sw2 = Stopwatch.StartNew();
ConvertHelper.ToImage(ofd, @"C:/Users/Administrator/.workbuddy/bench_seq", "png", ppm);
Console.WriteLine($"ConvertHelper.ToImage sequential: {sw2.ElapsedMilliseconds} ms");

// PNG 压缩级别实验
{
    using var reader = new OFDReader(ofd);
    var annots = reader.GetAnnotationEntities();
    var page = reader.GetPage(1)!;
    var tpls2 = new List<(LT, PageObject)>();
    foreach (var t in page.GetTemplates())
    {
        if (t.TemplateID is null) continue;
        var e = reader.GetTemplate(t.TemplateID.Value.ToString());
        if (e?.Page?.Content is not null) tpls2.Add((t.ZOrder, e.Page));
    }
    var pageId = reader.GetPageObjectId(2)?.Value.ToString();
    var stamps = StampExtractor.ExtractForPage(reader, pageId);
    var (w, h) = PageSizeUtil.GetPageSize(reader, 1);
    using var bmp = OfdPageRenderer.Render(page, reader.GetResourceManager(), w, h, opts, annots, tpls2, stamps);
    foreach (var lvl in new[] { -1, 0, 1, 6 })
    {
        var swE = Stopwatch.StartNew();
        using var pix = bmp.PeekPixels();
        using var data = pix.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.NoFilters, lvl));
        var bytes = data!.ToArray();
        swE.Stop();
        Console.WriteLine($"png level={lvl,2}: {swE.ElapsedMilliseconds} ms, {bytes.Length / 1024} KB");
    }
}

// 手动启用 ImageExporter 并行
sw2.Restart();
using (var ex = new ImageExporter(ofd, @"C:/Users/Administrator/.workbuddy/bench_par", "png", ppm) { ParallelExport = true })
    ex.Export();
Console.WriteLine($"ImageExporter ParallelExport: {sw2.ElapsedMilliseconds} ms");

// 组合实验：并行 + 快速 PNG 编码（level=1 + NoFilters），端到端 + 像素校验
sw2.Restart();
using (var ex = new ImageExporter(ofd, @"C:/Users/Administrator/.workbuddy/bench_fast", "png", ppm) { ParallelExport = true, FastPng = true })
    ex.Export();
Console.WriteLine($"Parallel + FastPng: {sw2.ElapsedMilliseconds} ms");

// 像素校验：bench_fast vs bench_seq
for (int i = 0; i < 5; i++)
{
    using var ia = SKBitmap.Decode($@"C:/Users/Administrator/.workbuddy/bench_fast/{i}.png");
    using var ib = SKBitmap.Decode($@"C:/Users/Administrator/.workbuddy/bench_seq/{i}.png");
    bool same = ia.Width == ib.Width && ia.Height == ib.Height;
    if (same)
        for (int y = 0; y < ia.Height && same; y++)
            for (int x = 0; x < ia.Width && same; x++)
                if (ia.GetPixel(x, y) != ib.GetPixel(x, y)) same = false;
    Console.WriteLine($"page {i}: pixel-identical={same}, fast={new FileInfo($@"C:/Users/Administrator/.workbuddy/bench_fast/{i}.png").Length / 1024}KB, seq={new FileInfo($@"C:/Users/Administrator/.workbuddy/bench_seq/{i}.png").Length / 1024}KB");
}
