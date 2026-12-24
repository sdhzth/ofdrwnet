using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// K1 内置光栅后端：委托纯托管 <see cref="ManagedRasterBackend"/>（零 SkiaSharp）。
/// 保留原名以兼容既有后端注册与调用方；像素输出 RGBA8888，与自研后端一致。
/// </summary>
public sealed class DefaultRasterBackend : IRasterBackend, IRasterSceneBackend
{
    private readonly ManagedRasterBackend _inner;
    public string Name => RenderBackendNames.Default;

    public DefaultRasterBackend(RasterColorSpace? colorSpace = null)
        => _inner = new ManagedRasterBackend(colorSpace);

    public RasterBitmap? Render(RasterPage page) => _inner.Render(page);

    public bool RenderInto(RasterPage page, RasterBitmap target) => _inner.RenderInto(page, target);

    public IRasterScene Prepare(RasterPage page, RasterColorSpace colorSpace)
        => new DefaultRasterScene(page.Clone(), colorSpace);
}

internal sealed class DefaultRasterScene : IRasterScene
{
    private readonly RasterPage _page;
    private readonly RasterColorSpace _colorSpace;
    internal DefaultRasterScene(RasterPage page, RasterColorSpace colorSpace)
    {
        _page = page; _colorSpace = colorSpace;
    }
    public RasterBitmap Render() => new ManagedRasterBackend(_colorSpace).Render(_page)!;
}
