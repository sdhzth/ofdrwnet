using System;
using System.Collections.Generic;

namespace NetOfd.Core.Rendering;

/// <summary>光栅输出色彩空间（对齐 Go <c>RasterColorSpace</c>；零值走默认 sRGB）。</summary>
public enum RasterColorSpaceKind : byte { Default = 0, Linear = 1, Srgb = 2, Gamma = 3 }

public sealed record RasterColorSpace(RasterColorSpaceKind Kind, double Gamma = 2.2)
{
    public static readonly RasterColorSpace Default = new(RasterColorSpaceKind.Default);
    public static readonly RasterColorSpace Linear = new(RasterColorSpaceKind.Linear);
    public static readonly RasterColorSpace Srgb = new(RasterColorSpaceKind.Srgb);
    public static RasterColorSpace FromGamma(double gamma) => new(RasterColorSpaceKind.Gamma, gamma);
}

/// <summary>页面坐标仿射矩阵：[a b c d e f] = [sx ky kx sy tx ty]。</summary>
public readonly record struct RasterMatrix(double A, double B, double C, double D, double E, double F)
{
    public static readonly RasterMatrix Identity = new(1, 0, 0, 1, 0, 0);
    public bool IsIdentity => this == Identity;
    public RasterPoint Transform(RasterPoint p) => new(A * p.X + C * p.Y + E, B * p.X + D * p.Y + F);
    /// <summary>左乘变换（先应用 m，再应用 this）。</summary>
    public RasterMatrix Concat(RasterMatrix m) => new(
        A * m.A + C * m.B, B * m.A + D * m.B,
        A * m.C + C * m.D, B * m.C + D * m.D,
        A * m.E + C * m.F + E, B * m.E + D * m.F + F);
    public static RasterMatrix Translate(double x, double y) => new(1, 0, 0, 1, x, y);
    public static RasterMatrix Scale(double x, double y) => new(x, 0, 0, y, 0, 0);
    /// <summary>仿射逆矩阵；奇异矩阵返回 <see cref="Identity"/>。</summary>
    public RasterMatrix Inverse()
    {
        double det = A * D - B * C;
        if (Math.Abs(det) < 1e-12) return Identity;
        double ia = D / det, ib = -B / det, ic = -C / det, id = A / det;
        return new(ia, ib, ic, id, -(ia * E + ic * F), -(ib * E + id * F));
    }
}

public readonly record struct RasterPoint(double X, double Y);

/// <summary>路径指令（对齐 Go RasterVerb）。</summary>
public enum RasterVerb : byte { Move = 0, Line = 1, Quad = 2, Cubic = 3, Close = 4 }

public readonly record struct RasterSegment(
    RasterVerb Verb, RasterPoint End, RasterPoint Control1 = default, RasterPoint Control2 = default);

public enum RasterGroupKind : byte { None = 0, Begin = 1, End = 2 }

public enum RasterGradientKind : byte { Axial = 0, Radial = 1, Mesh = 2 }

public readonly record struct RasterColor(byte R, byte G, byte B, byte A)
{
    /// <summary>打包为 0xAARRGGBB，用于缓存键等需要单值比较的场景。</summary>
    public uint ToArgb() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;
}

public sealed record RasterSpread(int Extend, string? MapType = null, double Period = 0);
public sealed record RasterStop(RasterColor Color, double Position);

public sealed record RasterGradient(
    RasterGradientKind Kind,
    IReadOnlyList<RasterStop> Stops,
    RasterPoint Start = default, RasterPoint End = default,
    double R0 = 0, double R1 = 0,
    RasterSpread? Spread = null, RasterMesh? Mesh = null);

public sealed record RasterPaint(RasterColor Color, RasterGradient? Gradient = null);

public sealed record StrokeOptions(double Width, RasterPaint? Paint = null, double[]? Dash = null, double DashOffset = 0, string? LineCap = null, string? LineJoin = null);

