using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>托管写入流（Skia SKManagedWStream 兼容壳）。</summary>
public sealed class SKManagedWStream : IDisposable
{
    public Stream Stream { get; }
    private readonly bool _disposeStream;
    public SKManagedWStream(Stream stream, bool disposeManagedStream = true)
    {
        Stream = stream; _disposeStream = disposeManagedStream;
    }
    public void Dispose() { if (_disposeStream) Stream.Dispose(); GC.SuppressFinalize(this); }
}

/// <summary>纯托管 SVG 画布：绘制走 RasterCanvas，Dispose 时用 ManagedSvgWriter 输出 SVG。</summary>
public sealed class SKSvgCanvas : SKCanvas
{
    private readonly SKManagedWStream _stream;
    /// <summary>Dispose 时生成的 SVG 文本（供 OfdSvgMaker 直取，避免 UTF8 bytes→string 往返）。</summary>
    public string? SvgText { get; private set; }
    private SKSvgCanvas(int w, int h, SKManagedWStream stream) : base(w, h) => _stream = stream;

    public static SKSvgCanvas Create(SKRect bounds, SKManagedWStream stream)
        => new((int)MathF.Ceiling(bounds.Width), (int)MathF.Ceiling(bounds.Height), stream);

    public override void Dispose()
    {
        // SVG 原始字节直通开启时，占位图随后会被 ReplaceImageHrefs 换成 OFD 原始字节，
        // 这里跳过 PNG 编码，避免同一图片编码两次（大文档图片多时是主要耗时点）。
        var svg = ManagedSvgWriter.Write(ToPage(),
            skipImageEncoding: OfdPageRenderer.SvgImageRecords is not null);
        SvgText = svg;
        if (!ReferenceEquals(_stream.Stream, Stream.Null))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(svg);
            _stream.Stream.Write(bytes, 0, bytes.Length);
            _stream.Stream.Flush();
        }
        base.Dispose();
    }
}

/// <summary>
/// 纯托管 PDF 文档（Skia SKDocument 兼容壳）。
/// 逐页缓存渲染器产生的页面输入与画布；Close 时由自研 NativePdfExporter 一次性写出 PDF。
/// </summary>
public sealed class SKDocument : IDisposable
{
    private readonly Stream _output;
    private readonly List<(PdfPageSource Source, SKCanvas Canvas)> _pages = new();
    private SKCanvas? _current;
    public bool Closed { get; private set; }

    private SKDocument(Stream output) => _output = output;
    public static SKDocument CreatePdf(Stream output) => new(output);

    public SKCanvas BeginPage(float widthPt, float heightPt)
    {
        // PDF 单位 pt；1pt = 1/72 inch → 像素按 96 DPI 近似，仅用于画布尺寸。
        int w = (int)MathF.Ceiling(widthPt * 96f / 72f);
        int h = (int)MathF.Ceiling(heightPt * 96f / 72f);
        _current = new SKCanvas(w, h);
        return _current;
    }

    /// <summary>由 OfdPdfMaker 在绘制前调用，登记该页的后端无关输入。</summary>
    public void Attach(PdfPageSource source)
    {
        if (_current is not null) _pages.Add((source, _current));
    }

    public void EndPage() => _current = null;

    public void Close()
    {
        if (Closed) return;
        Closed = true;
        if (_pages.Count == 0) return;
        // 所有页共享同一个 OFDReader（来自 OfdPdfMaker），由桥接器按索引导出。
        SKDocumentPdfWriter.Write(_output, _pages);
        foreach (var (_, canvas) in _pages) canvas.Dispose();
        _pages.Clear();
    }

    public void Dispose() { Close(); GC.SuppressFinalize(this); }
}

/// <summary>PDF 写出桥接：由 OfdPdfMaker 设置 reader/options 后调用。</summary>
internal static class SKDocumentPdfWriter
{
    internal static Action<Stream, IReadOnlyList<(PdfPageSource, SKCanvas)>>? Handler { get; set; }
    public static void Write(Stream output, IReadOnlyList<(PdfPageSource, SKCanvas)> pages)
        => Handler?.Invoke(output, pages);
}
