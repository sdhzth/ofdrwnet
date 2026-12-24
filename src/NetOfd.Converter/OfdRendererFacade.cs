using System;
using System.IO;
using NetOfd.Core.Rendering;
using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// K1 可插拔渲染入口：将页面编译为后端无关的 <see cref="RasterPage"/> 中间表示，
/// 再由已注册光栅后端绘制。默认注册名 <see cref="RenderBackendNames.Default"/>。
/// <para>与既有 <see cref="OfdPageRenderer"/> 并存；后者是直绘高性能路径，本入口用于多后端/场景复用。</para>
/// </summary>
public static class OfdRendererFacade
{
    static OfdRendererFacade()
    {
        DefaultRenderBackends.Register();
        DefaultRenderBackends.RegisterSkiaDefault();
        DefaultRenderBackends.RegisterManagedRaster();
        DefaultRenderBackends.RegisterManagedSvg();
        DefaultRenderBackends.RegisterManagedAll();
    }

    public static RenderBackends Backends(string name = RenderBackendNames.Default)
        => RenderBackendRegistry.Create(name);

    /// <summary>用指定后端组合编译并渲染页面。</summary>
    public static RasterBitmap? Render(DefaultPageCompiler.PageSource source, RenderBackends backends, double dpi = 96)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (backends.Compiler is null || backends.Raster is null)
            throw new InvalidOperationException("后端组合缺少 Compiler 或 Raster 能力");
        var page = backends.Compiler.CompilePage(source, new RasterCompileOptions(dpi));
        var raster = backends.Raster.Render(page);
        return raster;
    }

    /// <summary>尝试图形级编译并渲染；页面含暂不支持指令化的样式时自动回退整页位图编译。</summary>
    public static RasterBitmap? RenderGraphicLevel(DefaultPageCompiler.PageSource source, double dpi = 96)
    {
        var backends = Backends();
        var compiler = new GraphicLevelCompiler();
        var page = compiler.CompileDetailed(source, new RasterCompileOptions(dpi))
            ?? ((IPageCompilerBackend)new DefaultPageCompiler()).CompilePage(source, new RasterCompileOptions(dpi));
        return backends.Raster?.Render(page);
    }

    /// <summary>用指定后端组合准备可重复绘制场景。</summary>
    public static IRasterScene? Prepare(DefaultPageCompiler.PageSource source, RenderBackends backends, double dpi = 96)
    {
        if (backends.Compiler is null || backends.Scene is null)
            throw new InvalidOperationException("后端组合缺少 Compiler 或 Scene 能力");
        var page = backends.Compiler.CompilePage(source, new RasterCompileOptions(dpi));
        return backends.Scene.Prepare(page, RasterColorSpace.Srgb);
    }

    /// <summary>
    /// 用指定后端组合输出 SVG（对齐 Go SVGBackend.RenderSVG）。
    /// 未配置 Svg 能力时显式失败，不隐式回退。
    /// </summary>
    public static SvgResources RenderSvg(
        SvgRenderSource source, TextWriter writer, RenderBackends? backends = null,
        SvgResourceMode mode = SvgResourceMode.Inline)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (writer is null) throw new ArgumentNullException(nameof(writer));
        backends ??= Backends();
        if (backends.Svg is null)
            throw new InvalidOperationException("后端组合缺少 Svg 能力");
        return backends.Svg.RenderSvg(source, writer, mode);
    }

    /// <summary>用指定后端组合输出 PDF（对齐 Go PDFBackend.RenderPDF）。未配置 Pdf 时显式失败。</summary>
    public static void RenderPdf(PdfRenderSource source, Stream output, RenderBackends? backends = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (output is null) throw new ArgumentNullException(nameof(output));
        backends ??= Backends();
        if (backends.Pdf is null)
            throw new InvalidOperationException("后端组合缺少 Pdf 能力");
        backends.Pdf.RenderPdf(source, output);
    }

    /// <summary>用指定后端组合输出单页 EPS（对齐 Go EPSBackend.RenderEPS）。未配置 Eps 时显式失败。</summary>
    public static void RenderEps(SvgRenderSource source, Stream output, RenderBackends? backends = null)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (output is null) throw new ArgumentNullException(nameof(output));
        backends ??= Backends();
        if (backends.Eps is null)
            throw new InvalidOperationException("后端组合缺少 Eps 能力");
        backends.Eps.RenderEps(source, output);
    }

    internal static SKBitmap? ToSkBitmap(RasterBitmap? raster)
    {
        if (raster is null || raster.Width <= 0 || raster.Height <= 0) return null;
        // 纯托管兼容层：直接深拷贝 RGBA8888 字节，位图自有内存，无指针/GCHandle 野指针风险。
        var result = new SKBitmap(raster.Width, raster.Height);
        Array.Copy(raster.Pixels, result.Pixels, raster.Pixels.Length);
        return result;
    }
}
