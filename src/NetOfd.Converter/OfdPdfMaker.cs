using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// 低阶 OFD→PDF 渲染器（对应 Java ofdrw-converter 的 <c>ItextMaker</c>/<c>PdfboxMaker</c>）。
/// <para>
/// 利用 SkiaSharp 内置的 <c>SKDocument.CreatePdf</c> 生成 PDF；
/// 因 PDF 画布同为 <see cref="SKCanvas"/>，可与位图 / SVG 完全复用
/// <see cref="OfdPageRenderer.RenderTo"/> 的绘制逻辑。
/// </para>
/// </summary>
public class OfdPdfMaker : IDisposable
{
    private readonly OFDReader _reader;
    private readonly bool _ownsReader;
    private bool _disposed;

    /// <summary>
    /// 模板层画面缓存（文档级，跨页共享）。
    /// <para>
    /// 多页引用同一模板页时，模板只需录制一次、后续页回放，省去重复的
    /// 图元解析与绘制。详见 <see cref="TemplateLayerCache"/>。
    /// </para>
    /// </summary>
    private readonly TemplateLayerCache _tplCache = new();

    /// <summary>渲染配置（可在调用 <see cref="MakePage"/> 前调整）。</summary>
    public ConverterOptions Options { get; }

    /// <summary>底层读者（供纯托管 PDF 后端复用页码映射；本类仍负责其生命周期）。</summary>
    public OFDReader Reader => _reader;

    /// <summary>从文件路径创建。</summary>
    public OfdPdfMaker(string ofdPath)
    {
        _reader = new OFDReader(ofdPath);
        _ownsReader = true;
        Options = new ConverterOptions { PPM = 72.0 / 25.4 };
    }

    /// <summary>从流创建。</summary>
    public OfdPdfMaker(Stream ofdInput)
    {
        _reader = new OFDReader(ofdInput);
        _ownsReader = true;
        Options = new ConverterOptions { PPM = 72.0 / 25.4 };
    }

