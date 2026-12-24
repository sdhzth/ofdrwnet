using System.Globalization;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>
/// SkiaSharp 最小兼容类型集（纯托管，零 SkiaSharp / 零平台 API）。
/// <para>
/// 目的：让 <see cref="NetOfd.Converter.OfdPageRenderer"/> 等历史渲染代码
/// 仅通过替换 <c>using SkiaSharp;</c> 即可切到纯托管链路，业务代码零改动。
/// 画布内部把绘制调用累积为 <see cref="RasterCommand"/>，最终交给 <see cref="ManagedRasterBackend"/> 光栅化。
/// </para>
/// </summary>
public readonly record struct SKColor(byte Red, byte Green, byte Blue, byte Alpha = 255)
{
    public static readonly SKColor Empty = new(0, 0, 0, 0);
    public static readonly SKColor Black = new(0, 0, 0, 255);
    public static readonly SKColor White = new(255, 255, 255, 255);
    public static readonly SKColor Transparent = new(0, 0, 0, 0);
    public byte A => Alpha;
    public byte R => Red;
    public byte G => Green;
    public byte B => Blue;
    public SKColor WithAlpha(byte a) => new(Red, Green, Blue, a);
    public static SKColor Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Empty;
        var s = value.Trim();
        if (s.StartsWith('#'))
        {
            s = s[1..];
            if (s.Length == 3 || s.Length == 4)
            {
                // #RGB → RRGGBB；#ARGB → AARRGGBB（Skia 语义）
                int r = Hex(s[0]), g = Hex(s[1]), b = Hex(s[2]);
                if (s.Length == 3) return new SKColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), 255);
                int a = Hex(s[3]);
                return new SKColor((byte)(r * 17), (byte)(g * 17), (byte)(b * 17), (byte)(a * 17));
            }
            if (s.Length == 6 || s.Length == 8)
            {
                // 与 OfdColorUtil.ParseHex 一致：6 位 RRGGBB，8 位 AARRGGBB。
                if (s.Length == 6)
                {
                    if (byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                        byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                        byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                        return new SKColor(r, g, b, 255);
                }
                else
                {
                    if (byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a) &&
                        byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                        byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                        byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                        return new SKColor(r, g, b, a);
                }
            }
        }
        return Empty;
    }
    private static int Hex(char c) => c >= '0' && c <= '9' ? c - '0' : (c >= 'a' && c <= 'f' ? c - 'a' + 10 : (c >= 'A' && c <= 'F' ? c - 'A' + 10 : 0));
}

public readonly record struct SKPoint(float X, float Y)
{
    public static readonly SKPoint Empty = new(0, 0);
}

public readonly record struct SKRect(float Left, float Top, float Right, float Bottom)
{
    public static readonly SKRect Empty = new(0, 0, 0, 0);
    public float Width => Right - Left;
    public float Height => Bottom - Top;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public static SKRect Create(float l, float t, float r, float b) => new(l, t, r, b);
}

public readonly record struct SKSize(float Width, float Height);

/// <summary>仿射矩阵，字段语义与 SKMatrix 一致：[ScaleX SkewX TransX / SkewY ScaleY TransY / ...]。</summary>
public readonly record struct SKMatrix(
    float ScaleX, float SkewX, float TransX,
    float SkewY, float ScaleY, float TransY,
    float Persp0 = 0, float Persp1 = 0, float Persp2 = 1)
{
    public static readonly SKMatrix Identity = new(1, 0, 0, 0, 1, 0, 0, 0, 1);
    public bool IsIdentity => this == Identity;
    public static SKMatrix CreateScale(float x, float y) => new(x, 0, 0, 0, y, 0, 0, 0, 1);
    public static SKMatrix CreateTranslation(float x, float y) => new(1, 0, x, 0, 1, y, 0, 0, 1);
    public static SKMatrix CreateRotationDegrees(float deg) => CreateRotationRadians(deg * MathF.PI / 180f);
    public static SKMatrix CreateRotationRadians(float rad)
    {
        float c = MathF.Cos(rad), s = MathF.Sin(rad);
        return new SKMatrix(c, -s, 0, s, c, 0, 0, 0, 1);
    }
    public static SKMatrix Concat(SKMatrix a, SKMatrix b) => new(
        a.ScaleX * b.ScaleX + a.SkewX * b.SkewY,
        a.ScaleX * b.SkewX + a.SkewX * b.ScaleY,
        a.ScaleX * b.TransX + a.SkewX * b.TransY + a.TransX,
        a.SkewY * b.ScaleX + a.ScaleY * b.SkewY,
        a.SkewY * b.SkewX + a.ScaleY * b.ScaleY,
        a.SkewY * b.TransX + a.ScaleY * b.TransY + a.TransY,
        0, 0, 1);
    public SKPoint MapPoint(SKPoint p) => new(
        ScaleX * p.X + SkewX * p.Y + TransX,
        SkewY * p.X + ScaleY * p.Y + TransY);
    public RasterMatrix ToRaster() => new(ScaleX, SkewY, SkewX, ScaleY, TransX, TransY);

    /// <summary>求仿射逆矩阵（行列式接近 0 时返回 Identity）。用于把已变换到像素坐标的裁剪段还原到局部坐标。</summary>
    public SKMatrix Invert()
    {
        double det = (double)ScaleX * ScaleY - (double)SkewX * SkewY;
        if (Math.Abs(det) < 1e-12) return Identity;
        double a = ScaleY / det, b = -SkewX / det, c = -SkewY / det, d = ScaleX / det;
        return new SKMatrix(
            (float)a, (float)b, (float)(-TransX * a - TransY * b),
            (float)c, (float)d, (float)(-TransX * c - TransY * d));
    }
}
