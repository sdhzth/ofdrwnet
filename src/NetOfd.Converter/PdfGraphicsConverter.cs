using System.Collections;
using System.Reflection;
using NetOfd.Graphics2D;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;

namespace NetOfd.Converter;

/// <summary>
/// PDF → OFD 图形化转换器：把每页 PDF 整体渲染为一张位图，作为 OFD 图片图元写入。
/// <para>
/// 与矢量 <see cref="PdfConverter"/> 并行存在、互不影响：
/// <list type="bullet">
/// <item><see cref="PdfConverter"/>：文字对象化，可检索/复制、体积小——正式归档首选。</item>
/// <item>本类：整页光栅化，<b>文本不可检索</b>、体积较大，但视觉稳定——适用于字形无法嵌入、
/// 字体替换导致矢量版失真，或只需"看起来一致"的可视化归档场景。</item>
/// </list>
/// </para>
/// 对应 Java：org.ofdrw.converter.ofdconverter.PDFGraphicsConverter（PDFBox 渲染到 Graphics2D）。
/// .NET 侧以 PdfPig 解析 + SkiaSharp 光栅化实现，不引入额外渲染依赖。
/// </summary>
public sealed class PdfGraphicsConverter : IDisposable
{
    private const double PtPerMm = 72.0 / 25.4;

    /// <summary>
    /// 与 <see cref="PdfConverter"/> 一致：跳过 PdfPig 无法解析的字体，
    /// 避免 SkiaSharp 等生成的带嵌入中文字体 PDF 直接抛 InvalidFontFormatException。
    /// </summary>
    private static readonly ParsingOptions Parsing = new() { SkipMissingFonts = true };

    private readonly OFDGraphicsDocument _doc;
    private string? _ofdPath;
    private bool _closed;
    private int _renderedPages;

    /// <summary>渲染分辨率（像素/毫米），默认 7.874 ≈ 200 DPI。</summary>
    public double PPM { get; set; } = 7.874;

    /// <summary>创建图形化 PDF→OFD 转换器（输出到文件路径）。</summary>
    public PdfGraphicsConverter(string ofdPath)
    {
        if (string.IsNullOrWhiteSpace(ofdPath))
            throw new GeneralConvertException("转换后的OFD文件路径为空");
        _ofdPath = ofdPath;
        _doc = new OFDGraphicsDocument(ofdPath);
    }

    /// <summary>创建图形化 PDF→OFD 转换器（输出到流）。</summary>
    public PdfGraphicsConverter(Stream output)
    {
        _doc = new OFDGraphicsDocument(output);
    }

    /// <summary>转换指定页（0 起，支持乱序/重复）；不传表示全部页。</summary>
    public void Convert(string pdfPath, params int[] indexes)
    {
        if (string.IsNullOrEmpty(pdfPath) || !File.Exists(pdfPath)) return;

        try
        {
            using var pdf = PdfDocument.Open(pdfPath, Parsing);
            var pages = pdf.GetPages().ToList();
            var selected = indexes is { Length: > 0 }
                ? indexes.Where(i => i >= 0 && i < pages.Count).Select(i => pages[i])
                : pages;

            foreach (var page in selected)
                RenderPage(page);
        }
        catch (Exception e) when (e is not GeneralConvertException)
        {
            throw new GeneralConvertException("PDF图形化转换OFD异常", e);
        }
    }

    private void RenderPage(Page page)
    {
        double widthMm = page.Width / PtPerMm;
        double heightMm = page.Height / PtPerMm;
        int w = Math.Max(1, (int)Math.Round(widthMm * PPM));
        int h = Math.Max(1, (int)Math.Round(heightMm * PPM));

        using var bitmap = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);

        float scale = (float)(PPM / PtPerMm);

        // 路径/图片：PDF 自下而上(pt) → 位图自上而下(px)，用翻转+缩放矩阵
        canvas.Save();
        canvas.Scale(scale, -scale);
        canvas.Translate(0, -(float)page.Height);
        DrawPaths(canvas, page);
        DrawImages(canvas, page);
        canvas.Restore();

