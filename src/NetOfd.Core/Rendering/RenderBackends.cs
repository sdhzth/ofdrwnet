using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NetOfd.Core.Rendering;

/// <summary>光栅后端：消费只读 RasterPage，返回独立位图，不得静默切换其他后端。</summary>
public interface IRasterBackend : IRenderBackend
{
    RasterBitmap? Render(RasterPage page);
    /// <summary>可选的目标缓冲绘制：目标须原点为零、尺寸与页面像素一致且不共享数据。</summary>
    bool RenderInto(RasterPage page, RasterBitmap target);
}

/// <summary>可选的场景准备能力：固定尺寸/DPI/字体资源的重复绘制场景。</summary>
public interface IRasterSceneBackend : IRenderBackend
{
    IRasterScene Prepare(RasterPage page, RasterColorSpace colorSpace);
}

/// <summary>页面编译器：统一页面编译、文字提取与对象度量（三项须使用相同的字体/几何语义）。</summary>
public interface IPageCompilerBackend : IRenderBackend
{
    RasterPage CompilePage(object page, RasterCompileOptions options);
}

public sealed record RasterCompileOptions(double Dpi = 96, bool TextAsPath = false, RasterColorSpace? ColorSpace = null);

/// <summary>文字片段（对齐 Go PageText），供搜索/选区使用。</summary>
public sealed record PageTextItem(string Text, double X, double Y, double Width, double Height, int PageIndex = 0);
public sealed record PageText(IReadOnlyList<PageTextItem> Items);

/// <summary>轮廓（页面毫米坐标，闭合多边形顶点序列），对齐 Go ObjectContour。</summary>
public sealed record ObjectContour(IReadOnlyList<RasterPoint> Points);

/// <summary>对象度量（对齐 Go ObjectMeasurement），Bounds 单位为页面毫米；Contours 可选。</summary>
public sealed record ObjectMeasurement(
    double X, double Y, double Width, double Height,
    IReadOnlyList<ObjectContour>? Contours = null);

/// <summary>
/// 对象度量上下文（对齐 Go MeasureOptions），坐标以页面左上角为原点、单位为毫米。
/// <para>
/// Defaults 为继承样式（后端无关 object）；Parent 为父变换；BoundaryInCTM 指定边界是否参与父变换；
/// Clip 为页面坐标中的非空裁剪多边形，null 表示不裁剪；Contours 决定是否收集填充轮廓。
/// </para>
/// </summary>
public sealed record MeasureOptions(
    object? Defaults = null,
    RasterMatrix? Parent = null,
    bool BoundaryInCTM = false,
    IReadOnlyList<RasterPoint>? Clip = null,
    bool Contours = false)
{
    public static MeasureOptions Default { get; } = new();
}

/// <summary>图形级页面编译：除 RasterPage 外还提供文字提取与对象度量（三项须共用相同几何语义）。</summary>
public interface IGraphicPageCompilerBackend : IPageCompilerBackend
{
    PageText ExtractText(object page, RasterCompileOptions options);
    ObjectMeasurement? MeasureObject(object graphicUnit, RasterCompileOptions options);
    ObjectMeasurement? MeasureObject(object graphicUnit, RasterCompileOptions options, MeasureOptions measureOptions)
        => MeasureObject(graphicUnit, options);
}

/// <summary>SVG 资源写出模式：内联 data URI 或独立文件引用。</summary>
public enum SvgResourceMode { Inline, Separate }

/// <summary>
/// SVG 输出资源描述（对齐 Go SVGResources）：独立文件模式下返回需一并写出的附加资源。
/// </summary>
public sealed record SvgResources(IReadOnlyList<SvgResourceFile> Files)
{
    public static SvgResources Empty { get; } = new(Array.Empty<SvgResourceFile>());
}
public sealed record SvgResourceFile(string Name, byte[] Data);

