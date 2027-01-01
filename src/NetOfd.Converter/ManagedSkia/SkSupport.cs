using NetOfd.Core.Rendering;
using NetOfd.Font;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>字体风格（SkiaSharp 兼容最小集）。</summary>
public enum SKFontStyleWeight { Invisible = 0, Thin = 100, ExtraLight = 200, Light = 300, Normal = 400, Medium = 500, SemiBold = 600, Bold = 700, ExtraBold = 800, Black = 900, ExtraBlack = 1000 }
public enum SKFontStyleWidth { UltraCondensed = 1, ExtraCondensed = 2, Condensed = 3, SemiCondensed = 4, Normal = 5, SemiExpanded = 6, Expanded = 7, ExtraExpanded = 8, UltraExpanded = 9 }
public enum SKFontStyleSlant { Upright = 0, Italic = 1, Oblique = 2 }

public readonly struct SKFontStyle : IEquatable<SKFontStyle>
{
    public SKFontStyleWeight Weight { get; }
    public SKFontStyleWidth Width { get; }
    public SKFontStyleSlant Slant { get; }
    public SKFontStyle(int weight, int width, SKFontStyleSlant slant = SKFontStyleSlant.Upright)
        : this((SKFontStyleWeight)weight, (SKFontStyleWidth)width, slant) { }
    public SKFontStyle(
        SKFontStyleWeight weight = SKFontStyleWeight.Normal,
        SKFontStyleWidth width = SKFontStyleWidth.Normal,
        SKFontStyleSlant slant = SKFontStyleSlant.Upright)
    { Weight = weight; Width = width; Slant = slant; }
    public static readonly SKFontStyle Normal = new();
    public static readonly SKFontStyle Bold = new(SKFontStyleWeight.Bold);
    public static readonly SKFontStyle Italic = new(SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Italic);
    public static readonly SKFontStyle BoldItalic = new(SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Italic);
    public int WeightValue => (int)Weight;
    public int WidthValue => (int)Width;
    public bool Equals(SKFontStyle other) => Weight == other.Weight && Width == other.Width && Slant == other.Slant;
    public override bool Equals(object? obj) => obj is SKFontStyle s && Equals(s);
    public override int GetHashCode() => HashCode.Combine(Weight, Width, Slant);
    public static bool operator ==(SKFontStyle a, SKFontStyle b) => a.Equals(b);
    public static bool operator !=(SKFontStyle a, SKFontStyle b) => !a.Equals(b);
}

/// <summary>纯托管类型面（Skia 兼容）：SKTypeface 描述一族字体，不持有 native 资源。</summary>
public sealed class SKTypeface : IDisposable
{
    public string FamilyName { get; }
    public SKFontStyle FontStyle { get; }
    public byte[]? FontBytes { get; }
    /// <summary>
    /// 字体字节身份（内嵌字体按内容哈希，系统字体为 0）。
    /// 同一族名可能对应多份不同的内嵌字体文件（如 intro.ofd 中 3 份均名 HelveticaNeue），
    /// 全局字形缓存必须按此身份隔离，否则不同字体的同名字形会互相串用。
    /// </summary>
    public long FontId { get; }
    private readonly int _styleBits;

    public SKTypeface(string familyName = "Sans", SKFontStyle? style = null, byte[]? fontBytes = null)
    {
        FamilyName = familyName ?? "Sans";
        FontStyle = style ?? SKFontStyle.Normal;
        FontBytes = fontBytes;
        FontId = fontBytes is null ? 0 : ComputeFontId(fontBytes);
        int bits = 0;
        if ((int)FontStyle.Weight >= (int)SKFontStyleWeight.Bold) bits |= 1;
        if (FontStyle.Slant != SKFontStyleSlant.Upright) bits |= 2;
        _styleBits = bits;
    }

