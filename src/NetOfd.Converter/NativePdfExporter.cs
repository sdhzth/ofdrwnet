using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Reader;
using NetOfd.PdfWriter;

namespace NetOfd.Converter;

/// <summary>
/// 原生 PDF 导出器：零第三方 PDF 依赖，使用自研 <see cref="NetOfd.PdfWriter"/> 引擎
/// 把 OFD 图元写成 PDF 内容流（<c>Tj</c> 文字 + 子集字体），替代 SkiaSharp 路径化后端。
/// <para>
/// 优势（均经实测）：汉字以 CID + Tj 写入不展开贝塞尔；TrueType 按实际用字子集化；
/// 字体对象跨页复用。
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
    /// <remarks>
    /// 原生 PDF 导出器默认 <see cref="ConverterOptions.PdfTextAsPath"/> = false（真文字 + ToUnicode，可提取/可搜索），
    /// 与 Skia 后端默认 true（字形轮廓）不同：原生路径用 CID+Tj+子集字体，
    /// 文字可提取且体积/速度均优于轮廓化。设为 true 时文字展开为矢量路径（不可提取）。
    /// </remarks>
    public ConverterOptions Options { get; } = new() { PPM = 72.0 / 25.4, PdfTextAsPath = false };

    public NativePdfExporter(string ofdPath) : this(new OFDReader(ofdPath), true) { }
    public NativePdfExporter(Stream ofdInput) : this(new OFDReader(ofdInput), true) { }
    public NativePdfExporter(OFDReader reader) : this(reader, false) { }

    private NativePdfExporter(OFDReader reader, bool ownsReader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = ownsReader;
    }

    /// <summary>导出指定页（0 起）；不传则导出全部。</summary>
    public void Export(Stream output, params int[] indexes)
    {
        if (_exported) throw new InvalidOperationException("已经导出过，不能重复导出");
        _exported = true;

        var pageCount = _reader.GetPageCount();
        // P0：并行预热页面 XML（仅页数较多时；产物与串行解析字节一致）。
        // 放在 GetPage 之前，导出循环的 GetPage 命中预热缓存，省去串行 XElement.Load。
        if (Options.PdfParallelPageWarmup && pageCount >= 8)
            _reader.WarmUpPageXml();
        var target = indexes is null || indexes.Length == 0
            ? Enumerable.Range(0, pageCount).ToArray()
            : indexes.Where(i => i >= 0 && i < pageCount).Distinct().ToArray();

        _doc.FlateCompression = Options.PdfFlateCompression;
        var annots = _reader.GetAnnotationEntities();
        var resMgt = _reader.GetResourceManager();
        var fonts = new PdfFontManager(_doc);
        var imageCache = new Dictionary<string, (PdfReference Reference, string Name)>(StringComparer.Ordinal);

        // 并行预编码全部图像：decode + 照片判定 + JPEG 编码是纯 CPU、无共享状态，
        // 12 核并行可把串行 ~6.6s 压到接近 1s（308 页地理 OFD 实测）。
        Dictionary<string, PreEncodedImage>? preEncoded = null;
        if (Options.PdfParallelImagePreencode)
        {
            var concurrent = OwnPdfImageRenderer.BuildParallelCache(resMgt);
            if (concurrent.Count > 0) preEncoded = new Dictionary<string, PreEncodedImage>(concurrent, StringComparer.Ordinal);
        }

        foreach (int i in target)
        {
            var page = _reader.GetPage(i)
                ?? throw new GeneralConvertException($"第 {i} 页内容为空");
            var (wmm, hmm) = PageSizeUtil.GetPageSize(_reader, i);
            double ppm = Options.PPM;
            double wpt = wmm * ppm, hpt = hmm * ppm;

            var pdfPage = _doc.AddPage(wpt, hpt);
            var canvas = new NativePdfCanvas(_doc, pdfPage, fonts, hpt, ppm, imageCache)
            {
                PreEncodedImages = preEncoded
            };

            var templates = page.GetTemplates()
                .Where(t => t.TemplateID is not null)
                .Select(t => (t.ZOrder, _reader.GetTemplate(t.TemplateID!.Value.ToString())?.Page))
                .Where(x => x.Page?.Content is not null)
                .Select(x => (x.ZOrder, x.Page!))
                .ToList();

            var pageId = _reader.GetPageObjectId(i + 1)?.Value.ToString();
            var stamps = StampExtractor.ExtractForPage(_reader, pageId);
            // 注释（水印 / 电子印章）按页过滤：GetAnnotationEntities 返回全文档所有页的实体。
            var pageAnnots = annots?.FindAll(a => pageId is not null && a.PageId == pageId);

            OwnPdfRenderer.RenderPage(canvas, page, resMgt, Options, templates, stamps, pageAnnots);
            pdfPage.AddContent(canvas.ToBytes());
        }

        // 字体对象必须在所有页面文字收集完后生成（子集化需要全集字形）。
        // text-as-path 模式文字已展开为矢量轮廓，不嵌入字体（体积/结构更干净）。
        if (!Options.PdfTextAsPath)
        {
            fonts.FinalizeAll();
            foreach (var p in _doc.Pages) fonts.RegisterToPage(p);
        }

        // 文档级结构（对齐 Java 2.5.4 PdfStructureWriter.writeAll 五项）：
        // Info 元数据 / 书签大纲 / 链接注释 / 嵌入附件 / OpenAction。
        // 必须在所有页就绪、Save 生成 Catalog 之前写入。
        if (Options.PdfDocumentStructure)
            NativePdfStructureWriter.Write(_doc, _reader, target);

        // P1-P9：直接流式写出到目标流，避免整文档 MemoryStream + ToArray 的 2× 内存峰值。
        _doc.SaveTo(output);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsReader) _reader.Dispose();
    }
}
