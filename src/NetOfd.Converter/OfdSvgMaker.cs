using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Converter.ManagedSkia;
using System.Text;
using System.Text.RegularExpressions;

namespace NetOfd.Converter;

/// <summary>
/// 低阶 OFD→SVG 渲染器（对应 Java ofdrw-converter 的 <c>SVGMaker</c>）。
/// <para>
/// Java 版依赖 Apache Batik 的 <c>SVGGraphics2D</c>——一个“把 Graphics2D 调用录制成 SVG”的画布。
/// .NET 版使用 SkiaSharp 内置的 <see cref="SKSvgCanvas"/> 作为等价物：
/// 它同样返回一个 <see cref="SKCanvas"/>，所有绘制指令被序列化为 SVG 文本，
/// 因此可与位图渲染<b>完全复用</b> <see cref="OfdPageRenderer.RenderTo"/> 的绘制逻辑。
/// </para>
/// </summary>
public class OfdSvgMaker : IDisposable
{
    private readonly OFDReader _reader;
    private readonly bool _ownsReader;
    private bool _disposed;

    /// <summary>渲染配置（可在调用 <see cref="MakePage"/> 前调整）。</summary>
    public ConverterOptions Options { get; }

    /// <summary>从文件路径创建。</summary>
    public OfdSvgMaker(string ofdPath, double ppm = 15)
    {
        _reader = new OFDReader(ofdPath);
        _ownsReader = true;
        Options = new ConverterOptions { PPM = ppm };
    }

    /// <summary>从流创建。</summary>
    public OfdSvgMaker(Stream ofdInput, double ppm = 15)
    {
        _reader = new OFDReader(ofdInput);
        _ownsReader = true;
        Options = new ConverterOptions { PPM = ppm };
    }

    /// <summary>
    /// 复用已有的 <see cref="OFDReader"/>（<b>不</b>接管其生命周期，调用方负责释放）。
    /// 对应 Java <c>new SVGMaker(reader, ppm)</c>。
    /// </summary>
    public OfdSvgMaker(OFDReader reader, double ppm = 15)
    {
        _reader = reader ?? throw new ArgumentNullException(nameof(reader));
        _ownsReader = false;
        Options = new ConverterOptions { PPM = ppm };
    }

    /// <summary>文档总页数</summary>
    public int PageCount => _reader.GetPageCount();

    /// <summary>设置像素/毫米。</summary>
    public void SetPPM(double ppm) => Options.PPM = ppm;

    /// <summary>按 DPI 设置清晰度。</summary>
    public void SetDPI(int dpi) => Options.PPM = dpi * 0.01 / 0.254;

    /// <summary>页面尺寸（mm）。</summary>
    public (double Width, double Height) GetPageSize(int pageIndex)
        => PageSizeUtil.GetPageSize(_reader, pageIndex);

    /// <summary>渲染后的 SVG 画布像素尺寸。</summary>
    public (int Width, int Height) GetPagePixelSize(int pageIndex)
    {
        var (wmm, hmm) = GetPageSize(pageIndex);
        return (PixelOf(wmm, Options.PPM), PixelOf(hmm, Options.PPM));
    }

    /// <summary>
    /// 组装指定页的后端无关 SVG 渲染输入（供 SvgExporter / 自定义后端共用）。
    /// </summary>
    public SvgRenderSource BuildSource(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            throw new GeneralConvertException($"{pageIndex} 不是有效的页码索引");

        var page = _reader.GetPage(pageIndex)
            ?? throw new GeneralConvertException($"第 {pageIndex} 页内容为空");
        var (wmm, hmm) = GetPageSize(pageIndex);

        // 模板层与签名印章：与 OfdImageMaker.MakePage 保持同一合成规则
        // （模板按引用 ZOrder 合成；SES 印章最后盖在最上层）
        _annots ??= _reader.GetAnnotationEntities();
        var pageId = _reader.GetPageObjectId(pageIndex + 1)?.Value.ToString();
        var stamps = StampExtractor.ExtractForPage(_reader, pageId);

        return new SvgRenderSource(page, _reader.GetResourceManager(), wmm, hmm,
            Options.PPM, Options.SvgImagePassthrough,
            _annots?.FindAll(a => pageId is not null && a.PageId == pageId),
            null, stamps, _reader);
    }

    /// <summary>
    /// 渲染指定页为 SVG 字符串。
    /// </summary>
    /// <param name="pageIndex">页码（0 起）</param>
    /// <returns>完整的 SVG 文档文本</returns>
    /// <exception cref="GeneralConvertException">页码越界或渲染失败</exception>
    public string MakePage(int pageIndex)
    {
        var source = BuildSource(pageIndex);
        using var writer = new StringWriter();
        RenderSvg(source, writer);
        return writer.ToString();
    }

    /// <summary>
    /// SVG 后端入口：复用与 <see cref="MakePage"/> 完全相同的 SKSvgCanvas 绘制链路。
    /// <para>source.Templates 若为空则由 Page 自行解析模板；此处保持与旧版相同行为。</para>
    /// </summary>
    public void RenderSvg(SvgRenderSource source, TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);

        if (source.Page is not Core.BasicStructure.PageObj.PageObject page)
            throw new ArgumentException("SVG 渲染需要 PageObject", nameof(source));
        if (source.Resources is not ResourceManage resources)
            throw new ArgumentException("SVG 渲染需要 ResourceManage", nameof(source));

        int w = PixelOf(source.WidthMm, source.PixelsPerMillimeter);
        int h = PixelOf(source.HeightMm, source.PixelsPerMillimeter);