        // 文字：手动换算到像素坐标（保持正立，不受 Y 翻转影响）
        DrawLetters(canvas, page, scale, page.Height);

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        var tmp = Path.Combine(Path.GetTempPath(), "ofdpdfgfx_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            File.WriteAllBytes(tmp, data!.ToArray());
            var media = _doc.AddImage(tmp);
            using var g = _doc.NewPage(widthMm, heightMm);
            g.DrawImage(media, 0, 0, widthMm, heightMm);
            _renderedPages++;
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }
    }

    // ── 文字 ──────────────────────────────────────────────────────────

    private static void DrawLetters(SKCanvas canvas, Page page, float scale, double pageHeightPt)
    {
        foreach (var letter in page.Letters)
        {
            if (string.IsNullOrEmpty(letter.Value) || letter.Value == " ") continue;
            if (letter.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip) continue;

            try
            {
                using var paint = new SKPaint
                {
                    Color = ToSkColor(letter.FillColor ?? letter.Color),
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill
                };
                using var typeface = ResolveTypeface(letter.FontName);
                using var font = new SKFont(typeface, (float)(letter.PointSize * scale));

                // 2.5.2 对齐：按字形实际宽度矩形校正水平缩放（HScale），
                // 避免横向拉伸/压扁的文字位置错乱。
                int count = font.CountGlyphs(letter.Value);
                var glyphs = new ushort[Math.Max(1, count)];
                font.GetGlyphs(letter.Value, glyphs);
                var widths = new float[glyphs.Length];
                font.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty, null);
                double natural = widths.Sum();
                double actual = letter.GlyphRectangle.Width;
                float hscale = natural > 1e-6 && actual > 1e-6
                    ? (float)Math.Clamp(actual / natural, 0.05, 20)
                    : 1f;
                font.ScaleX = hscale;

                canvas.DrawText(letter.Value,
                    (float)(letter.StartBaseLine.X * scale),
                    (float)((pageHeightPt - letter.StartBaseLine.Y) * scale), font, paint);
            }
            catch
            {
                // 单字符失败不影响整页
            }
        }
    }

    private static SKTypeface? ResolveTypeface(string? fontName)
    {
        if (string.IsNullOrWhiteSpace(fontName)) return null;
        var tf = SKFontManager.Default.MatchFamily(fontName, SKFontStyle.Normal);
        return tf ?? NetOfd.Font.EmbeddedFonts.ForSerif(
            fontName.Contains("Serif", StringComparison.OrdinalIgnoreCase) ||
            fontName.Contains("宋", StringComparison.Ordinal));
    }

    // ── 路径 ──────────────────────────────────────────────────────────

    private static void DrawPaths(SKCanvas canvas, Page page)
    {
        var paths = page.ExperimentalAccess.Paths;
        if (paths is null) return;
        foreach (var path in paths)
        {
            try
            {
                using var skPath = ToSkPath(path);
                if (skPath is null) continue;
                if (path.IsFilled)
                {
                    using var fill = new SKPaint
                    {
                        Color = ToSkColor(path.FillColor),
                        Style = SKPaintStyle.Fill,
                        IsAntialias = true
                    };
                    canvas.DrawPath(skPath, fill);
                }
                if (path.IsStroked)
                {
                    double width = 1;
                    try { width = (double)path.GetType().GetProperty("LineWidth")!.GetValue(path)!; } catch { }
                    using var stroke = new SKPaint
                    {
                        Color = ToSkColor(path.StrokeColor),
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = (float)width,
                        IsAntialias = true
                    };
                    canvas.DrawPath(skPath, stroke);
                }
            }
            catch
            {
                // 单条路径失败不影响整页
            }
        }
    }

    private static SKPath? ToSkPath(object path)
    {
        var sk = new SKPath();
        if (path is not IEnumerable subpaths) return null;
        foreach (var subpath in subpaths)
        {
            if (subpath is null) continue;
            if (GetProp(subpath, "Commands") is not IEnumerable commands) continue;
            foreach (var cmd in commands)
            {
                if (cmd is null) continue;
                switch (cmd.GetType().Name)
                {
                    case "Move":
                        var m = ReadPoint(cmd, "Location");
                        sk.MoveTo((float)m.X, (float)m.Y);
                        break;
                    case "Line":
                        var t = ReadPoint(cmd, "To");
                        sk.LineTo((float)t.X, (float)t.Y);
                        break;
                    case "QuadraticBezierCurve":
                        var qc = ReadPoint(cmd, "ControlPoint");
                        var qe = ReadPoint(cmd, "EndPoint");
                        sk.QuadTo((float)qc.X, (float)qc.Y, (float)qe.X, (float)qe.Y);
                        break;
                    case "BezierCurve":
                        var c1 = ReadPoint(cmd, "FirstControlPoint");
                        var c2 = ReadPoint(cmd, "SecondControlPoint");
                        var ce = ReadPoint(cmd, "EndPoint");
                        sk.CubicTo((float)c1.X, (float)c1.Y, (float)c2.X, (float)c2.Y, (float)ce.X, (float)ce.Y);
                        break;
                    case "Close":
                        sk.Close();
                        break;
                }
            }
        }
        return sk;
    }

    // ── 图片 ──────────────────────────────────────────────────────────

    private static void DrawImages(SKCanvas canvas, Page page)
    {
        foreach (var image in page.GetImages())
        {
            try
            {
                if (!image.TryGetPng(out var png) || png is null || png.Length == 0) continue;
                using var stream = new MemoryStream(png);
                using var codec = SKCodec.Create(stream);
                if (codec is null) continue;
                using var bitmap = SKBitmap.Decode(codec);
                if (bitmap is null) continue;
                var b = image.Bounds;
                canvas.DrawBitmap(bitmap,
                    new SKRect((float)b.Left, (float)b.Bottom, (float)b.Right, (float)b.Top));
            }
            catch
            {
                // 图片解码失败不影响整页
            }
        }
    }

    // ── 工具 ──────────────────────────────────────────────────────────

    private static object? GetProp(object obj, string name)
    {
        try { return obj.GetType().GetProperty(name)?.GetValue(obj); }
        catch { return null; }
    }

    private static PdfPoint ReadPoint(object obj, string prop)
        => GetProp(obj, prop) is PdfPoint pt ? pt : new PdfPoint(0, 0);

    private static SKColor ToSkColor(IColor? color)
    {
        if (color is null) return SKColors.Black;
        try
        {
            var rgb = color.ToRGBValues();
            return new SKColor(
                Clamp((int)Math.Round(rgb.r * 255)),
                Clamp((int)Math.Round(rgb.g * 255)),
                Clamp((int)Math.Round(rgb.b * 255)));
        }
        catch { return SKColors.Black; }
    }

    private static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

    /// <summary>关闭并打包 OFD；未转换任何页时不写出无效文档。</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        if (_renderedPages > 0) _doc.Close();
    }

    public void Dispose() => Close();
}