/// <summary>
/// 后端无关的 SVG 渲染输入（Core 不依赖 Reader/SkiaSharp）。
/// Page/Resources 为 object，由具体后端做类型断言，与 <see cref="IPageCompilerBackend.CompilePage"/> 同风格。
/// </summary>
public sealed record SvgRenderSource(
    object Page, object Resources,
    double WidthMm, double HeightMm,
    double PixelsPerMillimeter = 15,
    bool ImagePassthrough = false,
    object? Annotations = null,
    IReadOnlyList<object>? Templates = null,
    object? Stamps = null,
    object? Context = null);

/// <summary>SVG 后端：把后端无关页面描述写为 SVG 文档。</summary>
public interface ISvgBackend : IRenderBackend
{
    SvgResources RenderSvg(SvgRenderSource source, TextWriter writer, SvgResourceMode mode);
}

/// <summary>字体资源键（后端无关）：族名 + 样式位（粗体 1 / 斜体 2）。</summary>
public sealed record FontKey(string Family, int Style = 0)
{
    public bool Bold => (Style & 1) != 0;
    public bool Italic => (Style & 2) != 0;
}

/// <summary>单个字形的轮廓（局部坐标单位与请求的 sizeMm 一致）与推进宽度。</summary>
public sealed record GlyphOutline(
    IReadOnlyList<RasterSegment> Segments,
    double Advance,
    ushort GlyphId = 0);

/// <summary>一段文本的字形序列（真实字形轮廓，供矢量后端输出）。</summary>
public sealed record GlyphRun(IReadOnlyList<GlyphOutline> Glyphs);

/// <summary>
/// 字体后端：把文本解析为真实字形轮廓与推进宽度（对齐 Go FontBackend）。
/// 返回 null 表示不支持该字体/文本，调用方回退到包围盒近似。
/// </summary>
public interface IFontBackend : IRenderBackend
{
    GlyphRun? Shape(FontKey key, string text, double sizeMm);
}

/// <summary>PDF 导出页描述（后端无关）。</summary>
public sealed record PdfPageSource(
    object Page, object Resources,
    double WidthMm, double HeightMm,
    object? Annotations = null,
    IReadOnlyList<object>? Templates = null,
    object? Stamps = null);

/// <summary>PDF 导出输入：页集合 + 输出选项 + 可选上下文（Reader）。</summary>
public sealed record PdfRenderSource(
    IReadOnlyList<PdfPageSource> Pages,
    object? Context = null,
    double PixelsPerMillimeter = 72.0 / 25.4,
    bool TextAsPath = true);

/// <summary>PDF 后端：把页集合写为完整 PDF 文档（对齐 Go PDFBackend.RenderPDF）。</summary>
public interface IPdfBackend : IRenderBackend
{
    void RenderPdf(PdfRenderSource source, Stream output, IProgress<int>? progress = null);
}

/// <summary>EPS 后端：把单页写为单页 EPS（对齐 Go EPSBackend.RenderEPS）。</summary>
public interface IEpsBackend : IRenderBackend
{
    void RenderEps(SvgRenderSource source, Stream output);
}

public sealed record BackendInfo(
    string Raster, string Compiler, string Scene,
    bool CanRenderInto, bool CanPrepareScene,
    string Svg = "", bool CanRenderSvg = false,
    string Pdf = "", bool CanRenderPdf = false,
    string Eps = "", bool CanRenderEps = false,
    string Fonts = "", bool CanShapeFonts = false);

/// <summary>后端组合；各能力彼此独立，未配置的能力不沿用默认实现。</summary>
public sealed record RenderBackends
{
    public IRasterBackend? Raster { get; init; }
    public IPageCompilerBackend? Compiler { get; init; }
    public IRasterSceneBackend? Scene { get; init; }
    /// <summary>SVG 后端；未配置时 SVG 导出显式失败，不隐式回退。</summary>
    public ISvgBackend? Svg { get; init; }
    /// <summary>PDF 后端；未配置时 PDF 后端导出显式失败。</summary>
    public IPdfBackend? Pdf { get; init; }
    /// <summary>EPS 后端；未配置时 EPS 导出显式失败。</summary>
    public IEpsBackend? Eps { get; init; }
    /// <summary>字体后端；未配置时文字编译回退包围盒近似（不隐式替代）。</summary>
    public IFontBackend? Fonts { get; init; }

