using NetOfd.Core;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core.BasicType;
using NetOfd.Core.CompositeObj;
using NetOfd.Core.Rendering;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Converter.ManagedSkia;
using System.Globalization;
using System.Xml.Linq;

namespace NetOfd.Converter;

/// <summary>
/// OFD 页面渲染器（对应 Java ofdrw-converter 的 AWTMaker）。
/// 将一页 <see cref="PageObject"/> 的内容（文字 / 路径 / 图像）绘制到 SkiaSharp 画布。
/// </summary>
public static class OfdPageRenderer
{
    // ── 文本路径化标记（AsyncLocal 保证并行渲染安全）────────────
    // SVG（SvgTextAsPath）与 PDF（PdfTextAsPath）输出时文本改走
    // 「缓存字形路径 + DrawPath」：SVG 规避每次 DrawText 的固定序列化开销；
    // PDF 避免嵌入完整中文字体（十数 MB / 10s+ 的 Close 开销）并保证跨查看器显示一致。
    // 位图输出路径完全不受影响，保证像素一致。
    private static readonly AsyncLocal<bool> _textAsPath = new();
    internal static bool PreferTextAsPath => _textAsPath.Value;

    // ── SVG 图片直通录模型（AsyncLocal 保证并行渲染安全）──────────
    // SKSvgCanvas 会把 DrawBitmap 的图片重编码为 PNG base64（1.26MB JPEG → 5.7MB PNG），
    // 慢且吃内存。SVG 输出时改画同尺寸空白占位图（几何 defs/use 完全一致），
    // 同时按绘制顺序录下原始图片字节/格式，MakePage 结束后把 SVG 中每个
    // <image> 的 href 替换为原始字节（见 OfdSvgMaker.ReplaceImageHrefs）。
    private static readonly AsyncLocal<List<(string Format, byte[] Data)>?> _svgImageRecords = new();
    internal static List<(string Format, byte[] Data)>? SvgImageRecords => _svgImageRecords.Value;
    internal static void BeginSvgImageRecords() => _svgImageRecords.Value = new List<(string, byte[])>();
    internal static List<(string Format, byte[] Data)>? EndSvgImageRecords()
    {
        var records = _svgImageRecords.Value;
        _svgImageRecords.Value = null;
        return records;
    }

    // ── 字形路径缓存：SVG / text-as-path 输出用（P1-PERF1）────────────
    // 旧实现用 (SKTypeface 引用, 字号, glyphId) 作 key 且无界：
    //   · 字体对象引用相等作 key —— OfdFontCache 对内嵌字体有意不缓存 SKTypeface 实例
    //     （防 Dispose 后 UAF），每次 GetTypeface 返回新对象，导致路径缓存永不命中；
    //   · 无任何预算，随文档数/字号无限膨胀。
    // 改为：key 用字体身份（内码名 + 内嵌字体字节身份 FontId + 样式 + 字号 + GID），
    // 而非托管对象引用；纳入 BoundedLruCache 条目预算，淘汰只移出字典不 Dispose
    // （并发绘制可能仍持有路径，防 UAF）。
    // FontId 不可省：同一 OFD 可能内嵌多份 FamilyName 相同但字形不同的字体
    // （如 intro.ofd 的 3 份 HelveticaNeue），仅按族名缓存会在跨文档批处理时串字形。
    // 保留字号参与 key：GetGlyphPath 返回路径已按字号缩放，若改 EM 单位需同步缩放描边宽度，
    // 语义变更风险高，这里维持原有绘制行为，仅修复命中率、有界性与身份隔离。
    private static BoundedLruCache<(string Family, long FontId, int Style, float Size, ushort GlyphId), SKPath>? _glyphPathCache;
    // P1-D：当前全局缓存策略（默认 Default）；ConfigureGlyphCache 更新后新建的缓存按新预算创建。
    private static CachePolicy s_cachePolicy = CachePolicy.Default;
    internal static BoundedLruCache<(string Family, long FontId, int Style, float Size, ushort GlyphId), SKPath> GlyphPathCache
        => _glyphPathCache ??= new(
            s_cachePolicy.MaxGlyphPathEntries,
            static _ => 1,
            capacity: Math.Max(64, s_cachePolicy.MaxGlyphPathEntries));

    /// <summary>
    /// 按给定策略重建字形缓存（切换策略时调用）。旧缓存只 Clear 不 Dispose，
    /// 避免并发渲染仍持有 SKPath 时 UAF；后续访问按新预算惰性创建新实例。
    /// </summary>
    internal static void ConfigureGlyphCache(CachePolicy policy)
    {
        if (policy is null) throw new ArgumentNullException(nameof(policy));
        if (ReferenceEquals(s_cachePolicy, policy) && _glyphPathCache is not null) return;
        s_cachePolicy = policy;
        // P1-F：原地更新预算（实例引用不变），避免并发写入被替换的旧缓存。
        // 首次调用时惰性创建的缓存会按 s_cachePolicy 的新预算构造。
        _glyphPathCache?.Reconfigure(policy.MaxGlyphPathEntries);
    }

    private static SKPath GetGlyphPathCached(SKFont font, ushort glyphId)
    {
        var style = font.Typeface.FontStyle;
        int styleKey = ((int)style.Weight << 4) | (int)style.Slant;
        var key = (font.Typeface.FamilyName, font.Typeface.FontId, styleKey, font.Size, glyphId);
        return GlyphPathCache.GetOrAdd(key,
            _ => font.GetGlyphPath(glyphId) ?? new SKPath());
    }

    // 图片解码缓存：按资源管理器实例（每文档单例）分组，key = 多媒体资源 ID（P1-PERF2 加预算）。
    // 不同文档的资源 ID 可能重复，静态平铺会串图；ConditionalWeakTable 随
    // ResourceManage（即 OFDReader）释放而回收，不泄漏。SKBitmap 只读共享绘制，并发安全。
    // 每文档 LRU 按字节预算淘汰（ weigh = Width×Height×4 ）；淘汰不 Dispose（并发安全）。
    // J2：键含蒙版资源 ID —— 同一主图配不同 ImageMask 必须各自缓存，避免串图。
    // P1-MEM：键含目标设备像素尺寸 —— 大尺寸底纹按绘制尺寸在 DCT 域缩放解码，
    //        不同导出 DPI 的目标尺寸不同，必须分桶缓存（避免把 96dpi 的缩小解码结果给 300dpi 导出复用）。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
        ResourceManage, BoundedLruCache<(long ResourceId, long MaskId, int TargetW, int TargetH), SKBitmap?>> ImageDecodeCache = new();

    internal static BoundedLruCache<(long ResourceId, long MaskId, int TargetW, int TargetH), SKBitmap?> GetImageDecodeCache(ResourceManage resMgt)
    {
        var budget = s_cachePolicy.MaxImageDecodeBytes;
        return ImageDecodeCache.GetValue(resMgt, _ => new(
            budget,
            static bmp => bmp is null ? 0 : (long)bmp.Width * bmp.Height * 4,
            capacity: 64));
    }

