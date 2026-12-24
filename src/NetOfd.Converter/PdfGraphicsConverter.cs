using System.Collections;
using System.Reflection;
using NetOfd.Core.Rendering;
using NetOfd.Graphics2D;
using NetOfd.Font;
using NetOfd.Font.Managed;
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
/// .NET 侧以 PdfPig 解析 + 自研 RasterPage/ManagedRasterBackend 光栅化（零 SkiaSharp / 零平台 API）。
/// </summary>
public sealed class PdfGraphicsConverter : IDisposable
{
    private const double PtPerMm = 72.0 / 25.4;

    /// <summary>
    /// 与 <see cref="PdfConverter"/> 一致：跳过 PdfPig 无法解析的字体，
    /// 避免特殊嵌入中文字体 PDF 直接抛 InvalidFontFormatException。
    /// </summary>
    private static readonly ParsingOptions Parsing = new() { SkipMissingFonts = true };

    private readonly OFDGraphicsDocument _doc;
    private string? _ofdPath;
    private bool _closed;
    private int _renderedPages;

    // 纯托管字体后端与度量器（延迟、线程安全于单实例内）
    private readonly ManagedFontBackend _fonts = new();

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

        // 所有命令在像素坐标（左上原点，y 向下）中生成；px = pt * scale，y 翻转。
        double scale = PPM / PtPerMm;
        var commands = new List<RasterCommand>
        {
            // 整页白底（对应 Skia canvas.Clear(SKColors.White)）
            new RasterCommand { IsBackground = true, Paint = new RasterPaint(new RasterColor(255, 255, 255, 255)) }
        };

        DrawPaths(commands, page, scale, page.Height);
        DrawImages(commands, page, scale, page.Height);
        DrawLetters(commands, page, scale, page.Height);

        var rasterPage = new RasterPage
        {
            // 页面用 mm 描述，Dpi=ppm*25.4；PixelWidth=widthMm*PPM=w（命令已是像素坐标）
            Width = widthMm, Height = heightMm, Dpi = PPM * 25.4, Commands = commands
        };
        using var bitmap = new ManagedRasterBackend().Render(rasterPage);
        if (bitmap is null) return;
        byte[] png = ManagedPngEncoder.Encode(bitmap);