    /// <summary>
    /// 复用已有的 <see cref="OFDReader"/>（<b>不</b>接管其生命周期，调用方负责释放）。
    /// </summary>
    public OfdPdfMaker(OFDReader reader)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = false;
        Options = new ConverterOptions { PPM = 72.0 / 25.4 };
    }

    /// <summary>文档总页数</summary>
    public int PageCount => _reader.GetPageCount();

    /// <summary>页面尺寸（mm）。</summary>
    public (double Width, double Height) GetPageSize(int pageIndex)
        => PageSizeUtil.GetPageSize(_reader, pageIndex);

    /// <summary>组装指定页的后端无关 PDF 页面输入（供 PdfExporter / 自定义后端共用）。</summary>
    public PdfPageSource BuildPageSource(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new GeneralConvertException($"{pageIndex} 不是有效的页码索引");
        var page = _reader.GetPage(pageIndex)
            ?? throw new GeneralConvertException($"第 {pageIndex} 页内容为空");
        var (wmm, hmm) = GetPageSize(pageIndex);
        _annots ??= _reader.GetAnnotationEntities();
        var pageId = _reader.GetPageObjectId(pageIndex + 1)?.Value.ToString();
        var stamps = StampExtractor.ExtractForPage(_reader, pageId);
        // 注释按页过滤：全文档列表直接传给渲染器会把其他页的注释也画到本页。
        var pageAnnots = _annots?.FindAll(a => pageId is not null && a.PageId == pageId);
        return new PdfPageSource(page, _reader.GetResourceManager(), wmm, hmm,
            pageAnnots, null, stamps);
    }

    /// <summary>
    /// 将指定页渲染并追加到 PDF 文档。
    /// </summary>
    /// <param name="doc">PDF 文档（由调用方创建和管理）</param>
    /// <param name="pageIndex">页码（0 起）</param>
    /// <exception cref="GeneralConvertException">页码越界或渲染失败</exception>
    public void MakePage(SKDocument doc, int pageIndex) => RenderPage(doc, BuildPageSource(pageIndex));

    /// <summary>基于后端无关页面输入渲染一页（保留 Skia 路径的全部合成规则）。</summary>
    public void RenderPage(SKDocument doc, PdfPageSource source)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(source);
        if (source.Page is not Core.BasicStructure.PageObj.PageObject page)
            throw new ArgumentException("PDF 渲染需要 PageObject", nameof(source));
        if (source.Resources is not ResourceManage resources)
            throw new ArgumentException("PDF 渲染需要 ResourceManage", nameof(source));

        // PDF 单位为点（1pt = 1/72 inch），1mm = 72/25.4 pt
        float wpt = (float)(source.WidthMm * 72.0 / 25.4);
        float hpt = (float)(source.HeightMm * 72.0 / 25.4);
        var annots = source.Annotations as IReadOnlyList<AnnotionEntity>;
        var stamps = source.Stamps as IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>;
        IReadOnlyList<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, Core.BasicStructure.PageObj.PageObject Page)> templates =
            source.Templates is { Count: > 0 }
                ? source.Templates.Cast<object>().Select(t =>
                {
                    if (t is ValueTuple<Core.BasicStructure.PageObj.Layer.LayerType, Core.BasicStructure.PageObj.PageObject> tuple)
                        return (tuple.Item1, tuple.Item2);
                    throw new ArgumentException("PDF 模板需要 (ZOrder, PageObject) 元组", nameof(source));
                }).ToArray()
                : ResolveTemplates(page);

        using var canvas = doc.BeginPage(wpt, hpt);
        // 兼容层：登记页面输入，Close 时由自研 NativePdfExporter 统一写出。
        doc.Attach(source);
        OfdPageRenderer.RenderTo(canvas, page, resources, Options,
            annots, templates, stamps, pdfCanvas: true, tplCache: _tplCache);
        doc.EndPage();
    }

    private List<AnnotionEntity>? _annots;

    /// <summary>
    /// 解析页面引用的全部模板页（与 OfdImageMaker.ResolveTemplates 同一规则）。
    /// </summary>
    private List<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, Core.BasicStructure.PageObj.PageObject Page)> ResolveTemplates(Core.BasicStructure.PageObj.PageObject page)
    {
        var res = new List<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, Core.BasicStructure.PageObj.PageObject Page)>();
        foreach (var t in page.GetTemplates())
        {
            if (t.TemplateID is null) continue;
            var entity = _reader.GetTemplate(t.TemplateID.Value.ToString());
            if (entity?.Page?.Content is not null)
                res.Add((t.ZOrder, entity.Page));
        }
        return res;
    }

    /// <summary>
    /// 将所有页渲染并写入指定流，生成完整 PDF 文件。
    /// </summary>
    public void MakeAll(Stream outputStream)
    {
        // 兼容层 PDF：自研 NativePdfExporter（零 SkiaSharp）。
        // 逐页缓存的 SKDocument 页输入由桥接器按索引导出，保持 MakePage(SKDocument) 公共 API 不变。
        var readerRef = _reader;
        var optionsRef = Options;
        SKDocumentPdfWriter.Handler = (output, pages) =>
        {
            using var exporter = new NativePdfExporter(readerRef);
            exporter.Options.PPM = optionsRef.PPM;
            exporter.Options.PdfTextAsPath = optionsRef.PdfTextAsPath;
            exporter.Options.PdfFlateCompression = optionsRef.PdfFlateCompression;
            exporter.Options.PdfDocumentStructure = optionsRef.PdfDocumentStructure;
            var indexes = pages.Select((_, i) => i).ToArray();
            exporter.Export(output, indexes);
        };
        using var doc = SKDocument.CreatePdf(outputStream);
        for (int i = 0; i < PageCount; i++)
        {
            MakePage(doc, i);
        }
        doc.Close();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _tplCache.Dispose();
            if (_ownsReader) _reader.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
