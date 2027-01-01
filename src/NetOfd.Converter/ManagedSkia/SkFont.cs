using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>SKFont 兼容壳：字形 ID、字形轮廓、推进宽度，全部走纯托管字体引擎。</summary>
public sealed class SKFont : IDisposable
{
    public SKTypeface Typeface { get; }
    public float Size { get; }
    public float ScaleX { get; }
    public float SkewX { get; }
    public SKFont() : this(null) { }
    public SKFont(SKTypeface? typeface, float size = 12f, float scaleX = 1f, float skewX = 0f)
    {
        Typeface = typeface ?? SKTypeface.Default;
        Size = size;
        ScaleX = scaleX;
        SkewX = skewX;
    }

    public void GetGlyphs(string text, ushort[] glyphs)
    {
        var face = ManagedSkiaFontEngine.GetFace(Typeface);
        if (face is null || string.IsNullOrEmpty(text)) { Array.Clear(glyphs); return; }
        for (int i = 0; i < glyphs.Length && i < text.Length; i++)
            glyphs[i] = ManagedSkiaFontEngine.GlyphIndex(face, text[i]);
    }

    /// <summary>单字符取字形索引（免去逐字符 ToString 分配）。</summary>
    public ushort GetGlyph(char c)
    {
        var face = ManagedSkiaFontEngine.GetFace(Typeface);
        return face is null ? (ushort)0 : ManagedSkiaFontEngine.GlyphIndex(face, c);
    }

    public int CountGlyphs(string text) => text?.Length ?? 0;

    public SKPath? GetGlyphPath(ushort glyphId) => ManagedSkiaFontEngine.GetGlyphPath(Typeface, glyphId, Size);

    public void GetGlyphWidths(ReadOnlySpan<ushort> glyphs, Span<float> widths, Span<SKRect> bounds)
    {
        var face = ManagedSkiaFontEngine.GetFace(Typeface);
        for (int i = 0; i < glyphs.Length && i < widths.Length; i++)
        {
            double ratio = face is null ? 0.5 : ManagedSkiaFontEngine.AdvanceRatio(face, glyphs[i]);
            widths[i] = (float)(Size * ratio * ScaleX);
            if (i < bounds.Length)
                bounds[i] = new SKRect(0, -Size * 0.8f, widths[i], Size * 0.2f);
        }
    }

    public float MeasureText(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var face = ManagedSkiaFontEngine.GetFace(Typeface);
        double sum = 0;
        foreach (char c in text)
        {
            ushort gid = face is null ? (ushort)0 : ManagedSkiaFontEngine.GlyphIndex(face, c);
            sum += face is null ? 0.5 : ManagedSkiaFontEngine.AdvanceRatio(face, gid);
        }
        return (float)(sum * Size * ScaleX);
    }

    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>SKPaint 兼容壳：承载颜色/描边/字体/着色器/虚线状态。</summary>
public sealed class SKPaint : IDisposable
{
    public SKColor Color { get; set; } = SKColor.Black;
    public SKPaintStyle Style { get; set; } = SKPaintStyle.Fill;
    public float StrokeWidth { get; set; } = 1f;
    public SKStrokeCap StrokeCap { get; set; } = SKStrokeCap.Butt;
    public SKStrokeJoin StrokeJoin { get; set; } = SKStrokeJoin.Miter;
    public SKShader? Shader { get; set; }
    public SKPathEffect? PathEffect { get; set; }
    public SKTypeface Typeface { get; set; } = SKTypeface.Default;
    public float TextSize { get; set; } = 12f;
    public float TextScaleX { get; set; } = 1f;
    public SKTextAlign TextAlign { get; set; } = SKTextAlign.Left;
    public SKFilterQuality FilterQuality { get; set; } = SKFilterQuality.None;
    public bool AntiAlias { get; set; } = true;
    /// <summary>SkiaSharp 命名别名。</summary>
    public bool IsAntialias { get => AntiAlias; set => AntiAlias = value; }

    private SKFont Font => new(Typeface, TextSize, TextScaleX, 0);

    public float MeasureText(string text) => Font.MeasureText(text);

    public void GetFontMetrics(out SKFontMetrics metrics)
    {
        // 纯托管近似：字体 ascender/descender 与渲染基线一致即可，直接按字号取常用比例。
        // 精确 hhea 读取由底层字形轮廓引擎负责，此处仅对齐文本垂直居中的视觉位置。
        float asc = TextSize * 0.8f, desc = TextSize * 0.2f;
        metrics = new SKFontMetrics { Ascent = -asc, Descent = desc, CapHeight = asc, XHeight = asc * 0.7f };
    }

    public bool GetFillPath(SKPath path, SKPath dest) => path.GetFillPath(this, dest);

    public void Dispose() { GC.SuppressFinalize(this); }
}

public readonly record struct SKFontMetrics(float Ascent, float Descent, float CapHeight, float XHeight)
{
    public float Top => Ascent;
    public float Bottom => Descent;
}