    /// <summary>
    /// 计算图片在当前画布矩阵下的设备像素占位（包围盒向上取整），用于选择 JPEG 缩放解码因子。
    /// hasCtm 时图片归一化到单位正方形后经当前矩阵（PPM·Translate(Boundary)·CTM）映射；
    /// 无 CTM 时按 Boundary 尺寸铺满局部矩形再映射。无法确定时返回 (0,0) 表示不做缩放解码。
    /// </summary>
    private static (int W, int H) GetImageDeviceSize(SKCanvas canvas, STBox? boundary, bool hasCtm)
    {
        var m = canvas.TotalMatrix;
        float rw, rh;
        if (hasCtm) { rw = 1f; rh = 1f; }
        else
        {
            if (boundary is null) return (0, 0);
            rw = (float)boundary.Width; rh = (float)boundary.Height;
            if (rw <= 0 || rh <= 0) return (0, 0);
        }
        var p0 = m.MapPoint(new SKPoint(0, 0));
        var p1 = m.MapPoint(new SKPoint(rw, 0));
        var p2 = m.MapPoint(new SKPoint(0, rh));
        var p3 = m.MapPoint(new SKPoint(rw, rh));
        double minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
        double maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
        double minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
        double maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
        int w = (int)Math.Ceiling(maxX - minX), h = (int)Math.Ceiling(maxY - minY);
        return w > 0 && h > 0 ? (w, h) : (0, 0);
    }
    /// <summary>
    /// 将指定页渲染为位图。
    /// </summary>
    /// <param name="page">页对象（含图层与图元）</param>
    /// <param name="resMgt">资源管理器（解析字体 / 图像）</param>
    /// <param name="pageWmm">页面宽度（mm）</param>
    /// <param name="pageHmm">页面高度（mm）</param>
    /// <param name="opts">配置项</param>
    /// <param name="annots">页面注释实体（可为 null）；非 null 时在图层之后绘制注释外观（对齐 Java AWTMaker）</param>
    /// <param name="templates">页面引用的模板页（ZOrder + 内容）；模板层按引用 ZOrder 与页面层统一排序合成</param>
    /// <param name="stamps">签名印章贴图（Boundary + 图片字节 + 格式声明，来自 <see cref="StampExtractor"/>）；在图层与注释之后绘制</param>
    /// <returns>渲染后的位图；页为空时返回 null</returns>
    public static SKBitmap? Render(
        PageObject? page,
        ResourceManage resMgt,
        double pageWmm,
        double pageHmm,
        ConverterOptions opts,
        IReadOnlyList<AnnotionEntity>? annots = null,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates = null,
        IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>? stamps = null)
    {
        if (page is null) return null;

        int w = (int)Math.Max(1, Math.Round(pageWmm * opts.PPM));
        int h = (int)Math.Max(1, Math.Round(pageHmm * opts.PPM));

        long tProfBitmap = RenderProfiler.On ? RenderProfiler.Now() : 0;
        var bitmap = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(opts.Background.R, opts.Background.G, opts.Background.B, opts.Background.A));
        if (RenderProfiler.On) RenderProfiler.AddBitmap(RenderProfiler.Now() - tProfBitmap);
        long tProfRenderTo = RenderProfiler.On ? RenderProfiler.Now() : 0;
        RenderTo(canvas, page, resMgt, opts, annots, templates, stamps);
        if (RenderProfiler.On) RenderProfiler.AddRenderTo(RenderProfiler.Now() - tProfRenderTo);
        return bitmap;
    }

    /// <summary>
    /// 将指定页绘制到任意 <see cref="SKCanvas"/>（位图画布、SVG 画布、PDF 画布皆可）。
    /// <para>
    /// 方法内部先按 <see cref="ConverterOptions.PPM"/> 缩放画布，
    /// 之后所有绘制均以**毫米**为单位——与 OFD 内部单位一致。
    /// 调用方需自行准备画布尺寸与背景。
    /// </para>
    /// </summary>
    /// <param name="canvas">目标画布（不会被本方法释放）</param>
    /// <param name="page">页对象</param>
    /// <param name="resMgt">资源管理器</param>
    /// <param name="opts">配置项</param>
    /// <param name="annots">页面注释实体（可为 null）；非 null 时在图层之后绘制注释外观（对齐 Java AWTMaker）</param>
    /// <param name="templates">页面引用的模板页（ZOrder + 内容）；模板层按引用 ZOrder 与页面层统一排序合成</param>
    /// <param name="stamps">签名印章贴图（Boundary + 图片字节 + 格式声明）；在图层与注释之后绘制</param>
    /// <param name="svgCanvas">是否 SVG 画布；为 true 且 <see cref="ConverterOptions.SvgTextAsPath"/> 开启时，文字用字形轮廓输出</param>
    /// <param name="pdfCanvas">是否 PDF 画布；为 true 且 <see cref="ConverterOptions.PdfTextAsPath"/> 开启时，文字用字形轮廓输出（不嵌入字体）</param>
    /// <param name="tplCache">模板层画面缓存；非 null 且 <see cref="ConverterOptions.ReuseTemplatePicture"/> 开启时，
    /// 同一模板页仅录制一次、后续页回放。跨页复用需由调用方在整份文档范围内持有同一实例。</param>
    public static void RenderTo(
        SKCanvas canvas,
        PageObject? page,
        ResourceManage resMgt,
        ConverterOptions opts,
        IReadOnlyList<AnnotionEntity>? annots = null,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates = null,
        IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>? stamps = null,
        bool svgCanvas = false,
        bool pdfCanvas = false,
        TemplateLayerCache? tplCache = null)
    {
        if (page is null) return;

        var prevSvg = _textAsPath.Value;
        _textAsPath.Value = (svgCanvas && opts.SvgTextAsPath) || (pdfCanvas && opts.PdfTextAsPath);
        if (svgCanvas && opts.SvgImagePassthrough) BeginSvgImageRecords();
        long tProfRecord = RenderProfiler.On ? RenderProfiler.Now() : 0;
        try
        {
            RenderToCore(canvas, page, resMgt, opts, annots, templates, stamps, tplCache);
        }
        finally
        {
            if (RenderProfiler.On) RenderProfiler.AddRecord(RenderProfiler.Now() - tProfRecord);
            _textAsPath.Value = prevSvg;
        }
    }

    private static void RenderToCore(
        SKCanvas canvas,
        PageObject? page,
        ResourceManage resMgt,
        ConverterOptions opts,
        IReadOnlyList<AnnotionEntity>? annots,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates,
        IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>? stamps,
        TemplateLayerCache? tplCache = null)
    {
        if (page is null) return;

        int restoreTo = canvas.Save();
        try
        {
            // 合成模板层与页面内容层，按统一 Z 序绘制：
            //   模板层取页面引用（CT_Template.ZOrder）的顺序，映射为 *_Template 变体；
            //   页面层取图层自身 Type。枚举序天然满足 Background < Body < Foreground，
            //   且 *_Template 排在同组页面层之前（模板在下、页面内容在上）。
            //
            // 模板层以「整张模板页」为一个绘制单元（Layer 为 null、TplPage 非 null），
            // 页面层以单图层为单元。绝不把模板拆成多条图层记录——否则模板复用会把
            // 整张模板按图层数重复绘制（zsbk.ofd 的 TPL_1 有 2 个图层，会导致输出翻倍）。
            var renderLayers = new List<(int Priority, int Seq, CTLayer? Layer, PageObject? TplPage)>();
            int seq = 0;
            if (templates is not null)
            {
                foreach (var (zOrder, tplPage) in templates)
                {
                    if (tplPage?.Content is null) continue;
                    renderLayers.Add(((int)ToTemplateVariant(zOrder), seq++, null, tplPage));
                }
            }
            var content = page.Content;
            if (content is not null)
            {
                foreach (var l in content.GetLayers())
                    renderLayers.Add(((int)l.LayerType, seq++, l, null));
            }

            // 按图层 Z 序绘制（Background → Body → Foreground）
            foreach (var (_, _, layer, tplPage) in renderLayers.OrderBy(g => g.Priority).ThenBy(g => g.Seq))
            {
                // 模板层：复用开启时整页录制/回放，否则整页直绘
                if (tplPage is not null)
                {
                    if (tplCache is not null && opts.ReuseTemplatePicture)
                        DrawTemplatePage(canvas, tplPage, resMgt, opts, tplCache);
                    else
                        DrawTemplateLayers(canvas, tplPage, resMgt, opts);
                    continue;
                }

                if (layer is null) continue;

                // 图层级 DrawParam 级联（透明度乘积 + 可见性）
                double layerAlpha = 1.0;
                bool layerVisible = true;
                if (layer.DrawParam is not null)
                {
                    var dp = resMgt.GetDrawParamResolved(layer.DrawParam);
                    if (dp is not null)
                    {
                        layerVisible = dp.Visible;
                        if (dp.RawAlpha is not null) layerAlpha *= dp.RawAlpha.Value / 255.0;
                    }
                }
                if (!layerVisible) continue;

                DrawLayerObjects(canvas, layer, resMgt, opts, layerAlpha);
            }

            // 页面注释外观：图层全部画完后绘制（对齐 Java AWTMaker.writePage 末尾的
            // 「绘制注解对象」循环——电子印章、水印等注释均走此路径）。
            if (annots is not null && annots.Count > 0)
                RenderAnnots(canvas, annots, resMgt, opts);

            // 签名印章贴图（SES 电子印章）：最后绘制，保证盖在全部内容之上。
            if (stamps is not null)
                foreach (var (boundary, picture, pictureType) in stamps)
                    DrawStamp(canvas, boundary, picture, pictureType, opts);
        }
        finally
        {
            canvas.RestoreToCount(restoreTo);
        }
    }

    /// <summary>
    /// 绘制一个图层的全部图元（含图层级 α 的向后级联）。
    /// </summary>
    /// <param name="canvas">目标画布</param>
    /// <param name="layer">待绘制图层</param>
    /// <param name="resMgt">资源管理器</param>
    /// <param name="opts">配置项</param>
    /// <param name="layerAlpha">图层级已累积的有效不透明度</param>
    private static void DrawLayerObjects(SKCanvas canvas, CTLayer layer, ResourceManage resMgt,
        ConverterOptions opts, double layerAlpha)
    {
        var objs = layer.GetGraphicObjects();
        // GetGraphicObjects 已递归展开 PageBlock，顺序即 Z 序
        foreach (var obj in objs)
        {
            if (obj is null) continue;

            // 图元级 DrawParam 级联（继承图层级 α）
            if (!TryResolveGraphicUnitStyle(obj, resMgt, layerAlpha,
                    out double objAlpha, out bool objVisible, out var dp))
                continue;

            DrawGraphicUnit(canvas, obj, resMgt, opts, objAlpha, dp);
        }
    }

    /// <summary>
    /// 解析单个图元的有效样式：DrawParam（含 ParentID 继承链）α × 图元自身 Alpha，
    /// 以及 Visible 级联。供页面图层与复合对象内部的图元共用，保证两处语义一致。
    /// </summary>
    /// <param name="unit">图元（文字/路径/图像/复合对象）</param>
    /// <param name="resMgt">资源管理器</param>
    /// <param name="parentAlpha">父级已累积的有效不透明度（图层 α 或复合对象 α）</param>
    /// <param name="effAlpha">输出：有效不透明度</param>
    /// <param name="visible">输出：是否可见</param>
    /// <param name="dp">输出：已解析（含继承链）的绘制参数，可为 null</param>
    /// <returns>可见且 α&gt;0 时为 true，否则 false（调用方应跳过绘制）</returns>
    private static bool TryResolveGraphicUnitStyle(CTGraphicUnit unit, ResourceManage resMgt,
        double parentAlpha, out double effAlpha, out bool visible, out CT_DrawParam? dp)
    {
        effAlpha = parentAlpha;
        visible = true;
        dp = null;

        if (unit.DrawParam is not null)
        {
            dp = resMgt.GetDrawParamResolved(unit.DrawParam);
            if (dp is not null)
            {
                if (!dp.Visible) visible = false;
                if (dp.RawAlpha is not null) effAlpha *= dp.RawAlpha.Value / 255.0;
            }
        }

        // 图元自身 Visible（缺省 true）与 Alpha（缺省 255）
        if (!unit.Visible) visible = false;
        var ownAlpha = unit.Alpha;
        if (ownAlpha is not null) effAlpha *= ownAlpha.Value / 255.0;

        return visible && effAlpha > 0;
    }

    /// <summary>
    /// 绘制一整张模板页（自适应复用：首次直接绘制，确认共享后才录制）。
    /// <para>
    /// 录制 <see cref="SKPicture"/> 本身比直接绘制更贵，若无差别先录制，会在模板不被共享时
    /// 变成净损失。因此：
    /// </para>
    /// <list type="number">
    ///   <item><description>首次遇到：直接逐图元绘制，不录制（与不用本优化完全等价）；</description></item>
    ///   <item><description>第二次遇到：确认确被共享，录制一次并立即回放；</description></item>
    ///   <item><description>之后：仅回放记录树。</description></item>
    /// </list>
    /// <para>
    /// <b>含图像/复合对象的模板不复用</b>（<see cref="TemplateLayerCache.SupportsRecording"/>）：
    /// 录制画布上的 <c>DrawBitmap</c> 会被 Skia 快照成一张与当前画布矩阵匹配的整幅位图
    /// （zsbk.ofd 实测：原图引用变成 2388×3478 的 5.4MB 位图），导致 PDF 体积暴涨且
    /// 画质受录制矩阵量化影响。此类模板回退到逐图元绘制，保证输出与不复用时逐字节一致。
    /// </para>
    /// <para>
    /// 录制态画布矩阵保持单位矩阵：本渲染器不设全局缩放（PPM 已烘焙进各图元矩阵），
    /// 因此录制与回放的坐标系一致。
    /// </para>
    /// <para>
    /// 回放用 <c>DrawPicture(pic)</c> 而非 <c>DrawPicture(pic, matrix, paint)</c>：
    /// 后者在 SkiaSharp 2.88 中会额外插入一次 SaveLayer，可能改变半透明图层的混合结果。
    /// </para>
    /// </summary>
    private static void DrawTemplatePage(SKCanvas canvas, PageObject tplPage,
        ResourceManage resMgt, ConverterOptions opts, TemplateLayerCache cache)
    {
        var key = new TemplateLayerCache.Key(
            tplPage.Element,
            opts.PPM,
            opts.TextSizeScale,
            opts.AntiAlias,
            PreferTextAsPath);

        // 已录制：直接回放
        if (cache.TryGetPicture(key, out var recorded))
        {
            canvas.DrawPicture(recorded);
            return;
        }

        // 含图像/复合对象的模板：录制会改变输出（位图快照），一律直绘
        if (!TemplateLayerCache.SupportsRecording(tplPage))
        {
            DrawTemplateLayers(canvas, tplPage, resMgt, opts);
            return;
        }

        // 首次出现：直接绘制，不付出录制成本
        if (!cache.MarkSeen(key))
        {
            DrawTemplateLayers(canvas, tplPage, resMgt, opts);
            return;
        }

        // 第二次出现：确认共享，录制一次供后续回放
        var cull = new SKRect(0, 0,
            (float)Math.Max(1, opts.PPM * 100),
            (float)Math.Max(1, opts.PPM * 100));

        using var recorder = new SKPictureRecorder();
        var recCanvas = recorder.BeginRecording(cull);
        DrawTemplateLayers(recCanvas, tplPage, resMgt, opts);
        var pic = recorder.EndRecording();
        cache.PutPicture(key, pic);
        canvas.DrawPicture(pic);
    }

    /// <summary>
    /// 逐图层绘制模板页内容（含图层级 DrawParam 级联）。
    /// 供模板首次绘制与录制两条路径共用，保证两者绘制指令完全一致。
    /// </summary>
    private static void DrawTemplateLayers(SKCanvas canvas, PageObject tplPage,
        ResourceManage resMgt, ConverterOptions opts)
    {
        var tplContent = tplPage.Content;
        if (tplContent is null) return;

        foreach (var layer in tplContent.GetLayers())
        {
            if (layer is null) continue;

            double layerAlpha = 1.0;
            bool layerVisible = true;
            if (layer.DrawParam is not null)
            {
                var dp = resMgt.GetDrawParamResolved(layer.DrawParam);
                if (dp is not null)
                {
                    layerVisible = dp.Visible;
                    if (dp.RawAlpha is not null) layerAlpha *= dp.RawAlpha.Value / 255.0;
                }
            }
            if (!layerVisible) continue;

            DrawLayerObjects(canvas, layer, resMgt, opts, layerAlpha);
        }
    }

    /// <summary>
    /// 绘制单个图元（文字 / 路径 / 图像 / 复合对象）：含 DrawParam 透明度、裁剪区域与完整变换矩阵。
    /// 供页面图层与注释外观渲染共用。
    /// </summary>
    private static void DrawGraphicUnit(SKCanvas canvas, CTGraphicUnit obj, ResourceManage resMgt,
        ConverterOptions opts, double objAlpha, CT_DrawParam? dp)
    {
        canvas.Save();

        ApplyClips(canvas, obj, opts);
        ApplyGraphicUnitMatrix(canvas, obj, opts);

        switch (obj)
        {
            case CTText text:
                DrawText(canvas, text, resMgt, opts, objAlpha, dp);
                break;
            case CTPath path:
                DrawPath(canvas, path, resMgt, opts, objAlpha, dp);
                break;
            case CTImage image:
                DrawImage(canvas, image, resMgt, obj.Boundary, obj.CTM is { Count: >= 6 }, objAlpha);
                break;
            case CT_Composite composite:
                // 复合对象：矩阵/裁剪已由上方统一施加，此处只需解引用并递归其内容。
                // 累积的 objAlpha 向下传递，使内部图元继承复合对象的 α（P0-1 复合对象继承修复）。
                RenderCompositeContent(canvas, composite, resMgt, opts, 0, objAlpha);
                break;
        }

        canvas.Restore();
    }

    /// <summary>
    /// 应用图元裁剪区域（P0-B）：同一 Clip 内多 Area 取<b>布尔并集</b>，多个 Clip 之间取交集。
    /// <para>
    /// 标准 OFD 的 Area/Path 坐标位于对象空间，需经
    /// <c>Scale(PPM) · Translate(Boundary.TopLeft) · [obj.CTM if TransFlag] · AreaCTM</c>
    /// 变换到设备像素；归一化 CTM（线性项约等于 Boundary 宽高倒数）时再乘回 Boundary 宽高。
    /// 与 Java AWTMaker.clipShape / Go DefaultBackend.Clip 对齐。
    /// </para>
    /// <para>
    /// 兼容 NetOfd.Layout / Graphics2D 历史写法：Area 直属 Boundary/AbbreviatedData 且无 Path 子节点，
    /// 其坐标已是页面绝对 mm，保持旧行为（仅乘 PPM），不叠加 Boundary 偏移。
    /// </para>
    /// </summary>
    private static void ApplyClips(SKCanvas canvas, CTGraphicUnit obj, ConverterOptions opts)
    {
        var clips = obj.GetClips();
        if (clips is null) return;
        var boundary = obj.Boundary;
        float ppm = (float)opts.PPM;

        // TransFlag=true 时裁剪区受对象外层 CTM 影响（旧式扩展，Go usesObjectMatrix）。
        bool useObjCtm = clips.TransFlag && obj.CTM is { Count: >= 6 };

        foreach (var clip in clips.Clips)
        {
            SKPath? union = null;
            foreach (var area in clip.Areas)
            {
                if (string.IsNullOrWhiteSpace(area.AbbreviatedData)) continue;
                using var src = OfdPathParser.Parse(area.AbbreviatedData);
                if (src.IsEmpty) continue;

                var m = SKMatrix.CreateScale(ppm, ppm);
                var clipObj = area.ClipObject;
                if (clipObj is not null)
                {
                    // 裁剪区先在对象空间经 CTM 变换，再平移到 Boundary 原点，最后 ×PPM。
                    // 与 ApplyGraphicUnitMatrix 的 Scale(PPM)·Translate(Boundary)·CTM 一致；
                    // 若把 Translate 放在 CTM 之后，Boundary 原点会被 CTM 二次缩放（275× 时飞出画布）。
                    // 只要存在规范子节点 ClipObject/Path，坐标就是对象空间（相对 Boundary 原点），
                    // 必须平移；不能因 Boundary 顶边略超出页面（负 TopLeftY）而跳过平移——Apple 报告
                    // 第 7/37/59 页图片 Boundary.Y=-0.4588、裁剪路径 0..250.46 被当作页绝对坐标，
                    // 整图右半被错误裁掉（PNG 只渲染出左半边）。
                    if (boundary is not null)
                        m = SKMatrix.Concat(m, SKMatrix.CreateTranslation(
                            (float)boundary.TopLeftX, (float)boundary.TopLeftY));
                    // Area/Path 的 Boundary 是该 Path 在对象坐标系中的包围盒，
                    // AbbreviatedData 相对该 Boundary 左上角（与所有 OFD 图元一致）。
                    // 必须再叠加 clipObj.Boundary.TopLeft，否则裁剪圆/裁剪框整体错位，
                    // Apple 报告第 42 页 5676 个带圆形裁剪的绿色虚线斜线溢出成大片斜纹。
                    var clipBox = clipObj switch
                    {
                        CTPath cp => cp.Boundary,
                        CTText ct => ct.Boundary,
                        _ => null
                    };
                    if (clipBox is { } cbx)
                        m = SKMatrix.Concat(m, SKMatrix.CreateTranslation(
                            (float)cbx.TopLeftX, (float)cbx.TopLeftY));
                    if (useObjCtm) m = SKMatrix.Concat(m, ToSKMatrix(obj.CTM!));

                    var areaCtm = area.CTM ?? (clipObj as CTPath)?.CTM;
                    bool normalized = false;
                    if (areaCtm is { Count: >= 6 } && boundary is not null &&
                        boundary.Width > 0 && boundary.Height > 0)
                    {
                        // Java isNormalizedClipCtm：|a|·w≈1 且 |d|·h≈1 → CTM 把页面坐标归一化到 [0,1]。
                        normalized = Math.Abs(Math.Abs(areaCtm[0]) * boundary.Width - 1) < 0.05
                                 && Math.Abs(Math.Abs(areaCtm[3]) * boundary.Height - 1) < 0.05;
                        m = SKMatrix.Concat(m, ToSKMatrix(areaCtm));
                        if (normalized)
                            m = SKMatrix.Concat(m, SKMatrix.CreateScale((float)boundary.Width, (float)boundary.Height));
                    }
                    else if (areaCtm is { Count: >= 6 })
                    {
                        m = SKMatrix.Concat(m, ToSKMatrix(areaCtm));
                    }
                    else if (!useObjCtm && clipObj is CTPath cp && cp.Boundary is { } cb &&
                             Math.Abs(cb.Width - 1) < 1e-3 && Math.Abs(cb.Height - 1) < 1e-3 &&
                             boundary is not null && boundary.Width > 0 && boundary.Height > 0)
                    {
                        // Java isUnitClipBox：无 CTM 但裁剪盒为 1×1 → 归一化坐标，按 Boundary 放大。
                        // TransFlag=true 时 obj.CTM 已承担该缩放，不能再叠加，否则 275× 重复放大把裁剪区推出画布。
                        m = SKMatrix.Concat(m, SKMatrix.CreateScale((float)boundary.Width, (float)boundary.Height));
                    }
                }
                // else 历史写法：坐标已是页面绝对 mm，仅 PPM。

                using var mapped = new SKPath();
                src.Transform(m, mapped);
                if (mapped.IsEmpty) continue;

                if (union is null)
                {
                    union = new SKPath(mapped);
                }
                else
                {
                    using var merged = union.Op(mapped, SKPathOp.Union);
                    union.Dispose();
                    union = merged is null ? new SKPath() : new SKPath(merged);
                }
            }
            if (union is not null)
            {
                canvas.ClipPath(union, SKClipOperation.Intersect, opts.AntiAlias);
                union.Dispose();
            }
        }
    }

    /// <summary>
    /// 应用图元的完整变换矩阵（Skia 列向量约定，p' = M · p）：
    /// M = Scale(PPM) · Translate(Boundary) · CTM，
    /// 即点先在图元坐标系内经 CTM 形变，再平移到 Boundary 左上角，最后整体乘 PPM。
    /// <para>
    /// 必须用 SetMatrix 直接写入“绝对矩阵”，不能依赖 canvas.Concat/Translate
    /// 的前乘/后乘语义——实测 Skia 的 Concat(M) 等价于 M · current（传入矩阵
    /// 作用在最外层）。若改用 Translate(Boundary) 后 Concat(CTM) 会得到
    /// CTM · T，平移量被 CTM 二次缩放，使带 CTM 的图元落到错误位置。
    /// </para>
    /// </summary>
    private static void ApplyGraphicUnitMatrix(SKCanvas canvas, CTGraphicUnit obj, ConverterOptions opts)
    {
        var m = canvas.TotalMatrix;
        m = SKMatrix.Concat(m, SKMatrix.CreateScale((float)opts.PPM, (float)opts.PPM));
        var b = obj.Boundary;
        if (b is not null)
            m = SKMatrix.Concat(m, SKMatrix.CreateTranslation((float)b.TopLeftX, (float)b.TopLeftY));
        if (obj.CTM is { Count: >= 6 } ctm)
            m = SKMatrix.Concat(m, ToSKMatrix(ctm));
        canvas.SetMatrix(m);
    }

    // ── 页面注释（对齐 Java AWTMaker.writePage 注解对象循环）────

    /// <summary>把图层基础类型映射为对应的 *_Template 变体（模板层排在同组页面层之前）。</summary>
    private static LayerType ToTemplateVariant(LayerType type) => type switch
    {
        LayerType.Background or LayerType.Background_Template => LayerType.Background_Template,
        LayerType.Body or LayerType.Body_Template => LayerType.Body_Template,
        _ => LayerType.Foreground_Template,
    };

    /// <summary>
    /// 绘制签名印章贴图：等比缩放放进 Boundary（页坐标 mm）内并居中，
    /// 坐标按 <see cref="ConverterOptions.PPM"/> 换算为像素（与图元一致，无全局画布缩放）。
    /// <para>
    /// 支持两类章体：位图（PNG/JPG/SVG，SkiaSharp 直接解码）与
    /// GB/T 38540 矢量章（PictureType="OFD"，zip 迷你 OFD 包）——矢量章用本渲染器
    /// 自身离屏渲染（不递归印章，防环）。
    /// </para>
    /// </summary>
    private static void DrawStamp(SKCanvas canvas, Core.BasicType.STBox boundary,
        byte[] picture, string pictureType, ConverterOptions opts)
    {
        if (boundary.Width <= 0 || boundary.Height <= 0 || picture.Length == 0) return;

        double ppm = opts.PPM;

        // 矢量章（迷你 OFD 包）→ 离屏渲染为位图
        SKBitmap? vectorBmp = null;
        SKImage? img = null;
        try
        {
            if (picture[0] == 0x50 && picture[1] == 0x4B || // zip 魔数 PK
                "ofd".Equals(pictureType, StringComparison.OrdinalIgnoreCase))
            {
                vectorBmp = RenderVectorStamp(picture, opts);
            }
            if (vectorBmp is null)
                img = SKImage.FromEncodedData(picture);
            if (img is null && vectorBmp is null) return;

            // 印章白底清理（Java ImageUtils.clearWhiteBackground）：SKImage 不可写像素，转位图后处理。
            if (opts.ClearStampBackground)
            {
                if (img is not null)
                {
                    var cleanedBmp = SKBitmap.FromImage(img);
                    img.Dispose();
                    img = null;
                    StampBackgroundCleaner.Clear(cleanedBmp, opts.StampBackgroundGrayThreshold);
                    vectorBmp = cleanedBmp;
                }
                else
                {
                    StampBackgroundCleaner.Clear(vectorBmp!, opts.StampBackgroundGrayThreshold);
                }
            }

            double scale = img is not null
                ? Math.Min(boundary.Width / img.Width, boundary.Height / img.Height)
                : Math.Min(boundary.Width / vectorBmp!.Width, boundary.Height / vectorBmp.Height);
            double sw = img?.Width ?? vectorBmp!.Width;
            double sh = img?.Height ?? vectorBmp!.Height;
            double dw = sw * scale, dh = sh * scale;
            double dx = boundary.TopLeftX + (boundary.Width - dw) / 2;
            double dy = boundary.TopLeftY + (boundary.Height - dh) / 2;

            var dest = new SKRect(
                (float)(dx * ppm), (float)(dy * ppm),
                (float)((dx + dw) * ppm), (float)((dy + dh) * ppm));
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.High };
            if (img is not null) canvas.DrawImage(img, dest, paint);
            else canvas.DrawBitmap(vectorBmp, dest, paint);
        }
        finally
        {
            img?.Dispose();
            vectorBmp?.Dispose();
        }
    }

    /// <summary>
    /// 将 GB/T 38540 矢量章（zip 形式的迷你 OFD 包）离屏渲染为位图。
    /// 递归保护：渲染章体页时不提取/绘制其自身签名印章。
    /// <para>
    /// 背景必须<b>透明</b>：章以"盖章"方式叠加在宿主页内容之上，
    /// 若用白色背景位图会把 Boundary 矩形内的页面文字全部遮住。
    /// </para>
    /// </summary>
    private static SKBitmap? RenderVectorStamp(byte[] picture, ConverterOptions opts)
    {
        try
        {
            using var ms = new MemoryStream(picture);
            using var reader = new NetOfd.Reader.OFDReader(ms);
            var page = reader.GetPage(0);
            if (page is null) return null;
            var (wmm, hmm) = PageSizeUtil.GetPageSize(reader, 0);
            // 章体按宿主页 PPM 的超采样倍率渲染：宿主 PPM（≈2.835）只有 85×57 px，
            // 印文小字模糊；4 倍超采样后弧形小字清晰，边界缩放按比例适配不受影响。
            // 单边封顶约 1500px，防止异常大的章体页撑爆内存。
            double factor = Math.Clamp(1500.0 / Math.Max(1.0, Math.Max(wmm, hmm) * opts.PPM), 1.0, 4.0);
            var stampOpts = new ConverterOptions
            {
                PPM = opts.PPM * factor,
                Background = new RasterColor(0, 0, 0, 0),
            };
            return Render(page, reader.GetResourceManager(), wmm, hmm, stampOpts);
        }
        catch
        {
            return null; // 章 包损坏/非 OFD 结构时静默跳过
        }
    }

    /// <summary>
    /// 渲染页面注释外观：每个 <see cref="NetOfd.Core.Annotation.PageAnnot.Annot.Appearance"/>（CT_PageBlock）按 Boundary
    /// 平移到页面位置后，递归绘制其中的图元（文字 / 路径 / 图像 / 复合对象）。
    /// 电子印章（Stamp）、水印等注释均走此路径。
    /// <para>
    /// 水印组透明度：当注释外观内所有带 Alpha 的图元共享同一有效 Alpha（且无 DrawParam α）时，
    /// 先在透明临时画布以不透明方式绘制整组图元，再按该 Alpha 一次性合成——对齐参考 PDF 的
    /// Form XObject + /ca 组透明度语义，避免同一组斜向水印交叠处 α 重复相乘而整体偏深。
    /// </para>
    /// </summary>
    private static void RenderAnnots(SKCanvas canvas, IReadOnlyList<AnnotionEntity> annots,
        ResourceManage resMgt, ConverterOptions opts)
    {
        foreach (var entity in annots)
        {
            if (entity.Annots is null) continue;
            foreach (var annot in entity.Annots)
            {
                var appearance = annot.Appearance;
                if (appearance is null) continue;

                canvas.Save();
                try
                {
                    // Appearance.Boundary 即注释在页面上的位置（mm）；
                    // 本渲染器画布无全局缩放，故按 PPM 换算为像素平移。
                    var b = appearance.Boundary;
                    if (b is not null)
                        canvas.Translate((float)(b.TopLeftX * opts.PPM), (float)(b.TopLeftY * opts.PPM));

                    if (TryGetUniformAnnotAlpha(appearance, out byte groupAlpha))
                    {
                        using var layer = new SKBitmap(canvas.Width, canvas.Height);
                        using var layerCanvas = new SKCanvas(layer);
                        RenderBlockChildren(layerCanvas, appearance, resMgt, opts, 0,
                            parentAlpha: 1.0, ignoreOwnAlpha: true);
                        // 临时层已是像素坐标，合成时用单位矩阵避免外层 mm→px/注释平移再次缩放
                        var saved = canvas.TotalMatrix;
                        canvas.SetMatrix(SKMatrix.Identity);
                        try
                        {
                            using var paint = new SKPaint { Color = new SKColor(255, 255, 255, groupAlpha), FilterQuality = SKFilterQuality.Low };
                            using var img = SKImage.FromBitmap(layer);
                            canvas.DrawImage(img, new SKRect(0, 0, layer.Width, layer.Height), paint);
                        }
                        finally { canvas.SetMatrix(saved); }
                    }
                    else
                    RenderBlockChildren(canvas, appearance, resMgt, opts, 0);
                }
                finally
                {
                    canvas.Restore();
                }
            }
        }
    }

    /// <summary>检测注释外观是否所有带 Alpha 的图元共享同一非空 Alpha（且无 DrawParam α）。</summary>
    private static bool TryGetUniformAnnotAlpha(OFDElement appearance, out byte alpha)
    {
        alpha = 255;
        bool found = false;
        foreach (var e in appearance.Element.Descendants())
        {
            switch (e.Name.LocalName)
            {
                case "TextObject":
                case "ImageObject":
                case "PathObject":
                case "CompositeObject":
                    // DrawParam α 与组透明度语义可能不同，保守回退逐图元混合
                    if (e.Attribute("DrawParam") is not null) return false;
                    var a = e.Attribute("Alpha");
                    if (a is null) continue;
                    if (!byte.TryParse(a.Value, out var v) || v == 255) return false;
                    if (found && v != alpha) return false;
                    alpha = v; found = true;
                    break;
            }
        }
        return found;
    }

    /// <summary>
    /// 递归渲染页块容器内的子元素：图元直接绘制，PageBlock/Content/Layer 下钻，
    /// CompositeObject 经 <see cref="ResourceManage.GetCompositeGraphicUnit"/> 解引用后递归。
    /// </summary>
    /// <param name="canvas">Skia 画布。</param>
    /// <param name="block">页块容器（Appearance / CT_PageBlock / Content 等任意 OFDElement）</param>
    /// <param name="resMgt">资源管理器，用于解引用复合对象等资源引用。</param>
    /// <param name="opts">转换选项（PPM 等）。</param>
    /// <param name="depth">当前递归深度，用于防御自引用或超深嵌套。</param>
    /// <param name="parentAlpha">父容器（复合对象）已累积的有效不透明度，内部图元在此基础上继续级联。</param>
    /// <param name="ignoreOwnAlpha">注释组透明度路径：忽略图元自身 Alpha 与 DrawParam，由外层一次性合成。</param>
    private static void RenderBlockChildren(SKCanvas canvas, OFDElement block,
        ResourceManage resMgt, ConverterOptions opts, int depth, double parentAlpha = 1.0,
        bool ignoreOwnAlpha = false)
    {
        // 防御：异常文件可能构造出自引用或超深嵌套
        if (depth > 32) return;

        foreach (var e in block.Element.Elements())
        {
            var local = e.Name.LocalName;
            switch (local)
            {
                case "TextObject":
                case "ImageObject":
                case "PathObject":
                case "CompositeObject":
                    // 与页面图层图元走同一套样式解析：DrawParam（含继承链）× 自身 Alpha/Visible。
                    // 修复前这里硬编码 alpha=1.0、dp=null，导致复合对象内部的 alpha/DrawParam 全部丢失。
                    CTGraphicUnit unit = local switch
                    {
                        "TextObject" => new CTText(e),
                        "ImageObject" => new CTImage(e),
                        "PathObject" => new CTPath(e),
                        _ => new CT_Composite(e)
                    };
                    CT_DrawParam? dp;
                    double eff;
                    if (ignoreOwnAlpha)
                    {
                        if (!unit.Visible) break;
                        eff = parentAlpha;
                        dp = null;
                    }
                    else
                    {
                        if (!TryResolveGraphicUnitStyle(unit, resMgt, parentAlpha,
                                out eff, out var visible, out dp) || !visible) break;
                    }
                    DrawGraphicUnit(canvas, unit, resMgt, opts, eff, dp);
                    break;
                case "PageBlock":
                case "Content":
                case "Layer":
                    RenderBlockChildren(canvas, new CT_PageBlock(e), resMgt, opts, depth + 1, parentAlpha, ignoreOwnAlpha);
                    break;
            }
        }
    }

    /// <summary>
    /// 渲染复合对象：按 ResourceID 解引用矢量图像资源（CT_VectorG），
    /// 将其 Content 内的图元按 CompositeObject 自身的 Boundary/CTM 绘制。
    /// 对齐 Java AWTMaker.writeComposite（VectorG 的 Width/Height 为裁剪语义，不做额外缩放；
    /// 缩放由图元自身 CTM 承担）。
    /// </summary>
    /// <summary>
    /// 解引用并渲染复合对象内容：按 ResourceID 取矢量图像资源（CT_VectorG），
    /// 递归绘制其 Content 内的图元。调用方需已施加复合对象自身的矩阵与裁剪
    /// （<see cref="DrawGraphicUnit"/> 或 <see cref="RenderBlockChildren"/> 均已处理）。
    /// 对齐 Java AWTMaker.writeComposite：VectorG 的 Width/Height 为裁剪语义，不做额外缩放，
    /// 缩放由图元自身 CTM 承担。
    /// </summary>
    private static void RenderCompositeContent(SKCanvas canvas, CT_Composite composite,
        ResourceManage resMgt, ConverterOptions opts, int depth, double parentAlpha = 1.0)
    {
        var refId = composite.ResourceID;
        if (refId is null) return;

        var vectorG = resMgt.GetCompositeGraphicUnit(refId);
        if (vectorG is null) return;

        RenderBlockChildren(canvas, vectorG.GetContent(), resMgt, opts, depth + 1, parentAlpha);
    }

    // ── 文字 ────────────────────────────────────────────────
    private static void DrawText(SKCanvas canvas, CTText text, ResourceManage resMgt, ConverterOptions opts,
        double effAlpha = 1.0, CT_DrawParam? dp = null)
    {
        var ctFont = text.Font is not null ? resMgt.GetFont(text.Font.Value) : null;

        // 文本级 Bold/Weight/Italic 覆盖字体资源设置（很多 OFD 在 Text 上标粗/只写 Weight 而非 Font）
        bool weightBold = (text.Weight ?? 0) >= 600;
        bool fontBold = ctFont?.Bold ?? false;
        bool bold = text.Bold || weightBold || fontBold;
        bool italic = text.Italic || (ctFont?.Italic ?? false);

        // 填充色来自 TextColor(FillColor)，缺省回退 DrawParam 继承链，再退黑色；OFD 默认 Fill=true
        var fillColor = OfdColorUtil.ToSKColor(
            (CT_Color?)(text.TextColor ?? dp?.FillColor), SKColors.Black, resMgt);
        bool doFill = text.Fill;
        // 描边色来自 StrokeColor，缺省回退到填充色；OFD 默认 Stroke=false
        bool doStroke = text.Stroke;
        var strokeColor = OfdColorUtil.ToSKColor(text.StrokeColor, fillColor, resMgt);

        // 应用有效透明度（图层 α × 图元 DrawParam α × 图元自身 Alpha，累积乘积）
        fillColor = ApplyAlpha(fillColor, effAlpha);
        strokeColor = ApplyAlpha(strokeColor, effAlpha);
        // 轮廓字线宽取文本 LineWidth，缺省回退 DrawParam 链，再退 0.35mm
        float strokeW = (float)((text.LineWidth ?? dp?.RawLineWidth ?? 0.35) * opts.PPM);

        using var fillPaint = new SKPaint
        {
            IsAntialias = opts.AntiAlias,
            Style = SKPaintStyle.Fill,
            // 内嵌/子集字体（CT_Font.FontFile）优先于系统同名字体，避免票据/医疗 OFD 缺字方框。
            Typeface = OfdFontCache.GetTypeface(ctFont, bold, italic,
                ctFont is null ? null : resMgt.GetFontFileBytes(ctFont)),
            TextSize = (float)(text.Size * opts.TextSizeScale),
            Color = fillColor,
            TextAlign = SKTextAlign.Left,
            TextScaleX = (float)(text.HScale > 0 ? text.HScale : 1.0),
        };
        using var strokePaint = new SKPaint
        {
            IsAntialias = opts.AntiAlias,
            Style = SKPaintStyle.Stroke,
            Typeface = fillPaint.Typeface,
            TextSize = fillPaint.TextSize,
            Color = strokeColor,
            StrokeWidth = strokeW,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            TextAlign = SKTextAlign.Left,
            TextScaleX = fillPaint.TextScaleX,
        };

        // 合成粗体：Weight>=600 或 Text.Bold 但字体资源非粗体面（楷体/宋体等无粗体文件）时，
        // 用填充色以 0.0182em 细描边字身——对齐参考 PDF 的 2 Tr 伪粗体（hello.ofd Weight=700）。
        if ((text.Bold || weightBold) && !fontBold && !doStroke)
        {
            doStroke = true;
            strokePaint.Color = fillColor;
            strokePaint.StrokeWidth = (float)(0.0182 * fillPaint.TextSize);
        }

        fillPaint.GetFontMetrics(out var fm);
        float emPx = fillPaint.TextSize;                       // 字身框(em box)高度(px)
        // 字形包围盒中心相对基线的偏移（用于竖排时把字形在 em 框内竖直居中）
        float vCenterOff = (fm.Ascent + fm.Descent) / 2;

        int readDir = text.ReadDirection;
        int charDir = text.CharDirection;
        bool vertical = readDir == 90 || readDir == 270;

        // 竖排时改用居中对齐，便于绕字身框中心旋转
        if (vertical)
        {
            fillPaint.TextAlign = SKTextAlign.Center;
            strokePaint.TextAlign = SKTextAlign.Center;
        }

        // CGTransform 显式字形映射（模型有、渲染必须消费）：一次性构造并校验，
        // 非法映射整体回退 Unicode cmap；heap 分配仅在文本对象确实含 CGTransform 时发生。
        var codes = text.GetTextCodes();
        var glyphMap = GlyphTransformMap.TryCreate(
            text,
            codes.Select(c => (c.Text ?? "").Replace("\r", "").Replace("\n", "").Length).ToList(),
            fillPaint.Typeface?.GlyphCount ?? 0);
        using var glyphFont = glyphMap is null ? null : FontOf(fillPaint);
        int globalOffset = 0;

        foreach (var tc in codes)
        {
            var content = (tc.Text ?? "").Replace("\r", "").Replace("\n", "");
            int codeGlobalOffset = globalOffset;
            globalOffset += content.Length;
            if (content.Length == 0) continue;

            // 显式 GID（未命中映射处用字体 cmap）；null 表示整段无显式映射，保留原有绘制路径与字节。
            var explicitIds = glyphMap is null ? null
                : BuildExplicitGlyphIds(glyphMap, content, codeGlobalOffset, glyphFont!);

            double x = tc.X;
            double y = tc.Y;
            // DeltaX/DeltaY 支持 "g n v" 压缩语法，展开后按字数补齐（DeltaTool 对齐 Java）；
            // 标准 len-1 输入补齐一位、其余情况与原有尾值回退语义等价。
            var dx = DeltaTool.GetDelta(tc.DeltaX, content.Length);
            var dy = DeltaTool.GetDelta(tc.DeltaY, content.Length);
            double? width = tc.Width;
            int n = content.Length;

            // 两端对齐（均布）：OFD 规范 §7.7 TextCode.Width — 当该属性存在且字数>1 时，
            // 字形在 [起点, 起点+Width] 内均匀分布（首字在起点、末字在起点+Width），
            // 覆盖该阅读方向上的 DeltaX/DeltaY 推进量（交叉轴偏移仍生效）。
            bool justified = width.HasValue && width.Value > 0 && n > 1;

            if (vertical)
            {
                // 竖排：字符自上而下(90)或自下而上(270)堆叠，单字绕字身框中心按 CharDirection 旋转。
                // OFD 规范 §7.7：ReadDirection=90 时字符沿 Y 轴排列，TextCode 的 (X,Y) 为首个字符 em 框左上角。
                int vSign = readDir == 270 ? -1 : 1;
                double vStep = justified ? width!.Value / (n - 1) : 0;
                double centerX = x + emPx / 2.0;               // 首字字身框中心 X（交叉轴基线）
                double curY = y + emPx / 2.0;                  // 自然推进起点（首字字身框中心 Y）
                var chars = new char[n];
                var cxs = new float[n];
                var cys = new float[n];
                for (int i = 0; i < n; i++)
                {
                    // 交叉轴（横向）逐字偏移（沿用 Java 逐字绝对偏移语义）
                    float ox = (float)((i < dx.Count) ? dx[i] : (dx.Count > 0 ? dx[^1] : 0));
                    double centerY;
                    if (justified)
                    {
                        // 均布：沿阅读方向按 vStep 推进，中心 = em 框左上角 + emPx/2
                        double topLeftY = y + vSign * i * vStep;
                        centerY = topLeftY + emPx / 2.0;
                    }
                    else
                    {
                        // 自然推进 = 字身框高度(emPx) + 额外 DeltaY
                        centerY = curY;
                        double adv = emPx + ((i < dy.Count) ? dy[i] : (dy.Count > 0 ? dy[^1] : 0));
                        curY += vSign * adv;
                    }
                    chars[i] = content[i];
                    cxs[i] = (float)(centerX + ox);
                    cys[i] = (float)centerY;
                }
                DrawCharsVertical(canvas, chars, cxs, cys,
                    fillPaint, strokePaint, doFill, doStroke, charDir, vCenterOff, explicitIds);
            }
            else
            {
                bool rtl = readDir == 180;
                double step = justified ? width!.Value / (n - 1) : 0;
                if (justified)
                {
                    // 均布：首字锚点 X，末字锚点 X+Width，沿 X 轴等间距推进；
                    // 交叉轴（纵向）偏移按 DeltaY 累积生效，阅读方向推进量被 Width 覆盖。
                    var pts = new SKPoint[n];
                    for (int i = 0; i < n; i++)
                    {
                        double gx = x + (rtl ? -step * i : step * i);
                        double cumDy = 0;
                        for (int k = 0; k < i; k++)
                            if (dy.Count > 0)
                                cumDy += (k < dy.Count) ? dy[k] : dy[^1];
                        pts[i] = new SKPoint((float)gx, (float)(y + cumDy));
                    }
                    DrawChars(canvas, content, pts, fillPaint, strokePaint, doFill, doStroke, explicitIds);
                }
                else if (dx.Count == 0 && dy.Count == 0)
                {
                    // 显式 GID 时不能用 DrawText(string)（会按 Unicode 查表），改走 blob/path 逐字形。
                    if (explicitIds is not null)
                    {
                        using var fontN = FontOf(fillPaint);
                        var pts = new SKPoint[content.Length];
                        var widths = new float[content.Length];
                        var bounds = new SKRect[content.Length];
                        fontN.GetGlyphWidths(explicitIds.AsSpan(), widths.AsSpan(), bounds.AsSpan());
                        float sx = fillPaint.TextScaleX;
                        float cur = (float)x;
                        for (int i = 0; i < pts.Length; i++)
                        {
                            pts[i] = new SKPoint(cur, (float)y);
                            cur += widths[i] * sx;
                        }
                        if (PreferTextAsPath)
                            DrawCharsAsPath(canvas, content, pts, fillPaint, strokePaint, doFill, doStroke, explicitIds);
                        else
                            DrawChars(canvas, content, pts, fillPaint, strokePaint, doFill, doStroke, explicitIds);
                    }
                    else if (PreferTextAsPath && !UsePerCharText)
                        DrawSegmentAsPath(canvas, content, (float)x, (float)y, fillPaint, strokePaint, doFill, doStroke);
                    else
                        DrawTextSegment(canvas, content, (float)x, (float)y, fillPaint, strokePaint, doFill, doStroke);
                }
                else if (dx.Count == 0)
                {
                    // DeltaX 缺省但 DeltaY 存在：字形沿 Y 轴逐字推进（竖排堆叠）。
                    // 常见于发票的「购买方」「密码区」「销售方」「备注」等竖排标签：
                    // 它们不写 ReadDirection（缺省 0），只用 DeltaY 表达纵向步进，
                    // TextCode 的 (X,Y) 为首字字形锚点。此处必须逐字定位，
                    // 否则整串会被横向一次性绘制（文字溢出边框，对齐 Java HtmlMaker 的
                    // isVerticalDirection 判据：DeltaY 存在且 DeltaX 缺省）。
                    var vpts = new SKPoint[n];
                    double curX = x, curY = y;
                    for (int i = 0; i < n; i++)
                    {
                        vpts[i] = new SKPoint((float)curX, (float)curY);
                        if (i < n - 1)
                            curY += (i < dy.Count) ? dy[i] : dy[^1];
                    }
                    DrawChars(canvas, content, vpts, fillPaint, strokePaint, doFill, doStroke, explicitIds);
                }
                    else
                    {
                        var pts = new SKPoint[n];
                        double curX = x, curY = y;
                        for (int i = 0; i < n; i++)
                        {
                            pts[i] = new SKPoint((float)curX, (float)curY);
                            double adv = (i < dx.Count) ? dx[i] : dx[^1];
                            curX += (rtl ? -adv : adv);
                            if (dy.Count > 0)
                                curY += (i < dy.Count) ? dy[i] : dy[^1];
                        }
                        DrawChars(canvas, content, pts, fillPaint, strokePaint, doFill, doStroke, explicitIds);
                    }
            }
        }
    }

    /// <summary>
    /// 竖排模式下绘制单个字形：平移到字身框中心后按 CharDirection 旋转，使字形绕中心旋转并竖直居中于 em 框。
    /// </summary>
    private static void DrawVerticalGlyph(
        SKCanvas canvas, string ch, float cx, float cy,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke,
        int charDirDeg, float vCenterOff)
    {
        canvas.Save();
        canvas.Translate(cx, cy);
        if (charDirDeg != 0)
            canvas.RotateDegrees(charDirDeg);
        // 字形包围盒中心相对基线的偏移为 (Ascent+Descent)/2；将绘制基线置于 -vCenterOff 使其竖直居中于 em 框
        if (doStroke) canvas.DrawText(ch, 0, -vCenterOff, strokePaint);
        if (doFill) canvas.DrawText(ch, 0, -vCenterOff, fillPaint);
        canvas.Restore();
    }

    /// <summary>
    /// 绘制一段文本：对齐 Java AWTMaker.renderChar，先描边后填充。
    /// 仅 Fill 时只填充；仅 Stroke 时只轮廓；两者皆有则填充盖在描边之上。
    /// </summary>
    private static void DrawTextSegment(
        SKCanvas canvas, string s, float x, float y,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke)
    {
        if (doStroke) canvas.DrawText(s, x, y, strokePaint);
        if (doFill) canvas.DrawText(s, x, y, fillPaint);
    }

    // ── 文本批量绘制（SKTextBlob 合并）────────────────────────
    /// <summary>
    /// 逐字绘制回退开关（internal，供测试 A/B 对比与异常回退）。
    /// 默认 <c>false</c>：多点定位合并为一次 <see cref="SKTextBlob"/> 调用。
    /// <para>
    /// 背景：SKSvgCanvas 每次文本绘制调用有 ~13ms 固定序列化开销（逐字画法下
    /// SVG 导出被放大到每页数秒）。合并为 blob 后一次调用序列化整段，
    /// 实测 SVG 页面渲染从 9.3s 降至 ~30ms 量级，字形几何完全一致。
    /// </para>
    /// </summary>
    internal static bool UsePerCharText = false;

    /// <summary>按 <see cref="SKPaint"/> 的字体状态构造等价 <see cref="SKFont"/>。</summary>
    private static SKFont FontOf(SKPaint p) => new(p.Typeface, p.TextSize, p.TextScaleX, 0);

    /// <summary>
    /// 横排多点定位批量绘制：字形与位置逐字等价于循环调用
    /// <c>DrawText(ch, pts[i], paint)</c>（Left 对齐时 glyph 原点即定位点）。
    /// 先描边后填充，与 <see cref="DrawTextSegment"/> 顺序一致。
    /// </summary>
    private static void DrawChars(SKCanvas canvas, string text, SKPoint[] pts,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke,
        ushort[]? explicitIds = null)
    {
        if (text.Length == 0) return;
        // CGTransform 显式 GID：一次 blob 调用按给定字形索引绘制（各画布后端通用，
        // 包括 SKSvgCanvas——单次调用只序列化一次，无逐字 path 的固定开销）。
        if (explicitIds is not null)
        {
            using var fontE = FontOf(fillPaint);
            if (doStroke) DrawTextBlob(canvas, fontE, explicitIds, pts, strokePaint);
            if (doFill) DrawTextBlob(canvas, fontE, explicitIds, pts, fillPaint);
            return;
        }
        if (UsePerCharText)
        {
            for (int i = 0; i < text.Length; i++)
                DrawTextSegment(canvas, text[i].ToString(), pts[i].X, pts[i].Y, fillPaint, strokePaint, doFill, doStroke);
            return;
        }
        // SVG 画布：DrawText 每次调用有 ~6-15ms 固定序列化开销，逐字 path（缓存）便宜 ~150 倍
        if (PreferTextAsPath)
        {
            DrawCharsAsPath(canvas, text, pts, fillPaint, strokePaint, doFill, doStroke);
            return;
        }

        using var font = FontOf(fillPaint);
        var ids = explicitIds ?? new ushort[text.Length];
        if (explicitIds is null) font.GetGlyphs(text, ids);
        if (doStroke) DrawTextBlob(canvas, font, ids, pts, strokePaint);
        if (doFill) DrawTextBlob(canvas, font, ids, pts, fillPaint);
    }

    /// <summary>
    /// 构造每个字符的实际 GID：命中 CGTransform 显式映射处用映射 GID，其余用字体 cmap（Unicode）。
    /// 返回 null 表示整段无显式映射（调用方走原路径，字节不变）。
    /// </summary>
    private static ushort[]? BuildExplicitGlyphIds(GlyphTransformMap map, string content, int globalOffset, SKFont font)
    {
        var ids = new ushort[content.Length];
        bool mapped = false;
        int i = 0;
        while (i < content.Length)
        {
            if (map.TryGet(globalOffset + i, out var gids, out var cc)
                && gids.Length == cc && i + cc <= content.Length)
            {
                for (int k = 0; k < cc; k++) ids[i + k] = gids[k];
                i += cc;
                mapped = true;
            }
            else
            {
                var one = new ushort[1];
                font.GetGlyphs(content[i].ToString(), one);
                ids[i] = one[0];
                i++;
            }
        }
        return mapped ? ids : null;
    }

    /// <summary>
    /// SVG 输出专用：把多点定位文本逐字形绘制为缓存的字形轮廓路径。
    /// 字形几何与 DrawText(blob) 完全同源（同一 typeface outline），
    /// HScale（paint.TextScaleX）以画布 X 缩放表达，视觉等价。
    /// </summary>
    private static void DrawCharsAsPath(SKCanvas canvas, string text, SKPoint[] pts,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke, ushort[]? explicitIds = null)
    {
        using var font = FontOf(fillPaint);
        var ids = explicitIds ?? new ushort[text.Length];
        if (explicitIds is null) font.GetGlyphs(text, ids);
        float sx = fillPaint.TextScaleX;
        bool scaleX = Math.Abs(sx - 1f) > 0.001f;
        bool glyphReuse = canvas is ManagedSkia.SKSvgCanvas && !doStroke;
        string glyphPrefix = string.Concat("P|", font.Typeface.FamilyName, "|",
            font.Typeface.FontId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "|", fillPaint.TextSize.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "|");
        for (int i = 0; i < ids.Length; i++)
        {
            var glyphPath = GetGlyphPathCached(font, ids[i]);
            canvas.Save();
            canvas.Translate(pts[i].X, pts[i].Y);
            if (scaleX) canvas.Scale(sx, 1f);
            if (doStroke) { canvas.SetGlyphShapeKey(null); canvas.DrawPath(glyphPath, strokePaint); }
            if (doFill)
            {
                if (glyphReuse)
                    canvas.SetGlyphShapeKey(string.Concat(glyphPrefix,
                        ids[i].ToString(System.Globalization.CultureInfo.InvariantCulture)));
                canvas.DrawPath(glyphPath, fillPaint);
            }
            canvas.Restore();
        }
        if (glyphReuse) canvas.SetGlyphShapeKey(null);
    }

    /// <summary>
    /// SVG 输出专用：把整段无逐字偏移文本转为逐字形路径绘制。
    /// 字形推进与 canvas.DrawText(string) 一致（基线原点起、按字形宽度累计），
    /// HScale 按 paint.TextScaleX 同比缩放（实测 paint.MeasureText = Σwidths × ScaleX）。
    /// </summary>
    private static void DrawSegmentAsPath(SKCanvas canvas, string s, float x, float y,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke)
    {
        using var font = new SKFont(fillPaint.Typeface, fillPaint.TextSize);
        var ids = new ushort[s.Length];
        font.GetGlyphs(s, ids);
        var widths = new float[s.Length];
        var bounds = new SKRect[s.Length];
        font.GetGlyphWidths(ids.AsSpan(), widths.AsSpan(), bounds.AsSpan());

        float sx = fillPaint.TextScaleX;
        var pts = new SKPoint[s.Length];
        float cur = x;
        for (int i = 0; i < s.Length; i++)
        {
            pts[i] = new SKPoint(cur, y);
            cur += widths[i] * sx;
        }
        DrawCharsAsPath(canvas, s, pts, fillPaint, strokePaint, doFill, doStroke);
    }

    private static void DrawTextBlob(SKCanvas canvas, SKFont font, ushort[] ids, SKPoint[] pts, SKPaint paint)
    {
        using var builder = new SKTextBlobBuilder();
        var run = builder.AllocatePositionedRun(font, ids.Length);
        run.SetGlyphs(ids);
        run.SetPositions(pts);
        using var blob = builder.Build();
        canvas.DrawText(blob, 0, 0, paint);
    }

    /// <summary>
    /// 竖排批量绘制：每个字形等价于
    /// <c>Save → Translate(cx,cy) → RotateDegrees(charDir) → DrawText(ch, -w/2, -vCenterOff, paint) → Restore</c>
    /// （Center 对齐补偿 -w/2，vCenterOff 为 em 框竖直居中偏移），
    /// 用 rotation-scale run 一次调用完成。
    /// </summary>
    private static void DrawCharsVertical(SKCanvas canvas, char[] chars, float[] cxs, float[] cys,
        SKPaint fillPaint, SKPaint strokePaint, bool doFill, bool doStroke,
        int charDirDeg, float vCenterOff, ushort[]? explicitIds = null)
    {
        int n = chars.Length;
        if (n == 0) return;
        // SKRotationScaleMatrix.CreateDegrees(scale, degrees, tx, ty, anchorX, anchorY) 只有单一缩放，
        // 无法表达 HScale 的 X/Y 各向异性（极罕见）——该场景回退逐字绘制保证正确
        if (UsePerCharText || Math.Abs(fillPaint.TextScaleX - 1.0) > 0.001)
        {
            for (int i = 0; i < n; i++)
                DrawVerticalGlyph(canvas, chars[i].ToString(), cxs[i], cys[i],
                    fillPaint, strokePaint, doFill, doStroke, charDirDeg, vCenterOff);
            return;
        }

        using var font = FontOf(fillPaint);
        var ids = explicitIds ?? new ushort[n];
        if (explicitIds is null)
            font.GetGlyphs(new string(chars), ids);

        double rad = charDirDeg * Math.PI / 180.0;
        float cos = (float)Math.Cos(rad), sin = (float)Math.Sin(rad);

        var mats = new SKRotationScaleMatrix[n];
        for (int i = 0; i < n; i++)
        {
            // Center 对齐补偿：glyph 原点在旋转局部系中的 (−w/2, −vCenterOff)
            float w = fillPaint.MeasureText(chars[i].ToString());
            float ox = -w / 2, oy = -vCenterOff;
            // 旋转局部偏移到世界坐标：Rot(deg)·(ox, oy)
            float gx = ox * cos - oy * sin;
            float gy = ox * sin + oy * cos;
            mats[i] = SKRotationScaleMatrix.CreateDegrees(1f, charDirDeg, cxs[i] + gx, cys[i] + gy, 0, 0);
        }

        if (doStroke) DrawRotatedBlob(canvas, font, ids, mats, strokePaint);
        if (doFill) DrawRotatedBlob(canvas, font, ids, mats, fillPaint);
    }

    private static void DrawRotatedBlob(SKCanvas canvas, SKFont font, ushort[] ids, SKRotationScaleMatrix[] mats, SKPaint paint)
    {
        using var builder = new SKTextBlobBuilder();
        builder.AddRotationScaleRun(ids, font, mats);
        using var blob = builder.Build();
        canvas.DrawText(blob, 0, 0, paint);
    }

    private static void DrawPath(SKCanvas canvas, CTPath path, ResourceManage resMgt, ConverterOptions opts,
        double effAlpha = 1.0, CT_DrawParam? dp = null)
    {
        using var skPath = OfdPathParser.Parse(path.AbbreviatedData);
        if (skPath.IsEmpty) return;

        // 样式级联：图元自有值优先，未设置时回退 DrawParam 继承链（GB/T 33190 §8.1.2）
        float lineWidth = (float)(path.RawLineWidth ?? dp?.RawLineWidth ?? 0.353);
        string? cap = path.Cap ?? dp?.RawCap?.ToString();
        string? join = path.Join ?? dp?.RawJoin?.ToString();
        var strokeColor = path.StrokeColor ?? dp?.StrokeColor;
        var fillColor = path.FillColor ?? dp?.FillColor;

        // 描边
        if (path.Stroke)
        {
            var strokePattern = strokeColor?.GetPattern();
            if (strokePattern is not null)
            {
                // 图案描边：先把描边轮廓解析为填充路径（含线宽/线帽/虚线），再铺底纹
                using var outlinePaint = new SKPaint
                {
                    IsAntialias = opts.AntiAlias,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = lineWidth,
                    StrokeCap = MapCap(cap),
                    StrokeJoin = MapJoin(join),
                };
                if (path.Dash is { Count: >= 2 } dash)
                {
                    var intervals = dash.ToDoubleArray().Select(x => (float)x).ToArray();
                    outlinePaint.PathEffect = SKPathEffect.CreateDash(intervals, (float)(path.DashOffset ?? 0d));
                }
                using var outline = new SKPath();
                if (outlinePaint.GetFillPath(skPath, outline) && !outline.IsEmpty)
                    DrawPatternFill(canvas, outline, strokePattern, resMgt, effAlpha);
            }
            else
            {
                using var stroke = new SKPaint
                {
                    IsAntialias = opts.AntiAlias,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = lineWidth,
                    StrokeCap = MapCap(cap),
                    StrokeJoin = MapJoin(join),
                };
                // 渐变描边：优先挂接着色器；纯色走常规路径
                var strokeShader = OfdColorUtil.TryCreateShader(strokeColor, resMgt, path.Boundary);
                if (strokeShader is not null)
                {
                    stroke.Shader = strokeShader;
                    stroke.Color = ApplyAlpha(SKColors.White, effAlpha); // 着色器自带颜色，此处仅控整体透明度
                }
                else
                {
                    stroke.Color = ApplyAlpha(OfdColorUtil.ToSKColor(strokeColor, SKColors.Black, resMgt), effAlpha);
                }
                if (path.Dash is { Count: >= 2 } dash)
                {
                    var intervals = dash.ToDoubleArray().Select(x => (float)x).ToArray();
                    // DashPattern 仅含「线长 空白」序列；偏移量在规范/Java 中单独存 DashOffset 属性
                    stroke.PathEffect = SKPathEffect.CreateDash(intervals, (float)(path.DashOffset ?? 0d));
                }
                canvas.DrawPath(skPath, stroke);
            }
        }

        // 填充
        if (path.Fill)
        {
            skPath.FillType = path.Rule == "EvenOdd"
                ? SKPathFillType.EvenOdd
                : SKPathFillType.Winding;

            // 高洛德渐变（自由 GouraudShd / 网格 LaGouraudShd）：顶点色插值渲染，优先于纯色/其它簇
            CT_GouraudShd? gshd = fillColor?.GetGouraudShd();
            CT_GouraudShd? lgshd = fillColor?.GetLaGouraudShd();
            if (gshd is not null || lgshd is not null)
            {
                DrawGouraudShdFill(canvas, skPath, lgshd ?? gshd!, resMgt, opts, effAlpha, path.Boundary);
            }
            else if (fillColor?.GetPattern() is { } fillPattern)
            {
                // 图案填充：裁剪到路径后平铺底纹单元
                DrawPatternFill(canvas, skPath, fillPattern, resMgt, effAlpha);
            }
            else
            {
                using var fp = new SKPaint
                {
                    IsAntialias = opts.AntiAlias,
                    Style = SKPaintStyle.Fill,
                };
                var fillShader = OfdColorUtil.TryCreateShader(fillColor, resMgt, path.Boundary);
                if (fillShader is not null)
                {
                    fp.Shader = fillShader;
                    fp.Color = ApplyAlpha(SKColors.White, effAlpha); // 着色器自带颜色，此处仅控整体透明度
                    canvas.DrawPath(skPath, fp);
                }
                else
                {
                    var fill = OfdColorUtil.ToSKColorOrNull(fillColor, resMgt);
                    if (fill.HasValue)
                    {
                        fp.Color = ApplyAlpha(fill.Value, effAlpha);
                        canvas.DrawPath(skPath, fp);
                    }
                }
            }
        }
    }

    // ── 高洛德渐变（GouraudShd / LaGouraudShd）────────────────

    /// <summary>
    /// 以高洛德渐变填充 <paramref name="clipPath"/>（顶点色线性插值）。
    /// <para>
    /// 对齐 GB/T 33190 §8.3.4.4 / §8.3.4.5 与 ISO 32000-1 type-4/5：
    /// <list type="bullet">
    /// <item>自由高洛德 GouraudShd：顶点流按 EdgeFlag 三角化——flag=0 该点与后续两点成新三角形；
    /// flag=1 与当前三角形 (va,vb,vc) 的 vbc 边成 (vb,vc,vd)；flag=2 与 vac 边成 (va,vc,vd)。</item>
    /// <item>网格高洛德 LaGouraudShd：顶点按行排列（每行 VerticesPerRow），相邻两行两列四边形
    /// 拆两个三角形 (p00,p01,p11)+(p00,p11,p10)。</item>
    /// </list>
    /// Extend=1 时以 BackColor 铺满网格外区域。顶点色经 Skia 自动插值（像素级平滑过渡）。
    /// 注：Java ofdrw-converter 未实现高洛德渲染，此为 NetOfd 按规范语义的增值实现。</para>
    /// </summary>
    private static void DrawGouraudShdFill(SKCanvas canvas, SKPath clipPath, CT_GouraudShd shd,
        ResourceManage resMgt, ConverterOptions opts, double effAlpha, STBox? boundary = null)
    {
        var points = shd.GetPoints();
        if (points.Count < 3) return;

        // 顶点坐标按 OFD 规范属于图元局部坐标系；渲染矩阵含 Translate(Boundary)，
        // 故需减去 Boundary 偏移，与相对化后的路径一致（否则渐变被 Boundary 重复平移）。
        double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;

        void Emit(List<SKPoint> ps, List<SKColor> cs,
            NetOfd.Core.PageDescription.Color.Point a,
            NetOfd.Core.PageDescription.Color.Point b,
            NetOfd.Core.PageDescription.Color.Point c)
        {
            var pa = new SKPoint((float)((a.X ?? 0) - ox), (float)((a.Y ?? 0) - oy));
            var pb = new SKPoint((float)((b.X ?? 0) - ox), (float)((b.Y ?? 0) - oy));
            var pc = new SKPoint((float)((c.X ?? 0) - ox), (float)((c.Y ?? 0) - oy));

            // P0-3 续：Gouraud 顶点色原本先转 RGB 再由 Skia 在 RGB 空间插值。
            // 若三顶点均为无 ICC 的 CMYK，则在 CMYK 源空间对三角形做重心细分，
            // 子顶点色先 CMYK 插值再转 RGB，使 Skia 仅在很小的子三角形内做 RGB 插值，
            // 从而逼近源空间插值曲线。非 CMYK 三角形保持原有单三角形行为（零开销）。
            if (OfdColorUtil.TryGetCmykComponents(a.Color, resMgt, out var ca) &&
                OfdColorUtil.TryGetCmykComponents(b.Color, resMgt, out var cb) &&
                OfdColorUtil.TryGetCmykComponents(c.Color, resMgt, out var cc))
            {
                // 细分级别：按三顶点 CMYK 最大分量差自适应，上限 16（避免顶点数爆炸）
                double maxDiff = 0;
                for (int ch = 0; ch < 4; ch++)
                    maxDiff = Math.Max(maxDiff,
                        Math.Max(Math.Abs(ca[ch] - cb[ch]), Math.Abs(cb[ch] - cc[ch])));
                int n = Math.Clamp((int)Math.Ceiling(maxDiff * 16), 1, 16);

                // 重心坐标网格：P(i,j) = pa*(1-u-v) + pb*u + pc*v
                var grid = new SKPoint[n + 1, n + 1];
                var cgrid = new SKColor[n + 1, n + 1];
                for (int i = 0; i <= n; i++)
                    for (int j = 0; j <= n - i; j++)
                    {
                        double u = (double)i / n, v = (double)j / n;
                        grid[i, j] = new SKPoint(
                            pa.X * (float)(1 - u - v) + pb.X * (float)u + pc.X * (float)v,
                            pa.Y * (float)(1 - u - v) + pb.Y * (float)u + pc.Y * (float)v);
                        var comp = new double[4];
                        for (int ch = 0; ch < 4; ch++)
                            comp[ch] = ca[ch] * (1 - u - v) + cb[ch] * u + cc[ch] * v;
                        int[] rgb;
                        if (OfdColorUtil.TryIccCmykToRgb(a.Color, resMgt, comp[0], comp[1], comp[2], comp[3], out var iccRgb))
                            rgb = iccRgb;
                        else
                            rgb = ColorConvert.CmykToRgb(
                                (int)Math.Round(comp[0] * 255), (int)Math.Round(comp[1] * 255),
                                (int)Math.Round(comp[2] * 255), (int)Math.Round(comp[3] * 255));
                        cgrid[i, j] = ApplyAlpha(
                            new SKColor((byte)rgb[0], (byte)rgb[1], (byte)rgb[2], 255), effAlpha);
                    }
                void Tri(int i1, int j1, int i2, int j2, int i3, int j3)
                {
                    ps.Add(grid[i1, j1]); cs.Add(cgrid[i1, j1]);
                    ps.Add(grid[i2, j2]); cs.Add(cgrid[i2, j2]);
                    ps.Add(grid[i3, j3]); cs.Add(cgrid[i3, j3]);
                }
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n - i; j++)
                    {
                        Tri(i, j, i + 1, j, i, j + 1);
                        if (j < n - i - 1) Tri(i + 1, j, i + 1, j + 1, i, j + 1);
                    }
                return;
            }

            ps.Add(pa); ps.Add(pb); ps.Add(pc);
            cs.Add(ApplyAlpha(OfdColorUtil.ToSKColor(a.Color, SKColors.Black, resMgt), effAlpha));
            cs.Add(ApplyAlpha(OfdColorUtil.ToSKColor(b.Color, SKColors.Black, resMgt), effAlpha));
            cs.Add(ApplyAlpha(OfdColorUtil.ToSKColor(c.Color, SKColors.Black, resMgt), effAlpha));
        }

        var pos = new List<SKPoint>(points.Count);
        var colors = new List<SKColor>(points.Count);

        if (shd is CT_LaGouraudShd lat && lat.VerticesPerRow is int vpr && vpr >= 2)
        {
            // ── 网格高洛德：行切分 + 四边形 → 双三角 ──
            var rows = new List<NetOfd.Core.PageDescription.Color.Point[]>();
            for (int i = 0; i < points.Count; i += vpr)
                rows.Add(points.Skip(i).Take(vpr).ToArray());
            for (int r = 0; r + 1 < rows.Count; r++)
            {
                var top = rows[r];
                var bot = rows[r + 1];
                int cols = Math.Min(top.Length, bot.Length) - 1;
                for (int c = 0; c < cols; c++)
                {
                    var p00 = top[c];
                    var p01 = top[c + 1];
                    var p10 = bot[c];
                    var p11 = bot[c + 1];
                    Emit(pos, colors, p00, p01, p11);
                    Emit(pos, colors, p00, p11, p10);
                }
            }
        }
        else
        {
            // ── 自由高洛德：EdgeFlag 状态机三角化 ──
            var a = points[0];
            var b = points[1];
            var c = points[2];
            Emit(pos, colors, a, b, c);
            int i = 3;
            while (i < points.Count)
            {
                var d = points[i++];
                var flag = d.EdgeFlag ?? EdgeFlag.Flag0;
                if (flag == EdgeFlag.Flag0)
                {
                    // d 开始一个不与之前相连的新三角形：需要后续两点补全
                    if (i + 1 >= points.Count) break;
                    var e = points[i];
                    var g = points[i + 1];
                    i += 2;
                    Emit(pos, colors, d, e, g);
                    a = d; b = e; c = g;
                }
                else if (flag == EdgeFlag.Flag1)
                {
                    // 与当前三角形的 vbc 边构成新三角形 (vb, vc, vd)
                    Emit(pos, colors, b, c, d);
                    a = b; b = c; c = d;
                }
                else // Flag2
                {
                    // 与当前三角形的 vac 边构成新三角形 (va, vc, vd)
                    Emit(pos, colors, a, c, d);
                    b = c; c = d;
                }
            }
        }

        if (pos.Count == 0) return;

        canvas.Save();
        try
        {
            canvas.ClipPath(clipPath, SKClipOperation.Intersect, opts.AntiAlias);

            // Extend=1：网格外以 BackColor 铺底
            if (shd.Extend == true && shd.BackColor is not null)
            {
                using var bp = new SKPaint
                {
                    IsAntialias = opts.AntiAlias,
                    Style = SKPaintStyle.Fill,
                    Color = ApplyAlpha(OfdColorUtil.ToSKColor(shd.BackColor, SKColors.Transparent, resMgt), effAlpha),
                };
                canvas.DrawPath(clipPath, bp);
            }

            using var paint = new SKPaint
            {
                IsAntialias = opts.AntiAlias,
                Style = SKPaintStyle.Fill,
                Color = SKColors.White, // 顶点色已烘焙 effAlpha；此处保持不透明避免二次调制
            };
            canvas.DrawVertices(SKVertexMode.Triangles, pos.ToArray(), colors.ToArray(), paint);
        }
        finally
        {
            canvas.Restore();
        }
    }

    // ── 图案底纹（Pattern）──────────────────────────────────

    /// <summary>
    /// 以 <paramref name="pattern"/> 为底纹平铺填充 <paramref name="clipPath"/>。
    /// <para>
    /// 对齐 GB/T 33190 §8.3.3：单元按 XStep/YStep 排列（默认间距 = 单元宽/高），
    /// ReflectMethod 决定相邻单元镜像方式（Normal/Column/Row/RowAndColumn），
    /// RelativeTo 决定排列原点（Page=页面原点 / Object=对象包围盒左上），
    /// CTM 先排列后整体变换（当前支持平移/缩放类 CTM，旋转/错切以忽略近似）。
    /// 注：Java ofdrw-converter 的 ItextMaker.parsePattern 整段被注释（未实现），此为 NetOfd 增值实现。</para>
    /// </summary>
    private static void DrawPatternFill(SKCanvas canvas, SKPath clipPath, CT_Pattern pattern,
        ResourceManage resMgt, double effAlpha)
    {
        var cell = pattern.GetCellContent();
        var img = cell?.GetImage();
        if (img?.ResourceID is null) return;
        var multimedia = resMgt.GetMultiMedia(img.ResourceID.Value);
        if (multimedia is null) return;
        byte[]? bytes;
        try { bytes = resMgt.GetImageData(multimedia); }
        catch { return; }
        if (bytes is null || bytes.Length == 0) return;

        SKBitmap? bmp;
        try { bmp = SKBitmap.Decode(bytes); }
        catch { return; }
        if (bmp is null || bmp.Width == 0 || bmp.Height == 0) return;

        double cellW = Math.Max(pattern.Width, 1e-6);
        double cellH = Math.Max(pattern.Height, 1e-6);
        double stepX = pattern.XStep;   // getter 已做「< 单元尺寸则回退单元尺寸」
        double stepY = pattern.YStep;
        if (stepX < cellW) stepX = cellW;
        if (stepY < cellH) stepY = cellH;

        // CTM：先排列后整体变换 —— 平移并入原点、缩放并入步进/单元尺寸
        double ox = 0, oy = 0, sx = 1, sy = 1;
        if (pattern.CTM is { Count: >= 6 } ctm)
        {
            // CTM 按 [a b c d e f]：x' = a·x + c·y + e；y' = b·x + d·y + f
            // 支持无旋转/错切（b≈0 且 c≈0）的缩放+平移；其余情形忽略以保布局稳定
            double a = ctm[0], b = ctm[1], c = ctm[2], d = ctm[3], e = ctm[4], f = ctm[5];
            if (Math.Abs(b) < 1e-9 && Math.Abs(c) < 1e-9)
            {
                sx = Math.Abs(a) < 1e-9 ? 1 : a;
                sy = Math.Abs(d) < 1e-9 ? 1 : d;
                ox = e;
                oy = f;
            }
        }

        var bounds = clipPath.Bounds;
        double originX = pattern.RelativeTo == NetOfd.Core.PageDescription.Color.RelativeTo.Page ? 0 : bounds.Left * sx;
        double originY = pattern.RelativeTo == NetOfd.Core.PageDescription.Color.RelativeTo.Page ? 0 : bounds.Top * sy;
        originX += ox;
        originY += oy;

        double effW = cellW * sx, effH = cellH * sy;
        double effStepX = stepX * sx, effStepY = stepY * sy;
        if (effStepX < 1e-9 || effStepY < 1e-9) return;

        bool flipColumn = pattern.ReflectMethod is NetOfd.Core.PageDescription.Color.ReflectMethod.Column or NetOfd.Core.PageDescription.Color.ReflectMethod.RowAndColumn;
        bool flipRow = pattern.ReflectMethod is NetOfd.Core.PageDescription.Color.ReflectMethod.Row or NetOfd.Core.PageDescription.Color.ReflectMethod.RowAndColumn;

        // 覆盖裁剪包围盒（外扩一圈保证边缘完整）的网格范围
        long i0 = (long)Math.Floor((bounds.Left - originX) / effStepX) - 1;
        long i1 = (long)Math.Ceiling((bounds.Right - originX) / effStepX) + 1;
        long j0 = (long)Math.Floor((bounds.Top - originY) / effStepY) - 1;
        long j1 = (long)Math.Ceiling((bounds.Bottom - originY) / effStepY) + 1;

        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = ApplyAlpha(SKColors.White, effAlpha),
        };

        canvas.Save();
        canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);
        for (long j = j0; j <= j1; j++)
        {
            double cy = originY + j * effStepY;
            bool flipY = flipRow && ((j & 1) != 0);
            for (long i = i0; i <= i1; i++)
            {
                double cx = originX + i * effStepX;
                bool flipX = flipColumn && ((i & 1) != 0);
                if (!flipX && !flipY)
                {
                    canvas.DrawBitmap(bmp, new SKRect((float)cx, (float)cy, (float)(cx + effW), (float)(cy + effH)), paint);
                }
                else
                {
                    canvas.Save();
                    canvas.Translate((float)(cx + (flipX ? effW : 0)), (float)(cy + (flipY ? effH : 0)));
                    canvas.Scale(flipX ? -1f : 1f, flipY ? -1f : 1f);
                    canvas.DrawBitmap(bmp, new SKRect(0, 0, (float)effW, (float)effH), paint);
                    canvas.Restore();
                }
            }
        }
        canvas.Restore();
    }

    // ── 图像 ────────────────────────────────────────────────
    private static void DrawImage(SKCanvas canvas, CTImage image, ResourceManage resMgt, STBox? boundary, bool hasCtm, double effAlpha = 1.0)
    {
        if (image.ResourceID is null) return;
        var multimedia = resMgt.GetMultiMedia(image.ResourceID.Value);
        if (multimedia is null) return;

        // SVG 原始字节直通且无 ImageMask：只需图片宽高计算几何，
        // 直接解析文件头拿尺寸，跳过完整 JPEG/PNG 解码（大文档 66 张图片实测主要耗时点）。
        // 有 ImageMask 时必须走下方解码路径做二值抠图合成，保持像素等价。
        if (SvgImageRecords is { } svgRecords && image.ImageMask is null)
        {
            byte[]? rawSvg;
            try { rawSvg = resMgt.GetImageData(multimedia); }
            catch { rawSvg = null; }
            if (rawSvg is not null && rawSvg.Length > 0 &&
                NetOfd.Core.Imaging.ManagedImageUtil.TryGetSize(rawSvg, out int pw, out int ph))
            {
                using var svgPlaceholder = new SKBitmap(pw, ph);
                svgPlaceholder.Erase(SKColors.Transparent);
                svgRecords.Add((NormalizeSvgImageFormat(multimedia.Format, rawSvg), rawSvg));
                DrawSvgPlaceholder(canvas, svgPlaceholder, boundary, hasCtm, effAlpha);
                return;
            }
        }

        // 解码缓存：同一图片资源（模板背景 / 印章等）在多页重复引用时避免重复读盘+解码。
        var perDocCache = GetImageDecodeCache(resMgt);
        long rid = image.ResourceID.Value;
        long maskId = image.ImageMask?.Value ?? 0;
        // P1-MEM / P0-底纹：按图片在设备上的实际像素尺寸做 DCT 域缩放解码。
        // 大尺寸底纹（如 2388×3478 / 3508×2408）整幅解码需 100MB+ 瞬态（分量 double 样本 + RGBA），
        // 缩小绘制到页面后大部分像素被丢弃；按目标尺寸在 DCT 域 2/4/8 倍缩放解码，
        // 内存与解码耗时同步下降，块内盒式均值不亚于 mipmap 降采样。
        // 有 ImageMask 时不缩放（蒙版尺寸必须与主图一致才能做二值抠图合成）。
        var (targetW, targetH) = GetImageDeviceSize(canvas, boundary, hasCtm);
        bool allowScaled = image.ImageMask is null && targetW > 0 && targetH > 0;
        var bmp = perDocCache.GetOrAdd((rid, maskId, targetW, targetH), _ =>
        {
            byte[]? raw;
            try { raw = resMgt.GetImageData(multimedia); }
            catch { return null; }
            if (raw is null || raw.Length == 0) return null;
            SKBitmap? decoded;
            try
            {
                // 非 JPEG 或无有效目标尺寸时走全尺寸解码（行为不变）
                decoded = allowScaled && ManagedJpegDecoder.IsJpeg(raw)
                    ? SKBitmap.Decode(raw, targetW, targetH)
                    : SKBitmap.Decode(raw); // 畸形图会抛异常或返回 null，缓存空值避免反复重试
            }
            catch { return null; }
            if (decoded is null || decoded.Width == 0 || decoded.Height == 0) return decoded;

            // J2：ImageMask 合成（对齐 Java ResourceManage.getImage + ImageUtils.renderMask）。
            // Java 语义为二值抠图：尺寸不一致返回原图；尺寸一致时蒙版灰度 (r+g+b)/3 > 244 的像素置透明，
            // 其余保留原图像素。PDF 路径（P1-P6）用的是灰度软蒙版 /SMask，二者语义不同，此处按 Java/OFD 渲染路径对齐。
            if (image.ImageMask is null) return decoded;
            var maskMm = resMgt.GetMultiMedia(image.ImageMask.Value);
            if (maskMm is null) return decoded;
            byte[]? maskRaw;
            try { maskRaw = resMgt.GetImageData(maskMm); }
            catch { maskRaw = null; }
            if (maskRaw is null || maskRaw.Length == 0) return decoded;
            SKBitmap? maskBmp;
            try { maskBmp = SKBitmap.Decode(maskRaw); }
            catch { maskBmp = null; }
            if (maskBmp is null || maskBmp.Width != decoded.Width || maskBmp.Height != decoded.Height)
            {
                maskBmp?.Dispose();
                return decoded;
            }

            var result = new SKBitmap(decoded.Width, decoded.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            for (int x = 0; x < decoded.Width; x++)
                for (int y = 0; y < decoded.Height; y++)
                {
                    var m = maskBmp.GetPixel(x, y);
                    int gray = (m.Red + m.Green + m.Blue) / 3;
                    result.SetPixel(x, y, gray > 244 ? SKColors.Transparent : decoded.GetPixel(x, y));
                }
            maskBmp.Dispose();
            decoded.Dispose();
            return result;
        });
        if (bmp is null || bmp.Width == 0 || bmp.Height == 0) return;

        // SVG 直通：用同尺寸全透明位图占位（几何 defs/use 与真实位图完全一致），
        // 原始字节交给 OfdSvgMaker 在导出时替换 href，避免 Skia 的 PNG 重编码。
        SKBitmap? drawBmp = bmp;
        SKBitmap? placeholder = null;
        if (SvgImageRecords is { } records)
        {
            byte[]? raw;
            try { raw = resMgt.GetImageData(multimedia); }
            catch { raw = null; }
            if (raw is not null && raw.Length > 0)
            {
                // SKSvgCanvas 对每次 DrawBitmap 都生成独立 <image> defs（即使图片字节相同），
                // 因此这里也必须每次建一个占位位图并按顺序记录，保证 defs/use 数量一一对应。
                placeholder = new SKBitmap(bmp.Width, bmp.Height);
                placeholder.Erase(SKColors.Transparent);
                drawBmp = placeholder;
                records.Add((NormalizeSvgImageFormat(multimedia.Format, raw), raw));
            }
        }

        // 原实现每次绘制 new SKPaint 却从不 Dispose（native 资源泄漏）；
        // 局部 using 修复泄漏，不跨调用共享 native 对象，像素行为不变。
        using var alphaPaint = MakeAlphaPaint(effAlpha);
        try
        {
            DrawSvgPlaceholder(canvas, drawBmp, boundary, hasCtm, effAlpha, alphaPaint);
        }
        finally
        {
            placeholder?.Dispose();
        }
    }

    /// <summary>把图片占位位图按 Boundary/CTM 与 alpha 绘制到画布（位图路径与 SVG 直通共用）。</summary>
    private static void DrawSvgPlaceholder(SKCanvas canvas, SKBitmap drawBmp, STBox? boundary,
        bool hasCtm, double effAlpha, SKPaint? alphaPaint = null)
    {
        using var ownedPaint = alphaPaint is null ? MakeAlphaPaint(effAlpha) : null;
        var paint = alphaPaint ?? ownedPaint!;
        if (hasCtm)
        {
            // OFD 标准：图像数据先归一化到单位正方形 (0,0)-(1,1)，再由 CTM 映射到容器坐标系。
            // 当前画布矩阵已包含 CTM（Scale(PPM)·Translate(Boundary)·CTM），
            // 必须把归一化作为“最内层”变换：M = current · Scale(1/w, 1/h)。
            // 若用 canvas.Scale（等价于 Scale(1/w,1/h) · current）会把归一化放到 CTM 外层，
            // 图像位置/缩放全错。对齐 Java AWTMaker.writeImage 的 scale(1/w, 1/h) 处理。
            canvas.Save();
            var norm = SKMatrix.Concat(canvas.TotalMatrix,
                SKMatrix.CreateScale(1f / drawBmp.Width, 1f / drawBmp.Height));
            canvas.SetMatrix(norm);
            canvas.DrawBitmap(drawBmp, 0, 0, paint);
            canvas.Restore();
        }
        else
        {
            // 兜底：文件缺失 CTM（不合规）时按 Boundary 尺寸铺满，
            // 比 Java 直接画成 1×1 像素更符合预期。
            float w = boundary is not null ? (float)boundary.Width : drawBmp.Width;
            float h = boundary is not null ? (float)boundary.Height : drawBmp.Height;
            canvas.DrawBitmap(drawBmp, new SKRect(0, 0, w, h), paint);
        }
    }

    /// <summary>把 OFD 的 Format 属性归一化为 SVG data URI 的 MIME 类型。</summary>
    private static string NormalizeSvgImageFormat(string? format, byte[] raw)
    {
        // 魔数兜底（Format 缺失/不规范时仍产出可显示的 SVG）
        if (raw.Length >= 3 && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF) return "jpeg";
        if (raw.Length >= 8 && raw[0] == 0x89 && raw[1] == 0x50 && raw[2] == 0x4E && raw[3] == 0x47)
            return "png";
        if (raw.Length >= 6 && (raw[0] == 0x47 && raw[1] == 0x49 && raw[2] == 0x46)) return "gif";
        if (raw.Length >= 12 && raw[0] == 0x52 && raw[1] == 0x49 && raw[2] == 0x46 && raw[3] == 0x46)
            return raw[8] == 0x57 && raw[9] == 0x45 && raw[10] == 0x42 && raw[11] == 0x50 ? "webp" : "gif";
        var f = (format ?? "").Trim().ToLowerInvariant();
        return f switch
        {
            "jpg" or "jpeg" => "jpeg",
            "png" => "png",
            "gif" => "gif",
            "bmp" => "bmp",
            "webp" => "webp",
            _ => "png", // 未知格式仍用 PNG MIME；字节原样嵌入，多数查看器按魔数识别
        };
    }

    // ── 辅助 ────────────────────────────────────────────────
    private static SKMatrix ToSKMatrix(STArray ctm)
    {
        // OFD CTM 行主序: [a c e; b d f; 0 0 1]
        // SKMatrix 字段为: ScaleX, SkewX, TransX, SkewY, ScaleY, TransY, Persp0, Persp1, Persp2
        return new SKMatrix
        {
            ScaleX = (float)ctm[0],
            SkewX = (float)ctm[2],
            TransX = (float)ctm[4],
            SkewY = (float)ctm[1],
            ScaleY = (float)ctm[3],
            TransY = (float)ctm[5],
            Persp0 = 0,
            Persp1 = 0,
            Persp2 = 1,
        };
    }

    private static SKStrokeCap MapCap(string? cap) => cap?.ToLowerInvariant() switch
    {
        "round" => SKStrokeCap.Round,
        "square" => SKStrokeCap.Square,
        _ => SKStrokeCap.Butt,
    };

    private static SKStrokeJoin MapJoin(string? join) => join?.ToLowerInvariant() switch
    {
        "round" => SKStrokeJoin.Round,
        "bevel" => SKStrokeJoin.Bevel,
        _ => SKStrokeJoin.Miter,
    };

    /// <summary>将颜色的不透明度乘以有效透明度因子（0-1）。</summary>
    private static SKColor ApplyAlpha(SKColor c, double factor)
        => c.WithAlpha((byte)(c.Alpha * factor));

    /// <summary>生成带整体不透明度的绘制画笔（用于位图，White 作 tint 不改变像素色）。</summary>
    private static SKPaint MakeAlphaPaint(double factor)
        => new SKPaint { Color = SKColors.White.WithAlpha((byte)(255 * factor)) };
}
