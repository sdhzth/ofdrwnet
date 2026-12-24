using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.Core.BasicStructure.PageObj.Layer;

namespace NetOfd.Converter;

/// <summary>
/// 内置 EPS 后端：把 OFD 页面光栅化后写为单页 EPS（PostScript image + ASCII85）。
/// 纯托管 EPS 编码，零第三方依赖；与 SVG/PDF 后端共用同一套 OFD 绘制语义。
/// </summary>
public sealed class DefaultEpsBackend : IEpsBackend
{
    public string Name => RenderBackendNames.Default;

    public void RenderEps(SvgRenderSource source, Stream output)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        if (source.Page is not Core.BasicStructure.PageObj.PageObject page)
            throw new ArgumentException("EPS 渲染需要 PageObject", nameof(source));
        if (source.Resources is not ResourceManage resources)
            throw new ArgumentException("EPS 渲染需要 ResourceManage", nameof(source));

        var options = new ConverterOptions { PPM = source.PixelsPerMillimeter };
        var annots = source.Annotations as IReadOnlyList<AnnotionEntity>;
        var stamps = source.Stamps as IReadOnlyList<(Core.BasicType.STBox Boundary, byte[] Picture, string PictureType)>;
        var templates = source.Templates is { Count: > 0 }
            ? source.Templates.Cast<object>().Select(t =>
            {
                if (t is ValueTuple<LayerType, Core.BasicStructure.PageObj.PageObject> tuple) return (tuple.Item1, tuple.Item2);
                throw new ArgumentException("EPS 模板需要 (ZOrder, PageObject) 元组", nameof(source));
            }).ToArray()
            : null;

        using var bitmap = OfdPageRenderer.Render(page, resources, source.WidthMm, source.HeightMm,
            options, annots, templates, stamps)
            ?? throw new GeneralConvertException("EPS 渲染失败：页面内容为空");
        // Skia 位图 → 纯托管 RasterBitmap（EPS 写出本身零 Skia 依赖）
        var raster = new NetOfd.Core.Rendering.RasterBitmap(bitmap.Width, bitmap.Height);
        var src = bitmap.Pixels; // 纯托管 SKBitmap：RGBA8888 字节数组
        for (int i = 0, p = 0; i < bitmap.Width * bitmap.Height; i++, p += 4)
        {
            raster.Pixels[p] = src[p];
            raster.Pixels[p + 1] = src[p + 1];
            raster.Pixels[p + 2] = src[p + 2];
            raster.Pixels[p + 3] = src[p + 3];
        }
        EpsWriter.Write(raster, output);
    }
}
