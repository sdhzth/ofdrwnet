using NetOfd.Core.Rendering;
using NetOfd.Font.Managed;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>
/// 纯托管字体引擎：SKFont/SKPaint 共用的 cmap + glyf/CFF 轮廓解析。
/// 与 <see cref="ManagedFontBackend"/> 同源（相同字体定位顺序、相同 y 翻转），
/// 只是输出 Skia 兼容的 SKPath / 像素推进宽度。
/// </summary>
internal sealed class ManagedSkiaFontEngine
{
    internal sealed class Face
    {
        public SfntFont Font = null!;
        public CmapTable Cmap = null!;
        public IGlyphSource Outline = null!;
        public bool IsCff;
        public double UnitsPerEm;
    }

    private static readonly Dictionary<string, Face?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Sync = new();

    public static Face? GetFace(SKTypeface? typeface)
    {
        string key = typeface?.FamilyName ?? "Sans";
        // 整个解析过程持锁：避免并发测试/渲染时重复解析 17MB TTC，
        // 并防止 Dictionary 无锁写入导致的静默缓存损坏。
        lock (Sync)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            byte[]? data = typeface?.FontBytes ?? FindFont(key);
            Face? face = null;
            if (data is not null)
            {
                try
                {
                    var font = SfntFont.Parse(data);
                    var cmap = CmapTable.Parse(font);
                    bool isCff = font.Has("CFF ") || font.Has("CFF2");
                    face = new Face
                    {
                        Font = font,
                        Cmap = cmap,
                        Outline = font.IsTrueType && !font.Has("CFF2")
                            ? new GlyfOutliner(font)
                            : new CffOutliner(font, cmap, font.Has("CFF2") ? new Dictionary<string, double>() : null),
                        IsCff = isCff,
                        UnitsPerEm = font.UnitsPerEm > 0 ? font.UnitsPerEm : 1000
                    };
                }
                catch
                {
                    face = null;
                }
            }
            Cache[key] = face;
            return face;
        }
    }

    private static byte[]? FindFont(string family)
    {
        if (string.IsNullOrWhiteSpace(family) ||
            family.Equals("Sans", StringComparison.OrdinalIgnoreCase) ||
            family.Equals("Serif", StringComparison.OrdinalIgnoreCase))
            return NetOfd.Font.EmbeddedFonts.ForSerifBytes(family.Equals("Serif", StringComparison.OrdinalIgnoreCase));

        foreach (var dir in new[]
        {
            Environment.GetEnvironmentVariable("NETOFD_FONTS"),
            Path.Combine(AppContext.BaseDirectory, "fonts"),
            OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts") : null,
            OperatingSystem.IsLinux() ? "/usr/share/fonts" : null,
            OperatingSystem.IsMacOS() ? "/Library/Fonts" : null
        })
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            foreach (var name in CandidateNames(family))
            {
                string path = Path.Combine(dir, name);
                if (File.Exists(path)) return File.ReadAllBytes(path);
            }
        }
        return NetOfd.Font.EmbeddedFonts.SansBytes;
    }

    private static IEnumerable<string> CandidateNames(string family)
    {
        switch (family)
        {
            case "宋体": case "SimSun": yield return "simsun.ttc"; yield return "simsunb.ttf"; break;
            case "黑体": case "SimHei": yield return "simhei.ttf"; break;
            case "楷体": case "KaiTi": yield return "simkai.ttf"; break;
            case "仿宋": case "FangSong": yield return "simfang.ttf"; break;
        }
        yield return family + ".ttf";
        yield return family + ".otf";
        yield return family.Replace(" ", string.Empty) + ".ttf";
        yield return family.Replace(" ", string.Empty) + ".otf";
    }

    public static ushort GlyphIndex(Face face, string text)
        => string.IsNullOrEmpty(text) ? (ushort)0 : face.Cmap.GlyphIndex(text[0]);

    public static SKPath? GetGlyphPath(SKTypeface? typeface, ushort gid, float size)
    {
        var face = GetFace(typeface);
        if (face is null) return null;
        try
        {
            var glyph = face.Outline.GetGlyph(gid);
            double scale = size > 0 ? size / face.UnitsPerEm : 1.0;
            var segs = face.IsCff
                ? ManagedFontBackend.ToSegmentsCff(glyph.Points, glyph.ContourEnds)
                : ManagedFontBackend.ToSegments(glyph.Points, glyph.ContourEnds);
            var path = new SKPath();
            foreach (var s in segs)
            {
                var e = F(Flip(Scale(s.End, scale)));
                var c1 = F(Flip(Scale(s.Control1, scale)));
                var c2 = F(Flip(Scale(s.Control2, scale)));
                switch (s.Verb)
                {
                    case RasterVerb.Move: path.MoveTo(e.X, e.Y); break;
                    case RasterVerb.Line: path.LineTo(e.X, e.Y); break;
                    case RasterVerb.Quad: path.QuadTo(c1.X, c1.Y, e.X, e.Y); break;
                    case RasterVerb.Cubic: path.CubicTo(c1.X, c1.Y, c2.X, c2.Y, e.X, e.Y); break;
                    case RasterVerb.Close: path.Close(); break;
                }
            }
            return path;
        }
        catch
        {
            return null;
        }
    }

    public static double AdvanceRatio(Face face, ushort gid)
    {
        try
        {
            var g = face.Outline.GetGlyph(gid);
            return g.Advance > 0 ? g.Advance / face.UnitsPerEm : 0.5;
        }
        catch
        {
            return 0.5;
        }
    }

    private static RasterPoint Scale(RasterPoint p, double s) => new(p.X * s, p.Y * s);
    private static RasterPoint Flip(RasterPoint p) => new(p.X, -p.Y);
    private static SKPoint F(RasterPoint p) => new((float)p.X, (float)p.Y);
}
