using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Reader.Model;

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

    /// <summary>
    /// 页级位图缓存（可选）。设置后 <see cref="MakePage"/> 对相同页码 + 相同渲染参数复用已渲染位图，
    /// 省去整页图元解析与绘制。返回值为副本，调用方可安全 Dispose。
    /// <para>默认 null（不缓存）。可用 <c>new RenderCache()</c> 开启，默认 256MB 预算 / 最多 64 页。
    /// 注意：位图拷贝成本接近重渲染，普通页收益有限；若是重复导出场景，应改用
    /// <see cref="ImageExporter.EncodedCache"/>（缓存最终编码字节，收益更大）。</para>
    /// </summary>
    public RenderCache? Cache { get; set; }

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

    /// <summary>
    /// 串行预热指定页所需的所有共享缓存，使后续可安全地在多个渲染器间共享同一 <see cref="OFDReader"/> 并行渲染。
    /// <para>
    /// 容器层的 FileCache/DirCache 与 ResourceManage 的各资源 map 均为普通 Dictionary（并发写不安全），
    /// 但并发只读安全；字体缓存本身已是 ConcurrentDictionary。预热把这些字典一次性填满，
    /// 并行阶段便只剩只读访问。图片/印章字节走 GetRaw（磁盘读取、不写缓存），天然并发安全。
    /// </para>
    /// </summary>
    internal void Prewarm(IReadOnlyList<int> indexes)
    {
        // 注释实体（全文档一次）
        _annots = _reader.GetAnnotationEntities();

        var resMgt = _reader.GetResourceManager();
        // 强制枚举全部资源映射：内部会读取所有页 Content.xml 与 Res XML，并填充目录缓存
        _ = resMgt.GetFontMap();
        _ = resMgt.GetMultiMediaMap();
        _ = resMgt.GetColorSpaceMap();
        _ = resMgt.GetDrawParamMap();
        _ = resMgt.GetCompositeGraphicUnitMap();

        foreach (var idx in indexes)
        {
            var page = _reader.GetPage(idx);
            if (page is null) continue;
            _ = ResolveTemplates(page);
            var pageId = _reader.GetPageObjectId(idx + 1)?.Value.ToString();
            _ = StampExtractor.ExtractForPage(_reader, pageId);
            _ = PageSizeUtil.GetPageSize(_reader, idx);
        }

        // 读取每个媒体的字节，预热目录对象缓存与物理读盘缓存：
        // 串行预读可把并发期的解码峰值摊平（实测 intro 42 页并行 PNG 峰值 387MB → 265MB），
        // 且 VirtualContainer.GetRaw 的有界缓存复用同一 byte[]，不会因重复读盘放大内存。
        foreach (var mm in resMgt.GetMultiMediaMap().Values)
            _ = resMgt.GetImageData(mm);
    }

    /// <summary>获取指定页（0-based）的位图；页码越界返回 null。</summary>
    public RasterBitmap? MakePage(int pageIndex, ConverterOptions? opts = null)
    {
        opts ??= new ConverterOptions();
        RenderCacheKey key = new(pageIndex, opts.PPM, opts.TextSizeScale, opts.Background.ToArgb(), opts.AntiAlias);
        if (Cache is { } cache && cache.TryGet(key) is { } hit)
            return hit;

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
        // 注释按页过滤：GetAnnotationEntities 返回全文档所有页的注释实体；整表传给渲染器会把
        // 其他页的注释也画到本页（ano.ofd 第 1 页因此被叠画第 0/2 页两组水印、每个水印还叠 2 次）。
        var pageAnnots = _annots?.FindAll(a => pageId is not null && a.PageId == pageId);
        long tProf0 = RenderProfiler.On ? RenderProfiler.Now() : 0;
        using var skBitmap = OfdPageRenderer.Render(page, _reader.GetResourceManager(), w, h, opts, pageAnnots, ResolveTemplates(page), stamps);
        long tProf1 = RenderProfiler.On ? RenderProfiler.Now() : 0;
        var bitmap = DefaultPageCompiler.ToRasterBitmap(skBitmap);
        if (RenderProfiler.On)
        {
            RenderProfiler.AddRender(tProf1 - tProf0);
            RenderProfiler.AddRaster(RenderProfiler.Now() - tProf1);
        }
        if (Cache is { } outCache && bitmap is not null)
            outCache.Put(key, bitmap);
        return bitmap;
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
