using System.Collections.Generic;
using NetOfd.Core.Rendering;
using NetOfd.Converter.ManagedSkia;

namespace NetOfd.Converter;

/// <summary>
/// 内置字体后端：用 SkiaSharp 的 cmap 解析与字形轮廓 API 把文本转为真实字形路径
/// （对应 Go FontBackend）。只依赖 SkiaSharp 的跨平台字形 API，不绑定特定版本（2.88.8+ 通用）。
/// <para>
/// 字形轮廓局部坐标单位与请求的 sizeMm 一致；调用方把它作为 mm 放进 RasterCommand.Path，
/// 再由 cmd.Transform 的 ppm 缩放换算为像素，与光栅路径几何同源。
/// </para>
/// </summary>
public sealed class SkiaFontBackend : IFontBackend
{
    public string Name => RenderBackendNames.Default;

    private readonly bool _textAsPath;
    public SkiaFontBackend(bool textAsPath = true) => _textAsPath = textAsPath;

    public GlyphRun? Shape(FontKey key, string text, double sizeMm)
    {
        if (string.IsNullOrEmpty(text) || sizeMm <= 0) return null;
        using var typeface = ResolveTypeface(key);
        if (typeface is null) return null;
        using var font = new SKFont(typeface, (float)sizeMm);
        var ids = new ushort[text.Length];
        font.GetGlyphs(text, ids);
        if (ids.Length == 0) return null;
        var advances = new float[ids.Length];
        var bounds = new SKRect[ids.Length];
        font.GetGlyphWidths(ids.AsSpan(), advances.AsSpan(), bounds.AsSpan());

        var glyphs = new List<GlyphOutline>(ids.Length);
        for (int i = 0; i < ids.Length; i++)
        {
            // 空白字符无轮廓但保留推进
            var path = ids[i] == 0 ? null : font.GetGlyphPath(ids[i]);
            var segs = path is null ? new List<RasterSegment>() : FromSkPath(path);
            path?.Dispose();
            glyphs.Add(new GlyphOutline(segs, advances[i], ids[i]));
        }
        return new GlyphRun(glyphs);
    }

    private static SKTypeface? ResolveTypeface(FontKey key)
    {
        string family = key.Family ?? string.Empty;
        if (family.Equals("Sans", System.StringComparison.OrdinalIgnoreCase))
            return EmbeddedSkiaFonts.Sans;
        if (family.Equals("Serif", System.StringComparison.OrdinalIgnoreCase))
            return EmbeddedSkiaFonts.Serif;
        var weight = key.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        var slant = key.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
        var skStyle = new SKFontStyle(weight, SKFontStyleWidth.Normal, slant);
        if (!string.IsNullOrWhiteSpace(family))
        {
            var found = SKTypeface.FromFamilyName(family, skStyle);
            if (found is not null) return found;
        }
        // 族不存在时兜底内置开源中文字体（避免方块/缺字），与 OfdFontCache 的中文兜底策略一致
        return EmbeddedSkiaFonts.ForSerif(key.Family?.Contains("Serif", System.StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>把 SKPath 的 verbs/points 无损转换为后端无关 RasterSegment（Conic 细分为 Quad）。</summary>
    internal static IReadOnlyList<RasterSegment> FromSkPath(SKPath path)
    {
        var segments = new List<RasterSegment>();
        using var it = path.CreateIterator(forceClose: false);
        var pts = new SKPoint[4];
        SKPathVerb verb;
        while ((verb = it.Next(pts)) != SKPathVerb.Done)
        {
            switch (verb)
            {
                case SKPathVerb.Move:
                    segments.Add(new RasterSegment(RasterVerb.Move, P(pts[0]))); break;
                case SKPathVerb.Line:
                    segments.Add(new RasterSegment(RasterVerb.Line, P(pts[1]))); break;
                case SKPathVerb.Quad:
                    segments.Add(new RasterSegment(RasterVerb.Quad, P(pts[2]), P(pts[1]))); break;
                case SKPathVerb.Cubic:
                    segments.Add(new RasterSegment(RasterVerb.Cubic, P(pts[3]), P(pts[1]), P(pts[2]))); break;
                case SKPathVerb.Conic:
                {
                    float weight = it.ConicWeight();
                    // 结果是「起点 + 每段(控制点, 终点)」的扁平点集：1 + 2*n
                    var quads = SKPath.ConvertConicToQuads(pts[0], pts[1], pts[2], weight, pow2: 3);
                    for (int j = 1; j + 1 < quads.Length; j += 2)
                        segments.Add(new RasterSegment(RasterVerb.Quad, P(quads[j + 1]), P(quads[j])));
                    break;
                }
                case SKPathVerb.Close:
                    segments.Add(new RasterSegment(RasterVerb.Close, default)); break;
            }
        }
        return segments;
    }

    private static RasterPoint P(SKPoint p) => new(p.X, p.Y);
}
