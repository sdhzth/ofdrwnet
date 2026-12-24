using System;
using System.IO;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管 SVG 后端（P1：去 SkiaSharp）。不调用 SKSvgCanvas / SKCanvas：
/// 先把 OFD 页面编译为后端无关 <see cref="RasterPage"/>，再由 <see cref="ManagedSvgWriter"/> 序列化。
/// <para>编译优先使用图形级编译器（矢量指令），复杂样式回退整页位图（与原 Facade 同策略）；
/// 回退路径仍会调用 Skia 位图渲染器，属于 P2/P3 待移除范围，但 SVG 写出本身零 Skia。</para>
/// </summary>
public sealed class ManagedSvgBackend : ISvgBackend
{
    public string Name => DefaultRenderBackends.ManagedSvg;

    private readonly IFontBackend? _fonts;
    public ManagedSvgBackend() { }
    public ManagedSvgBackend(IFontBackend fonts) => _fonts = fonts ?? throw new ArgumentNullException(nameof(fonts));

    public SvgResources RenderSvg(SvgRenderSource source, TextWriter writer, SvgResourceMode mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);

        if (source.Page is not PageObject page)
            throw new ArgumentException("自研 SVG 后端需要 PageObject", nameof(source));
        if (source.Resources is not ResourceManage resources)
            throw new ArgumentException("自研 SVG 后端需要 ResourceManage", nameof(source));

        double dpi = source.PixelsPerMillimeter * 25.4;
        var srcOptions = new ConverterOptions { PPM = source.PixelsPerMillimeter };
        var src = new DefaultPageCompiler.PageSource(page, resources, source.WidthMm, source.HeightMm, srcOptions);
        var compileOptions = new RasterCompileOptions(dpi, TextAsPath: srcOptions.SvgTextAsPath);

        RasterPage raster;
        try
        {
            var graphic = new GraphicLevelCompiler(_fonts);
            raster = graphic.CompileDetailed(src, compileOptions)
                     ?? new DefaultPageCompiler().CompilePage(src, compileOptions);
        }
        catch (NotSupportedException)
        {
            raster = new DefaultPageCompiler().CompilePage(src, compileOptions);
        }

        writer.Write(ManagedSvgWriter.Write(raster));
        return SvgResources.Empty;
    }
}
