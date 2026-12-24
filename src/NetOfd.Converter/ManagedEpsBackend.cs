using System;
using System.IO;
using System.Linq;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Reader.Model;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管位图 EPS 后端（零 Skia）：用自研图形级编译器 + 自研光栅后端把页面编译为位图，
/// 再由 <see cref="EpsWriter"/> 以 ASCII85 写出。复杂样式页同样走该路径（不再回退 Skia）。
/// </summary>
public sealed class ManagedEpsBackend : IEpsBackend
{
    public string Name => RenderBackendNames.Default;

    private readonly IFontBackend? _fonts;
    public ManagedEpsBackend() { }
    public ManagedEpsBackend(IFontBackend? fonts) => _fonts = fonts;

    public void RenderEps(SvgRenderSource source, Stream output)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        if (source.Page is not Core.BasicStructure.PageObj.PageObject page ||
            source.Resources is not ResourceManage resources)
            throw new ArgumentException("托管 EPS 需要 PageObject 与 ResourceManage", nameof(source));

        var options = new ConverterOptions { PPM = source.PixelsPerMillimeter };
        var pageSource = new DefaultPageCompiler.PageSource(page, resources,
            source.WidthMm, source.HeightMm, options);
        var compileOptions = new RasterCompileOptions(source.PixelsPerMillimeter * 25.4);
        var compiler = new GraphicLevelCompiler(_fonts);
        var rasterPage = compiler.CompileDetailed(pageSource, compileOptions);
        if (rasterPage is null)
        {
            // 复杂样式：走图形级编译器的 CompilePage（其回退仍为整页位图编译器），
            // 但渲染端使用自研 ManagedRasterBackend（不经 SKCanvas）。
            rasterPage = ((IPageCompilerBackend)compiler).CompilePage(pageSource, compileOptions);
        }
        var bitmap = new ManagedRasterBackend().Render(rasterPage)
            ?? throw new GeneralConvertException("托管 EPS 渲染失败：页面内容为空");
        EpsWriter.Write(bitmap, output);
    }
}
