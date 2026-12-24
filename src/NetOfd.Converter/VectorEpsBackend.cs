using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 自研矢量 EPS 后端：把页面编译为后端无关 <see cref="RasterPage"/>，
/// 路径/文字轮廓/渐变/图像直接翻译为 PostScript 绘制指令（无位图化）。
/// <para>
/// 当页面含复杂样式导致图形级编译失败，或含 Mesh 渐变/半透明组等无法无损矢量化内容时，
/// 回退到位图 EPS（<see cref="DefaultEpsBackend"/>），保证画面正确。
/// </para>
/// </summary>
public sealed class VectorEpsBackend : IEpsBackend
{
    public string Name => "vector-eps";

    private readonly IFontBackend? _fonts;
    public VectorEpsBackend() { }
    /// <summary>注入字体后端后文字编译为真实字形轮廓。</summary>
    public VectorEpsBackend(IFontBackend? fonts) => _fonts = fonts;

    public void RenderEps(SvgRenderSource source, Stream output)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);

        if (source.Page is not Core.BasicStructure.PageObj.PageObject page ||
            source.Resources is not ResourceManage resources)
            throw new ArgumentException("矢量 EPS 需要 PageObject 与 ResourceManage", nameof(source));

        var pageSource = new DefaultPageCompiler.PageSource(page, resources, source.WidthMm, source.HeightMm);
        var compiler = new GraphicLevelCompiler(_fonts);
        var raster = compiler.CompileDetailed(pageSource, new RasterCompileOptions(source.PixelsPerMillimeter * 25.4));
        if (raster is null || !VectorEpsWriter.CanWrite(raster))
        {
            new ManagedEpsBackend(_fonts).RenderEps(source, output);
            return;
        }
        VectorEpsWriter.Write(raster, output);
    }
}
