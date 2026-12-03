using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>
/// 低阶 OFD→图像渲染器（对应 Java ofdrw-converter 的 ImageMaker）。
/// 接收 <see cref="OFDReader"/> 与渲染参数，逐页生成位图。
/// </summary>
public class OfdImageMaker : IDisposable
{
    private readonly OFDReader _reader;
    private readonly bool _ownsReader;
    private List<AnnotionEntity>? _annots;
    private bool _disposed;

    public OfdImageMaker(string ofdPath)
    {
        _reader = new OFDReader(ofdPath);
        _ownsReader = true;
    }

    public OfdImageMaker(Stream ofdInput)
    {
        _reader = new OFDReader(ofdInput);
        _ownsReader = true;
    }

    /// <summary>
    /// 复用已有的 <see cref="OFDReader"/>（默认<b>不</b>接管其生命周期，调用方负责释放）。
    /// </summary>
    public OfdImageMaker(OFDReader reader, bool ownsReader = false)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = ownsReader;
    }

    /// <summary>文档总页数</summary>
    public int PageCount => _reader.GetPageCount();

    /// <summary>获取指定页（0-based）的位图；页码越界返回 null。</summary>
    public SKBitmap? MakePage(int pageIndex, ConverterOptions? opts = null)
    {
        opts ??= new ConverterOptions();
        var page = _reader.GetPage(pageIndex);
        if (page is null) return null;

        var (w, h) = GetPageSize(pageIndex);
        // 注释实体（印章/水印等）懒加载并缓存：图层渲染之后由渲染器绘制（对齐 Java AWTMaker）
        _annots ??= _reader.GetAnnotationEntities();
        // 签名印章贴图（SES 电子印章，StampAnnot 指定本页位置）：最后盖在最上层。
        // 注意 PageRef 对应的是 Document.xml <Page ID>（页面节点 ID），
        // 页面内容文件根节点通常不带 ID，须经 GetPageObjectId（1-based）获取。
        var pageId = _reader.GetPageObjectId(pageIndex + 1)?.Value.ToString();
        var stamps = StampExtractor.ExtractForPage(_reader, pageId);
        return OfdPageRenderer.Render(page, _reader.GetResourceManager(), w, h, opts, _annots, ResolveTemplates(page), stamps);
    }

    /// <summary>
    /// 解析页面引用的全部模板页（CT_Template.TemplateID → CommonData.TemplatePage 内容）。
    /// 引用 ID 无对应模板、或模板无内容时跳过。
    /// </summary>
    private List<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, PageObject Page)> ResolveTemplates(PageObject page)
    {
        var res = new List<(Core.BasicStructure.PageObj.Layer.LayerType, PageObject)>();
        foreach (var t in page.GetTemplates())
        {
            if (t.TemplateID is null) continue;
            var entity = _reader.GetTemplate(t.TemplateID.Value.ToString());
            if (entity?.Page?.Content is not null)
                res.Add((t.ZOrder, entity.Page));
        }
        return res;
    }

    /// <summary>页面尺寸（mm）：优先 PageObject.Area，其次 Document.CommonData.PageArea，最后 A4。</summary>
    public (double Width, double Height) GetPageSize(int pageIndex)
        => PageSizeUtil.GetPageSize(_reader, pageIndex);

    public void Dispose()
    {
        if (!_disposed)
        {
            if (_ownsReader) _reader.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
