using System;
using System.Runtime.InteropServices;
using NetOfd.Core.Rendering;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// K1 内置页面编译器（对应 Go <c>DefaultBackend.CompilePage</c>）。
/// <para>
/// 当前实现将页面按给定 DPI 光栅化为一张覆盖整页的 RasterBitmap 指令
/// （像素级与 <see cref="OfdPageRenderer.Render"/> 一致），后续可逐步细化为图形级指令。
/// 编译中间表示与后端解耦，后端替换无需修改页面解析代码。
/// </para>
/// </summary>
public sealed class DefaultPageCompiler : IPageCompilerBackend
{
    public string Name => RenderBackendNames.Default;

    /// <summary>页面渲染上下文：页对象、资源、尺寸及可选图层/注释/印章。</summary>
    public sealed record PageSource(
        NetOfd.Core.BasicStructure.PageObj.PageObject Page,
        ResourceManage Resources,
        double WidthMm, double HeightMm,
        ConverterOptions? Options = null);

    public RasterPage CompilePage(object page, RasterCompileOptions options)
    {
        if (page is not PageSource src) throw new ArgumentException("需传入 PageSource", nameof(page));
        if (src.Page is null) throw new ArgumentException("Page 不能为空", nameof(page));
        double dpi = options.Dpi > 0 ? options.Dpi : 96;
        var opts = src.Options ?? new ConverterOptions { PPM = dpi / 25.4 };
        opts.PPM = dpi / 25.4;
        using var bmp = OfdPageRenderer.Render(src.Page, src.Resources, src.WidthMm, src.HeightMm, opts);
        var raster = ToRasterBitmap(bmp);
        return new RasterPage
        {
            Width = src.WidthMm, Height = src.HeightMm, Dpi = dpi,
            Commands = new[]
            {
                new RasterCommand { Image = raster, Transform = RasterMatrix.Identity }
            }
        };
    }

    internal static RasterBitmap? ToRasterBitmap(SKBitmap? bmp)
    {
        if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return null;
        var result = new RasterBitmap(bmp.Width, bmp.Height);
        using var image = SKImage.FromBitmap(bmp);
        image.ReadPixels(new SKImageInfo(bmp.Width, bmp.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul),
            result.Pixels);
        return result;
    }
}

/// <summary>注册 K1 内置后端组合（default）。重复注册幂等，供 Converter 静态初始化调用。</summary>
public static class DefaultRenderBackends
{
    /// <summary>自研矢量 EPS 后端注册名（其余能力与默认组合一致）。</summary>
    public const string VectorEps = "vector-eps";

    /// <summary>矢量 EPS + 自研纯托管字体后端注册名（完全不使用 SkiaSharp 解析字形）。</summary>
    public const string ManagedFonts = "managed-fonts";

    /// <summary>纯托管 SVG 后端注册名（P1：绕开 SKSvgCanvas）。</summary>
    public const string ManagedSvg = "managed-svg";

    /// <summary>全托管组合注册名（P2-B：文字→轮廓→光栅/SVG 全链路零 SKTypeface）。</summary>
    public const string ManagedAll = "managed-all";

    public static RenderBackends Create() => new(
        new DefaultRasterBackend(), new DefaultPageCompiler(), new DefaultRasterBackend(),
        new DefaultSvgBackend(), new DefaultPdfBackend(), new DefaultEpsBackend(),
        new SkiaFontBackend());

    public static RenderBackends CreateVectorEps() => new(
        new DefaultRasterBackend(), new DefaultPageCompiler(), new DefaultRasterBackend(),
        new DefaultSvgBackend(), new DefaultPdfBackend(), new VectorEpsBackend(new SkiaFontBackend()),
        new SkiaFontBackend());

    /// <summary>纯托管字体组合：矢量 EPS + 自研字体库，无 Skia 字形解析。</summary>
    public static RenderBackends CreateManagedFonts() => new(
        new DefaultRasterBackend(), new DefaultPageCompiler(), new DefaultRasterBackend(),
        new ManagedSvgBackend(new ManagedFontBackend()), new NativePdfBackend(), new VectorEpsBackend(new ManagedFontBackend()),
        new ManagedFontBackend());

    /// <summary>
    /// P0 纯托管光栅组合：仅把光栅后端换成自研实现（其余能力暂保持默认）。
    /// 逐像素对照测试已证明填充/渐变与 Skia 默认后端完全一致。
    /// </summary>
    public static RenderBackends CreateManagedRaster() => new(
        new ManagedRasterBackend(), new DefaultPageCompiler(), new ManagedRasterBackend(),
        new ManagedSvgBackend(), new NativePdfBackend(), new ManagedEpsBackend(),
        new SkiaFontBackend());

    /// <summary>
    /// P1 纯托管 SVG 组合：光栅/SVG 均自研（SVG 写出零 Skia），字体仍暂用 Skia（P2 替换）。
    /// </summary>
    public static RenderBackends CreateManagedSvg() => new(
        new ManagedRasterBackend(), new DefaultPageCompiler(), new ManagedRasterBackend(),
        new ManagedSvgBackend(), new NativePdfBackend(), new ManagedEpsBackend(),
        new SkiaFontBackend());

    /// <summary>
    /// P2-B 全托管组合：编译器用自研字体引擎把文字转为真实轮廓，
    /// 光栅/SVG 也走自研实现；整条链路不接触 SKTypeface/SKCanvas。
    /// 注意：编译器仅覆盖简单图元，复杂样式页应继续用 default 组合。
    /// </summary>
    public static RenderBackends CreateManagedAll()
    {
        var fonts = new ManagedFontBackend();
        return new RenderBackends(
            new ManagedRasterBackend(), new GraphicLevelCompiler(fonts), new ManagedRasterBackend(),
            new ManagedSvgBackend(fonts), new NativePdfBackend(), new ManagedEpsBackend(fonts), fonts);
    }

    /// <summary>默认后端：优先纯托管全链路（去 SkiaSharp）。复杂样式页可显式指定 "default-skia"。</summary>
    public static void Register() => RenderBackendRegistry.TryRegister(RenderBackendNames.Default, CreateManagedAll);
    /// <summary>旧 Skia 默认后端（保留供像素基准对照；目标为移除）。</summary>
    public const string SkiaDefault = "default-skia";
    public static void RegisterSkiaDefault() => RenderBackendRegistry.TryRegister(SkiaDefault, Create);
    public static void RegisterManagedRaster() => RenderBackendRegistry.TryRegister(RenderBackendNames.ManagedRaster, CreateManagedRaster);
    public static void RegisterManagedSvg() => RenderBackendRegistry.TryRegister(ManagedSvg, CreateManagedSvg);
    public static void RegisterManagedAll() => RenderBackendRegistry.TryRegister(ManagedAll, CreateManagedAll);
    public static void RegisterVector() => RenderBackendRegistry.TryRegister(VectorEps, CreateVectorEps);
    public static void RegisterManagedFonts() => RenderBackendRegistry.TryRegister(ManagedFonts, CreateManagedFonts);
}