        var options = new ConverterOptions
        {
            PPM = source.PixelsPerMillimeter,
            SvgImagePassthrough = source.ImagePassthrough,
            Background = Options.Background,
            SvgTextAsPath = Options.SvgTextAsPath,
            TextSizeScale = Options.TextSizeScale,
            AntiAlias = Options.AntiAlias,
        };

        IReadOnlyList<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, Core.BasicStructure.PageObj.PageObject Page)>? templates = null;
        if (source.Templates is { Count: > 0 })
        {
            templates = source.Templates.Cast<object>().Select(t =>
            {
                if (t is ValueTuple<Core.BasicStructure.PageObj.Layer.LayerType, Core.BasicStructure.PageObj.PageObject> tuple)
                    return (tuple.Item1, tuple.Item2);
                throw new ArgumentException("SVG 模板需要 (ZOrder, PageObject) 元组", nameof(source));
            }).ToArray();
        }

        var annots = source.Annotations as IReadOnlyList<AnnotionEntity>;
        var stamps = source.Stamps as IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>;

        // 注意：SVG 文本在 canvas / wstream 释放时才写出，
        // 因此必须先离开 using 块再读取，否则拿到的是残缺 XML。
        // 这里把底层流设为 Stream.Null：SKSvgCanvas.Dispose 生成的 SVG 文本直接由
        // SvgText 属性读取，省掉一份 UTF-8 字节编码 + MemoryStream 写入/扩容。
        SKSvgCanvas? svgCanvas = null;
        using (var wstream = new SKManagedWStream(Stream.Null, disposeManagedStream: false))
        using (svgCanvas = SKSvgCanvas.Create(new SKRect(0, 0, w, h), wstream))
        {
            // SVG 画布没有 Clear 语义，背景需要显式绘制成一个矩形
            if (options.Background.A != 0)
            {
                var bgColor = options.Background;
                using var bg = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(bgColor.R, bgColor.G, bgColor.B, bgColor.A) };
                svgCanvas.DrawRect(new SKRect(0, 0, w, h), bg);
            }

            OfdPageRenderer.RenderTo(svgCanvas, page, resources, options,
                annots, templates ?? ResolveTemplates(page), stamps, svgCanvas: true);
        }

        string svg = svgCanvas.SvgText ?? string.Empty;
        if (options.SvgImagePassthrough && OfdPageRenderer.EndSvgImageRecords() is { } records)
            WriteImageHrefs(writer, svg, records);
        else
            writer.Write(svg);
    }

    /// <summary>
    /// 把 SKSvgCanvas 生成的全透明占位 &lt;image&gt; 的 data URI 替换为 OFD 原始图片字节，
    /// 并直接分段写入目标 writer（避免再构造一份整页 SVG 字符串副本）。
    /// <para>
    /// 占位与真实位图同尺寸，defs/use 的几何完全一致；替换只改 href 文本，
    /// 因此产物与"Skia 重编码"方案的画面几何/像素一致，但体积/耗时大幅下降。
    /// </para>
    /// </summary>
    private static void WriteImageHrefs(
        TextWriter writer,
        string svg,
        List<(string Format, byte[] Data)> records)
    {
        if (records.Count == 0) { writer.Write(svg); return; }

        // SKSvgCanvas 每次 DrawBitmap 生成一个 <image> defs，顺序与绘制调用一致；
        // 渲染器按同一顺序记录原始字节，因此按出现顺序一一替换即可。
        const string oldPrefix = "data:image/png;base64,";
        int pos = 0, idx = 0;
        while (idx < records.Count)
        {
            int start = svg.IndexOf(oldPrefix, pos, StringComparison.Ordinal);
            if (start < 0) break;
            int end = svg.IndexOf('"', start + oldPrefix.Length);
            if (end < 0) break;
            var rec = records[idx++];
            writer.Write(svg.AsSpan(pos, start - pos));
            writer.Write("data:image/");
            writer.Write(rec.Format);
            writer.Write(";base64,");
            // 直接把 Base64 字符写入 writer，避免 Convert.ToBase64String 再分配大字符串
            char[] buf = new char[((rec.Data.Length + 2) / 3) * 4];
            int n = Convert.ToBase64CharArray(rec.Data, 0, rec.Data.Length, buf, 0);
            writer.Write(buf, 0, n);
            pos = end;
        }
        if (idx == 0) { writer.Write(svg); return; }
        writer.Write(svg.AsSpan(pos, svg.Length - pos));
    }

    private List<AnnotionEntity>? _annots;

    /// <summary>
    /// 解析页面引用的全部模板页（CT_Template.TemplateID → CommonData.TemplatePage 内容）。
    /// 引用 ID 无对应模板、或模板无内容时跳过。
    /// </summary>
    private List<(Core.BasicStructure.PageObj.Layer.LayerType ZOrder, Core.BasicStructure.PageObj.PageObject Page)> ResolveTemplates(Core.BasicStructure.PageObj.PageObject page)
    {
        var res = new List<(Core.BasicStructure.PageObj.Layer.LayerType, Core.BasicStructure.PageObj.PageObject)>();
        foreach (var t in page.GetTemplates())
        {
            if (t.TemplateID is null) continue;
            var entity = _reader.GetTemplate(t.TemplateID.Value.ToString());
            if (entity?.Page?.Content is not null)
                res.Add((t.ZOrder, entity.Page));
        }
        return res;
    }

    private static int PixelOf(double mm, double ppm)
        => (int)Math.Max(1, Math.Round(mm * ppm));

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
