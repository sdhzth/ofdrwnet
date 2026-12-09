using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Reader;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace NetOfd.Converter;

/// <summary>
/// 原生 PDF 导出器：使用 PdfSharp 直接写 PDF 内容流（<c>Tj</c> 文字 + 子集字体），
/// 替代 SkiaSharp 的 <c>SKDocument.CreatePdf</c> 后端。
/// <para>
/// 体积与耗时优势来自三处（均经实测）：
/// <list type="number">
///   <item>汉字以 CID + Tj 写入，不再展开成每字几十条贝塞尔曲线；</item>
///   <item>TrueType 字体按实际使用字形子集化（POC 1600 字仅 26KB，Skia 全量嵌入 9.3MB）；</item>
///   <item>字体对象跨页复用，页面资源字典只引用一次。</item>
/// </list>
/// </para>
/// </summary>
public sealed class NativePdfExporter : IDisposable
{
    private readonly OFDReader _reader;
    private readonly bool _ownsReader;
    private readonly PdfDocument _doc = new();
    private bool _disposed;
    private bool _exported;

    /// <summary>渲染配置（导出前可调整）。</summary>
    public ConverterOptions Options { get; } = new() { PPM = 72.0 / 25.4 };

    public NativePdfExporter(string ofdPath) : this(new OFDReader(ofdPath), true) { }

    public NativePdfExporter(Stream ofdInput) : this(new OFDReader(ofdInput), true) { }

    public NativePdfExporter(OFDReader reader) : this(reader, false) { }

    private NativePdfExporter(OFDReader reader, bool ownsReader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = ownsReader;
        PdfSharpFontResolver.Install();
    }

    /// <summary>导出指定页（0 起）；不传则导出全部。</summary>
    public void Export(Stream output, params int[] indexes)
    {
        if (_exported) throw new InvalidOperationException("已经导出过，不能重复导出");
        _exported = true;

        var pageCount = _reader.GetPageCount();
        var target = indexes is null || indexes.Length == 0
            ? Enumerable.Range(0, pageCount).ToArray()
            : indexes.Where(i => i >= 0 && i < pageCount).Distinct().ToArray();

        var annots = _reader.GetAnnotationEntities();
        var resMgt = _reader.GetResourceManager();

        foreach (int i in target)
        {
            var page = _reader.GetPage(i)
                ?? throw new GeneralConvertException($"第 {i} 页内容为空");
            var (wmm, hmm) = PageSizeUtil.GetPageSize(_reader, i);

            var pdfPage = _doc.AddPage();
            pdfPage.Width = XUnit.FromPoint(wmm * 72.0 / 25.4);
            pdfPage.Height = XUnit.FromPoint(hmm * 72.0 / 25.4);

            var templates = page.GetTemplates()
                .Where(t => t.TemplateID is not null)
                .Select(t => (t.ZOrder, _reader.GetTemplate(t.TemplateID!.Value.ToString())?.Page))
                .Where(x => x.Page?.Content is not null)
                .Select(x => (x.ZOrder, x.Page!))
                .ToList();

            var pageId = _reader.GetPageObjectId(i + 1)?.Value.ToString();
            var stamps = StampExtractor.ExtractForPage(_reader, pageId);

            using var gfx = XGraphics.FromPdfPage(pdfPage);
            NativePdfRenderer.RenderPage(gfx, page, resMgt, Options, templates, stamps);
        }

        _doc.Save(output, false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsReader) _reader.Dispose();
    }
}