/// <summary>
/// 单条绘制指令：路径填充/描边、图像绘制或透明组边界。
/// <para>Image 非空时为图像指令；Clip 为页面坐标裁剪，null 表示不裁剪、空数组表示全部裁去。</para>
/// </summary>
public sealed record RasterCommand
{
    public IReadOnlyList<RasterSegment>? Path { get; init; }
    public RasterPaint Paint { get; init; } = new(new RasterColor(0, 0, 0, 255));
    public bool EvenOdd { get; init; }
    public RasterMatrix Transform { get; init; } = RasterMatrix.Identity;
    public RasterBitmap? Image { get; init; }
    public bool? Interpolate { get; init; }
    public IReadOnlyList<RasterSegment>? Clip { get; init; }
    /// <summary>
    /// Clip 段是否已是像素坐标。兼容层 SKCanvas.ClipPath 会先按当前矩阵变换再存段，
    /// 此时后端不得再按命令 Transform 二次变换（否则逆矩阵放大坐标会导致超采样循环爆炸）。
    /// </summary>
    public bool ClipIsPixel { get; init; }
    /// <summary>裁剪路径是否按偶奇规则（f* / SKPathFillType.EvenOdd）判定；false 为非零环绕。</summary>
    public bool ClipEvenOdd { get; init; }
    public StrokeOptions? Stroke { get; init; }
    public RasterGroupKind Group { get; init; }
    public byte GroupAlpha { get; init; } = 255;
    /// <summary>
    /// 整页背景清屏命令（由编译器对应 Skia canvas.Clear）。
    /// 光栅后端据此走精确清屏而非多边形填充，避免边界像素出现半透明。
    /// </summary>
    public bool IsBackground { get; init; }
    /// <summary>
    /// 字形轮廓复用身份（如 "family|style|size|glyphId"），仅 SVG 写出器用于
    /// <c>&lt;defs&gt;&lt;path id&gt; + &lt;use&gt;</c> 去重；光栅后端忽略。
    /// </summary>
    public string? GlyphShapeKey { get; init; }
}

/// <summary>纯托管 RGBA 位图（不依赖 SkiaSharp，后端可转换为各自图像对象）。</summary>
public sealed class RasterBitmap : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    /// <summary>紧密排列 RGBA8888 像素（长度 = Width*Height*4）。</summary>
    public byte[] Pixels { get; }
    public RasterBitmap(int width, int height = 0, byte[]? pixels = null)
    {
        if (width < 0 || height < 0) throw new ArgumentOutOfRangeException(nameof(width));
        int need = checked(width * height * 4);
        if (pixels is not null && pixels.Length != need)
            throw new ArgumentException($"像素长度应为 {need}，实际 {pixels.Length}", nameof(pixels));
        Width = width; Height = height;
        Pixels = pixels ?? new byte[need];
    }
    public void Dispose() { GC.SuppressFinalize(this); }
    /// <summary>读取像素（RGBA8888），供调用方替代 SKBitmap.GetPixel。</summary>
    public (byte Red, byte Green, byte Blue, byte Alpha) GetPixel(int x, int y)
    {
        int k = (y * Width + x) * 4;
        return (Pixels[k], Pixels[k + 1], Pixels[k + 2], Pixels[k + 3]);
    }
}

/// <summary>
/// 已编译的光栅页面：毫米单位、页面左上原点，DPI 决定像素尺寸与字形精度。
/// 页面引用资源在渲染期间只读（对齐 Go RasterPage 约定）。
/// </summary>
public sealed class RasterPage
{
    public double Width { get; init; }
    public double Height { get; init; }
    public double Dpi { get; init; } = 96;
    public IReadOnlyList<RasterCommand> Commands { get; init; } = Array.Empty<RasterCommand>();
    // Ceiling 前减去容差：SKCanvas.ToPage() 以 Width=像素宽、Dpi=25.4 表示像素画布，
    // Width*Dpi/25.4 的浮点噪声（如 1451×25.4/25.4 = 1451.0000000000002）会被 Ceiling 放大成 +1 像素，
    // 与画布尺寸不一致后 FlushToTarget 整页丢弃 → 整页空白（Apple 报告 1451px 宽实证）。
    public int PixelWidth => (int)Math.Ceiling(Width * Dpi / 25.4 - 1e-9);
    public int PixelHeight => (int)Math.Ceiling(Height * Dpi / 25.4 - 1e-9);
    public RasterPage Clone() => new() { Width = Width, Height = Height, Dpi = Dpi, Commands = new List<RasterCommand>(Commands) };
}

/// <summary>固定尺寸/DPI/资源的可重复绘制场景（对齐 Go RasterScene）。</summary>
public interface IRasterScene
{
    RasterBitmap Render();
}

/// <summary>后端稳定标识（对应 Go Backend 接口）。</summary>
public interface IRenderBackend
{
    string Name { get; }
}