    public RenderBackends(IRasterBackend? raster, IPageCompilerBackend? compiler, IRasterSceneBackend? scene)
        : this(raster, compiler, scene, null, null, null, null) { }

    public RenderBackends(IRasterBackend? raster, IPageCompilerBackend? compiler, IRasterSceneBackend? scene, ISvgBackend? svg)
        : this(raster, compiler, scene, svg, null, null, null) { }

    public RenderBackends(
        IRasterBackend? raster, IPageCompilerBackend? compiler, IRasterSceneBackend? scene,
        ISvgBackend? svg, IPdfBackend? pdf, IEpsBackend? eps)
        : this(raster, compiler, scene, svg, pdf, eps, null) { }

    public RenderBackends(
        IRasterBackend? raster, IPageCompilerBackend? compiler, IRasterSceneBackend? scene,
        ISvgBackend? svg, IPdfBackend? pdf, IEpsBackend? eps, IFontBackend? fonts)
    {
        Raster = raster; Compiler = compiler; Scene = scene;
        Svg = svg; Pdf = pdf; Eps = eps; Fonts = fonts;
    }

    public BackendInfo Info() => new(
        Raster?.Name ?? "", Compiler?.Name ?? "", Scene?.Name ?? "",
        Raster is not null, Scene is not null,
        Svg?.Name ?? "", Svg is not null,
        Pdf?.Name ?? "", Pdf is not null,
        Eps?.Name ?? "", Eps is not null,
        Fonts?.Name ?? "", Fonts is not null);
}

/// <summary>
/// 后端注册表（对齐 Go <c>RegisterRenderBackend / NewRenderBackends / RenderBackendInfos</c>）。
/// 工厂每次返回独立实例；重复标识不覆盖；未知标识抛 <see cref="KeyNotFoundException"/>。
/// </summary>
public static class RenderBackendRegistry
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Func<RenderBackends>> Factories =
        new(StringComparer.Ordinal);

    public static void Register(string name, Func<RenderBackends> factory)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("后端名称不能为空", nameof(name));
        ArgumentNullException.ThrowIfNull(factory);
        lock (Sync)
        {
            if (Factories.ContainsKey(name))
                throw new InvalidOperationException($"渲染后端 {name} 已注册，不能重复覆盖");
            Factories.Add(name, factory);
        }
    }

    public static bool TryRegister(string name, Func<RenderBackends> factory)
    {
        try { Register(name, factory); return true; }
        catch (InvalidOperationException) { return false; }
    }

    public static RenderBackends Create(string name)
    {
        lock (Sync)
        {
            if (!Factories.TryGetValue(name, out var factory))
                throw new KeyNotFoundException($"未知渲染后端 {name}");
            return factory();
        }
    }

    public static bool TryCreate(string name, out RenderBackends? backends)
    {
        lock (Sync)
        {
            if (Factories.TryGetValue(name, out var factory)) { backends = factory(); return true; }
        }
        backends = null;
        return false;
    }

    public static IReadOnlyDictionary<string, BackendInfo> Infos()
    {
        lock (Sync)
        {
            return Factories.ToDictionary(kv => kv.Key, kv => kv.Value().Info(), StringComparer.Ordinal);
        }
    }

    internal static void ResetForTests()
    {
        lock (Sync) Factories.Clear();
    }
}

/// <summary>默认注册名（内置 Skia 后端由 NetOfd.Converter 注册）。</summary>
public static class RenderBackendNames
{
    public const string Default = "default";
    /// <summary>纯托管光栅后端（无 SkiaSharp，跨平台一致性优先）。</summary>
    public const string ManagedRaster = "managed-raster";
}
