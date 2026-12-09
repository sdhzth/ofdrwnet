using NetOfd.Reader;
using NetOfd.Reader.Model;
using SkiaSharp;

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

    /// <summary>
    /// 将指定页渲染并追加到 PDF 文档。
    /// </summary>
    /// <param name="doc">PDF 文档（由调用方创建和管理）</param>
    /// <param name="pageIndex">页码（0 起）</param>
    /// <exception cref="GeneralConvertException">页码越界或渲染失败</exception>
    public void MakePage(SKDocument doc, int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new GeneralConvertException($"{pageIndex} 不是有效的页码索引");

        var page = _reader.GetPage(pageIndex)
            ?? throw new GeneralConvertException($"第 {pageIndex} 页内容为空");

        var (wmm, hmm) = GetPageSize(pageIndex);
        // PDF 单位为点（1pt = 1/72 inch），1mm = 72/25.4 pt
        float wpt = (float)(wmm * 72.0 / 25.4);
        float hpt = (float)(hmm * 72.0 / 25.4);

        // 模板层与签名印章：与 OfdImageMaker.MakePage 保持同一合成规则
        _annots ??= _reader.GetAnnotationEntities();
        var pageId = _reader.GetPageObjectId(pageIndex + 1)?.Value.ToString();
        var stamps = StampExtractor.ExtractForPage(_reader, pageId);

        using var canvas = doc.BeginPage(wpt, hpt);
        OfdPageRenderer.RenderTo(canvas, page, _reader.GetResourceManager(), Options,
            _annots, ResolveTemplates(page), stamps, pdfCanvas: true, tplCache: _tplCache);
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