    private static long ComputeFontId(byte[] data)
    {
        // FNV-1a 64：无分配、确定性、跨进程/跨平台稳定；仅用于缓存键隔离，不作安全校验。
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong h = offset;
        for (int i = 0; i < data.Length; i++)
        {
            h ^= data[i];
            h *= prime;
        }
        return unchecked((long)h);
    }

    /// <summary>供 FontKey 使用的样式位（粗 1 / 斜 2）。</summary>
    public int StyleBits => _styleBits;

    // 字体引擎解析结果缓存（ManagedSkiaFontEngine.GetFace 快速出口）。
    internal ManagedSkiaFontEngine.Face? FaceCache;
    internal volatile bool FaceResolved;
    internal void SetFaceCache(ManagedSkiaFontEngine.Face? face) => FaceCache = face;

    public static SKTypeface Default { get; } = new("Sans");
    public static SKTypeface? FromFamilyName(string family) => new(family);
    public static SKTypeface? FromFamilyName(string family, SKFontStyle style) => new(family, style);
    public static SKTypeface? FromData(SKData data)
    {
        string family = ReadFamilyName(data.Bytes) ?? "Embedded";
        return new SKTypeface(family, null, data.Bytes);
    }

    private static string? ReadFamilyName(byte[] data)
    {
        try
        {
            if (data.Length < 12) return null;
            uint tag = (uint)(data[0] << 24 | data[1] << 16 | data[2] << 8 | data[3]);
            int baseOff = tag == 0x74746366u ? (int)U32(data, 12) : 0; // ttcf
            if (baseOff + 12 > data.Length) return null;
            int count = U16(data, baseOff + 4);
            for (int i = 0; i < count; i++)
            {
                int p = baseOff + 12 + i * 16;
                if (p + 16 > data.Length) break;
                string name = System.Text.Encoding.ASCII.GetString(data, p, 4);
                if (name != "name") continue;
                uint o = U32(data, p + 8), len = U32(data, p + 12);
                if (o + len > data.Length) return null;
                int fmt = U16(data, (int)o), n = U16(data, (int)o + 2), strOff = U16(data, (int)o + 4);
                for (int j = 0; j < n; j++)
                {
                    int rec = (int)o + 6 + j * 12;
                    if (rec + 12 > data.Length) break;
                    int platform = U16(data, rec), encoding = U16(data, rec + 2), language = U16(data, rec + 4);
                    int nameId = U16(data, rec + 6), length = U16(data, rec + 8), offset = U16(data, rec + 10);
                    if (nameId != 1) continue;
                    int str = (int)o + strOff + offset;
                    if (str + length > data.Length) continue;
                    if (platform == 3 || (platform == 0 && encoding >= 2))
                    {
                        var chars = new char[length / 2];
                        for (int k = 0; k < chars.Length; k++) chars[k] = (char)U16(data, str + k * 2);
                        return new string(chars);
                    }
                    return System.Text.Encoding.ASCII.GetString(data, str, length);
                }
            }
        }
        catch { /* 回退 Embedded */ }
        return null;
        static int U16(byte[] d, int p) => (d[p] << 8) | d[p + 1];
        static uint U32(byte[] d, int p) => (uint)((d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3]);
    }
    public ushort[] GetGlyphs(string text)
    {
        var face = ManagedSkiaFontEngine.GetFace(this);
        var result = new ushort[text?.Length ?? 0];
        if (face is null || string.IsNullOrEmpty(text)) return result;
        for (int i = 0; i < result.Length; i++)
            result[i] = ManagedSkiaFontEngine.GlyphIndex(face, text[i]);
        return result;
    }
    public int GlyphCount => ManagedSkiaFontEngine.GetFace(this)?.Font.NumGlyphs ?? 0;
    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>纯托管字体族匹配（按文件名/族名递归索引定位，不用 GDI/平台 API）。</summary>
public sealed class SKFontManager
{
    public static SKFontManager Default { get; } = new();