        var tmp = Path.Combine(Path.GetTempPath(), "ofdpdfgfx_" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            File.WriteAllBytes(tmp, png);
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

    private void DrawLetters(List<RasterCommand> commands, Page page, double scale, double pageHeightPt)
    {
        foreach (var letter in page.Letters)
        {
            if (string.IsNullOrEmpty(letter.Value) || letter.Value == " ") continue;
            if (letter.RenderingMode is TextRenderingMode.Neither or TextRenderingMode.NeitherClip) continue;

            try
            {
                var color = ToRasterColor(letter.FillColor ?? letter.Color);
                var paint = new RasterPaint(color);
                string family = letter.FontName ?? string.Empty;
                // 字形轮廓直接在像素空间生成（ ManagedRasterBackend 不再二次缩放命令）。
                // Shape 的 sizeMm 参数即目标轮廓单位，这里传像素字高。
                double sizePx = letter.PointSize * scale;
                var run = _fonts.Shape(new FontKey(family), letter.Value, sizePx);
                if (run is null) continue;

                double penX = letter.StartBaseLine.X * scale;
                double penY = (pageHeightPt - letter.StartBaseLine.Y) * scale;

                // 2.5.2 对齐：按字形实际宽度校正水平缩放（HScale）
                double natural = run.Glyphs.Sum(g => g.Advance);
                double actual = letter.GlyphRectangle.Width * scale;
                double hscale = natural > 1e-6 && actual > 1e-6
                    ? Math.Clamp(actual / natural, 0.05, 20)
                    : 1.0;

                foreach (var glyph in run.Glyphs)
                {
                    if (glyph.Segments.Count > 0)
                    {
                        var gm = RasterMatrix.Translate(penX, penY);
                        if (Math.Abs(hscale - 1.0) > 1e-6)
                            gm = gm.Concat(RasterMatrix.Scale(hscale, 1));
                        commands.Add(new RasterCommand { Path = glyph.Segments, Paint = paint, Transform = gm });
                    }
                    penX += glyph.Advance * hscale;
                }
            }
            catch
            {
                // 单字符失败不影响整页
            }
        }
    }

    // ── 路径 ──────────────────────────────────────────────────────────

    private static void DrawPaths(List<RasterCommand> commands, Page page,
        double scale, double pageHeightPt)
    {
        var paths = page.ExperimentalAccess.Paths;
        if (paths is null) return;
        foreach (var path in paths)
        {
            try
            {
                var segments = ToRasterSegments(path, scale, pageHeightPt);
                if (segments is null || segments.Count == 0) continue;
                if (path.IsFilled)
                {
                    commands.Add(new RasterCommand
                    {
                        Path = segments,
                        Paint = new RasterPaint(ToRasterColor(path.FillColor))
                    });
                }
                if (path.IsStroked)
                {
                    double width = 1;
                    try { width = (double)path.GetType().GetProperty("LineWidth")!.GetValue(path)!; } catch { }
                    commands.Add(new RasterCommand
                    {
                        Path = segments,
                        Paint = new RasterPaint(ToRasterColor(path.StrokeColor)),
                        Stroke = new StrokeOptions(width * scale)
                    });
                }
            }
            catch
            {
                // 单条路径失败不影响整页
            }
        }
    }

    /// <summary>把 PdfPig 路径（PDF pt，原点左下）转成像素空间 RasterSegment（原点左上）。</summary>
    private static List<RasterSegment>? ToRasterSegments(object path, double scale, double pageHeightPt)
    {
        if (path is not IEnumerable subpaths) return null;
        var result = new List<RasterSegment>();
        RasterPoint P(PdfPoint pt) => new(pt.X * scale, (pageHeightPt - pt.Y) * scale);
        foreach (var subpath in subpaths)
        {
            if (subpath is null) continue;
            if (GetProp(subpath, "Commands") is not IEnumerable cmds) continue;
            foreach (var cmd in cmds)
            {
                if (cmd is null) continue;
                switch (cmd.GetType().Name)
                {
                    case "Move":
                        result.Add(new RasterSegment(RasterVerb.Move, P(ReadPoint(cmd, "Location"))));
                        break;
                    case "Line":
                        result.Add(new RasterSegment(RasterVerb.Line, P(ReadPoint(cmd, "To"))));
                        break;
                    case "QuadraticBezierCurve":
                        result.Add(new RasterSegment(RasterVerb.Quad,
                            P(ReadPoint(cmd, "EndPoint")), P(ReadPoint(cmd, "ControlPoint"))));
                        break;
                    case "BezierCurve":
                        result.Add(new RasterSegment(RasterVerb.Cubic,
                            P(ReadPoint(cmd, "EndPoint")),
                            P(ReadPoint(cmd, "FirstControlPoint")),
                            P(ReadPoint(cmd, "SecondControlPoint"))));
                        break;
                    case "Close":
                        result.Add(new RasterSegment(RasterVerb.Close, default));
                        break;
                }
            }
        }
        return result;
    }

    // ── 图片 ──────────────────────────────────────────────────────────

    private static void DrawImages(List<RasterCommand> commands, Page page,
        double scale, double pageHeightPt)
    {
        foreach (var image in page.GetImages())
        {
            try
            {
                if (!image.TryGetPng(out var png) || png is null || png.Length == 0) continue;
                var bitmap = ManagedImageUtil.Decode(png);
                if (bitmap is null) continue;
                var b = image.Bounds;
                // PDF 图像 bounds 原点左下；映射到像素左上。
                double x = b.Left * scale;
                double y = (pageHeightPt - b.Top) * scale;
                double w = (b.Right - b.Left) * scale;
                double h = (b.Top - b.Bottom) * scale;
                if (w <= 0 || h <= 0) continue;
                commands.Add(new RasterCommand
                {
                    Image = bitmap,
                    Transform = RasterMatrix.Scale(w / bitmap.Width, h / bitmap.Height)
                        .Concat(RasterMatrix.Translate(x, y)),
                    Interpolate = true
                });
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

    private static RasterColor ToRasterColor(IColor? color)
    {
        if (color is null) return new RasterColor(0, 0, 0, 255);
        try
        {
            var rgb = color.ToRGBValues();
            return new RasterColor(Clamp((int)Math.Round(rgb.r * 255)),
                Clamp((int)Math.Round(rgb.g * 255)),
                Clamp((int)Math.Round(rgb.b * 255)), 255);
        }
        catch { return new RasterColor(0, 0, 0, 255); }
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
