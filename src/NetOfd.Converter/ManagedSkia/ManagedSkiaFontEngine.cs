using NetOfd.Core.Rendering;
using NetOfd.Font;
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

        // 字形轮廓解析缓存：按 GID 缓存不可变 ManagedGlyph，
        // 避免同一字形在不同字号 / 不同页面 / 不同 OFD 文档中重复执行 glyf/CFF 解释器。
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, ManagedGlyph> _glyphs = new();
        public ManagedGlyph GetGlyphCached(ushort gid)
        {
            if (_glyphs.TryGetValue(gid, out var cached)) return cached;
            return _glyphs.GetOrAdd(gid, static (g, self) => self.Outline.GetGlyph(g), this);
        }

        // 推进宽度缓存（GetGlyphCached + 除法结果）；MeasureText/GetGlyphWidths 每个字形都会查。
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, double> _advances = new();
        public double GetAdvanceRatio(ushort gid)
        {
            if (_advances.TryGetValue(gid, out var ratio)) return ratio;
            try
            {
                var g = GetGlyphCached(gid);
                ratio = g.Advance > 0 ? g.Advance / UnitsPerEm : 0.5;
            }
            catch { ratio = 0.5; }
            _advances[gid] = ratio;
            return ratio;
        }

        // 按字号缩放后的字形段缓存（字形局部坐标，y 向下）：位图/录制路径里每个字形都会请求，
        // 原实现每次 new SKPath 并逐段 Scale/Flip；现在直接复用段列表，交给画布一次性
        // 变换到像素坐标（SKCanvas.DrawGlyph），省掉中间 SKPath 分配与一次拷贝。
        // 段列表只读共享（调用方仅变换/绘制，不修改），按 (Gid, Size) 缓存。
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(ushort Gid, float Size), IReadOnlyList<RasterSegment>> _sizedSegs = new();
        public IReadOnlyList<RasterSegment> GetSizedSegments(ushort gid, float size)
        {
            // 此前超过 8192 直接 Clear，会导致下一页全量重建造成 record 阶段抖动；
            // 改为按条目预算淘汰最旧项，缓存命中率与内存都更稳定。
            if (_sizedSegs.Count >= 8192)
            {
                foreach (var key in _sizedSegs.Keys)
                    if (_sizedSegs.TryRemove(key, out _)) break;
            }
            return _sizedSegs.GetOrAdd((gid, size), static (key, self) => BuildSizedSegments(self, key.Gid, key.Size), this);
        }

        // 单位尺寸 Bézier 段缓存：ToSegments/ToSegmentsCff 输出与字号无关，
        // 缓存后 GetGlyphPath 只需按字号做原有 Flip/Scale/F(float) 缩放，
        // 浮点运算顺序完全不变 → SVG 输出逐字节一致。
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, IReadOnlyList<RasterSegment>> _unitSegments = new();
        public IReadOnlyList<RasterSegment> GetUnitSegmentsCached(ushort gid)
            => _unitSegments.GetOrAdd(gid, static (g, self) =>
            {
                var glyph = self.GetGlyphCached(g);
                return self.IsCff
                    ? ManagedFontBackend.ToSegmentsCff(glyph.Points, glyph.ContourEnds)
                    : ManagedFontBackend.ToSegments(glyph.Points, glyph.ContourEnds);
            }, this);
    }

    private static readonly Dictionary<(string Family, long FontId), Face?> Cache = new();
    private static readonly object Sync = new();

    public static Face? GetFace(SKTypeface? typeface)
    {
        // 热路径快速出口：Typeface 实例上直接缓存解析结果（原实现每次调用都
        // ToLowerInvariant 分配 + lock + 字典查找，每个字形绘制都会走一次）。
        if (typeface is not null && typeface.FaceResolved) return typeface.FaceCache;
        // 内嵌字体按字节身份隔离：不同 OFD（或同一 OFD 内）可能存在多份 FamilyName
        // 相同但 cmap/轮廓不同的字体（如 intro.ofd 的 3 份 HelveticaNeue），
        // 仅按 FamilyName 缓存会让后加载的字体复用先加载字体的 cmap 与轮廓。
        string family = typeface?.FamilyName ?? "Sans";
        var key = (family.ToLowerInvariant(), typeface?.FontId ?? 0);
        // 整个解析过程持锁：避免并发测试/渲染时重复解析 17MB TTC，
        // 并防止 Dictionary 无锁写入导致的静默缓存损坏。
        lock (Sync)
        {
            if (Cache.TryGetValue(key, out var cached)) return cached;
            byte[]? data = typeface?.FontBytes ?? FindFont(family);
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
            if (typeface is not null)
            {
                typeface.SetFaceCache(face);
                typeface.FaceResolved = true;
            }
            return face;
        }
    }

    private static byte[]? FindFont(string family)
    {
        if (string.IsNullOrWhiteSpace(family) ||
            family.Equals("Sans", StringComparison.OrdinalIgnoreCase) ||
            family.Equals("Serif", StringComparison.OrdinalIgnoreCase))
            return NetOfd.Font.EmbeddedFonts.ForSerifBytes(family.Equals("Serif", StringComparison.OrdinalIgnoreCase));

        // 1) 先按文件名候选在全部搜索目录（递归，含 Linux XDG ~/.local/share/fonts、
        //    ~/.fonts、/usr/share/fonts 子目录）定位；2) 再按字体内部 name 表族名定位。
        string? found = SystemFontIndex.Find(family, CandidateNames(family));
        if (found is not null)
        {
            try { return File.ReadAllBytes(found); }
            catch { /* 读取失败：继续兜底 */ }
        }
        // 3) 兜底：各平台常见中文字体文件名 → 4) 内置思源黑体
        foreach (var name in new[] { "NotoSansCJKsc-Regular.otf", "NotoSansSC-VF.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf", "Arial.ttf" })
        {
            string? path = SystemFontIndex.FindByFileName(name);
            if (path is null) continue;
            try { return File.ReadAllBytes(path); }
            catch { }
        }
        return NetOfd.Font.EmbeddedFonts.SansBytes;
    }

    internal static IEnumerable<string> CandidateNames(string family)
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

    public static ushort GlyphIndex(Face face, char c) => face.Cmap.GlyphIndex(c);

    public static SKPath? GetGlyphPath(SKTypeface? typeface, ushort gid, float size)
    {
        var face = GetFace(typeface);
        if (face is null) return null;
        var segs = face.GetSizedSegments(gid, size);
        if (segs.Count == 0) return new SKPath();
        var path = new SKPath();
        path.AppendSegments(segs);
        return path;
    }

    private static IReadOnlyList<RasterSegment> BuildSizedSegments(Face face, ushort gid, float size)
    {
        try
        {
            double scale = size > 0 ? size / face.UnitsPerEm : 1.0;
            var segs = face.GetUnitSegmentsCached(gid);
            var result = new List<RasterSegment>(segs.Count);
            foreach (var s in segs)
            {
                var e = F(Flip(Scale(s.End, scale)));
                switch (s.Verb)
                {
                    case RasterVerb.Move:
                        result.Add(new RasterSegment(RasterVerb.Move, new RasterPoint(e.X, e.Y)));
                        break;
                    case RasterVerb.Line:
                        result.Add(new RasterSegment(RasterVerb.Line, new RasterPoint(e.X, e.Y)));
                        break;
                    case RasterVerb.Quad:
                    {
                        var c1 = F(Flip(Scale(s.Control1, scale)));
                        result.Add(new RasterSegment(RasterVerb.Quad, new RasterPoint(e.X, e.Y), new RasterPoint(c1.X, c1.Y)));
                        break;
                    }
                    case RasterVerb.Cubic:
                    {
                        var c1 = F(Flip(Scale(s.Control1, scale)));
                        var c2 = F(Flip(Scale(s.Control2, scale)));
                        result.Add(new RasterSegment(RasterVerb.Cubic, new RasterPoint(e.X, e.Y), new RasterPoint(c1.X, c1.Y), new RasterPoint(c2.X, c2.Y)));
                        break;
                    }
                    case RasterVerb.Close:
                        result.Add(new RasterSegment(RasterVerb.Close, default));
                        break;
                }
            }
            return result;
        }
        catch
        {
            return Array.Empty<RasterSegment>();
        }
    }

    public static double AdvanceRatio(Face face, ushort gid) => face.GetAdvanceRatio(gid);

    private static RasterPoint Scale(RasterPoint p, double s) => new(p.X * s, p.Y * s);
    private static RasterPoint Flip(RasterPoint p) => new(p.X, -p.Y);
    private static SKPoint F(RasterPoint p) => new((float)p.X, (float)p.Y);
}