    /// <summary>
    /// 精确匹配字体族：族不存在时返回 <see langword="null"/>（对齐 Skia 语义）。
    /// 不能无条件返回 <c>new SKTypeface(name)</c>——否则未知字体名会绕过
    /// <see cref="OfdFontCache"/> 的中文字体兜底链，落到无中文的拉丁字体上。
    /// </summary>
    public SKTypeface? MatchFamily(string familyName) => MatchFamily(familyName, SKFontStyle.Normal);

    public SKTypeface? MatchFamily(string familyName, SKFontStyle style)
    {
        if (string.IsNullOrWhiteSpace(familyName)) return null;
        string name = familyName.Trim();
        if (name.Equals("Sans", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Serif", StringComparison.OrdinalIgnoreCase))
            return new SKTypeface(name, style);
        return SystemFontIndex.Find(name, ManagedSkiaFontEngine.CandidateNames(name)) is not null
            ? new SKTypeface(name, style)
            : null;
    }
}

public enum SKEncodedImageFormat { Png = 0, Jpeg = 1, Webp = 2, Gif = 3, Bmp = 4 }
[Flags]
public enum SKPngEncoderFilterFlags { None = 0, Sub = 1, Up = 2, Avg = 4, Paeth = 8, All = 15, NoFilters = 0 }
public readonly record struct SKPngEncoderOptions(SKPngEncoderFilterFlags FilterFlags = SKPngEncoderFilterFlags.All, int ZLibLevel = 6);

/// <summary>纯托管图像编解码信息（Skia SKCodec 兼容壳）。</summary>
public sealed class SKCodec : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public SKImageInfo Info => new(Width, Height);
    private SKCodec(int w, int h) { Width = w; Height = h; }
    public static SKCodec? Create(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bmp = ManagedImageUtil.Decode(ms.ToArray());
        return bmp is null ? null : new SKCodec(bmp.Width, bmp.Height);
    }
    public void Dispose() { GC.SuppressFinalize(this); }
}

public readonly record struct SKImageInfo(int Width, int Height, SKColorType ColorType = SKColorType.Rgba8888, SKAlphaType AlphaType = SKAlphaType.Premul);

/// <summary>SKData 兼容壳（持有字节）。</summary>
public sealed class SKData : IDisposable
{
    public byte[] Bytes { get; }
    private SKData(byte[] bytes) => Bytes = bytes;
    public static SKData CreateCopy(byte[] bytes) => new((byte[])bytes.Clone());
    public static SKData Create(byte[] bytes) => new(bytes);
    public byte[] ToArray() => (byte[])Bytes.Clone();
    public void SaveTo(Stream stream) => stream.Write(Bytes, 0, Bytes.Length);
    public void Dispose() { GC.SuppressFinalize(this); }
}

public enum SKColorType { Unknown = 0, Rgba8888 = 1, Bgra8888 = 2, Gray8 = 3 }
public enum SKAlphaType { Unknown = 0, Opaque = 1, Premul = 2, Unpremul = 3 }

public static class SKColors
{
    public static SKColor Black => SKColor.Black;
    public static SKColor White => SKColor.White;
    public static SKColor Transparent => SKColor.Transparent;
    public static SKColor Empty => SKColor.Empty;
    public static SKColor Red => new(255, 0, 0, 255);
    public static SKColor Green => new(0, 128, 0, 255);
    public static SKColor Blue => new(0, 0, 255, 255);
    public static SKColor CornflowerBlue => new(100, 149, 237, 255);
    public static SKColor SteelBlue => new(70, 130, 180, 255);
    public static SKColor Orange => new(255, 165, 0, 255);
    public static SKColor Gray => new(128, 128, 128, 255);
}

/// <summary>渐变/位图填充着色器（纯托管），携带 RasterGradient 或位图引用。</summary>
public sealed class SKShader : IDisposable
{
    public RasterGradient? Gradient { get; }
    public RasterBitmap? Bitmap { get; }
    public bool IsGradient => Gradient is not null;
    private SKShader(RasterGradient? gradient, RasterBitmap? bitmap) { Gradient = gradient; Bitmap = bitmap; }

    public static SKShader CreateLinearGradient(SKPoint start, SKPoint end, SKColor[] colors, float[]? positions, SKShaderTileMode mode)
        => new(new RasterGradient(RasterGradientKind.Axial, Stops(colors, positions),
            new RasterPoint(start.X, start.Y), new RasterPoint(end.X, end.Y),
            Spread: new RasterSpread((int)mode, mode.ToString())), null);

    public static SKShader CreateRadialGradient(SKPoint center, float radius, SKColor[] colors, float[]? positions, SKShaderTileMode mode)
        => new(new RasterGradient(RasterGradientKind.Radial, Stops(colors, positions),
            new RasterPoint(center.X, center.Y), new RasterPoint(center.X, center.Y),
            R0: 0, R1: radius, Spread: new RasterSpread((int)mode, mode.ToString())), null);

    public static SKShader CreateTwoPointConicalGradient(SKPoint start, float startRadius, SKPoint end, float endRadius,
        SKColor[] colors, float[]? positions, SKShaderTileMode mode)
        => new(new RasterGradient(RasterGradientKind.Radial, Stops(colors, positions),
            new RasterPoint(start.X, start.Y), new RasterPoint(end.X, end.Y),
            startRadius, endRadius, new RasterSpread((int)mode, mode.ToString())), null);

    private static IReadOnlyList<RasterStop> Stops(SKColor[] colors, float[]? positions)
    {
        var list = new List<RasterStop>(colors.Length);
        for (int i = 0; i < colors.Length; i++)
        {
            double pos = positions is not null && i < positions.Length ? positions[i] : (colors.Length == 1 ? 0 : (double)i / (colors.Length - 1));
            list.Add(new RasterStop(ToRaster(colors[i]), pos));
        }
        return list;
    }

    internal static RasterColor ToRaster(SKColor c) => new(c.Red, c.Green, c.Blue, c.Alpha);
    public void Dispose() { GC.SuppressFinalize(this); }
}

public enum SKShaderTileMode { Clamp = 0, Repeat = 1, Mirror = 2, Decal = 3 }

/// <summary>虚线效果（Skia 兼容）：intervals + phase。</summary>
public sealed class SKPathEffect : IDisposable
{
    public float[] Intervals { get; }
    public float Phase { get; }
    private SKPathEffect(float[] intervals, float phase) { Intervals = intervals; Phase = phase; }
    public static SKPathEffect CreateDash(float[] intervals, float phase) => new(intervals, phase);
    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>字形旋转缩放矩阵（文本竖排用）。字段顺序对齐 Skia：scaleX, skewX, transX, scaleY, skewY, transY。</summary>
public readonly record struct SKRotationScaleMatrix(float ScaleX, float SkewX, float TransX, float ScaleY, float SkewY, float TransY)
{
    public static SKRotationScaleMatrix CreateDegrees(float scale, float degrees, float tx, float ty, float anchorX, float anchorY)
    {
        float r = degrees * MathF.PI / 180f;
        float c = MathF.Cos(r) * scale, s = MathF.Sin(r) * scale;
        // 旋转矩阵 [[c,-s,tx],[s,c,ty]]：
        // ScaleX=c, SkewX=-s, ScaleY=c, SkewY=s（曾把 ScaleY/SkewY 写反，导致竖排字形退化为斜线 y=x+tx）。
        return new SKRotationScaleMatrix(ScaleX: c, SkewX: -s, TransX: tx, ScaleY: c, SkewY: s, TransY: ty);
    }
    public SKMatrix ToMatrix() => new(ScaleX, SkewX, TransX, SkewY, ScaleY, TransY, 0, 0, 1);
}
