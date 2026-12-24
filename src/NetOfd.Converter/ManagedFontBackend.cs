using System.Reflection;
using NetOfd.Core.Rendering;
using NetOfd.Font.Managed;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管字体后端：不依赖 SkiaSharp 解析字形，直接用自研 SFNT/cmap/glyf/CFF 引擎
/// 把文本编译成真实字形轮廓（RasterSegment）。字体定位按跨平台目录优先级：
/// NETOFD_FONTS → {应用目录}/fonts/ → 各平台系统字体目录；未找到时回退内置思源 OTF。
/// </summary>
public sealed class ManagedFontBackend : IFontBackend
{
    private readonly Dictionary<string, byte[]> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FontContext> _contexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    /// <summary>按字体族缓存解析结果与字形轮廓，避免每次 Shape 重复解析 SFNT/cmap 与 glyf/CFF。</summary>
    private sealed class FontContext
    {
        public readonly SfntFont Font = null!;
        public readonly CmapTable Cmap = null!;
        public readonly IGlyphSource Outline = null!;
        public readonly bool IsCff;

        private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, ManagedGlyph> _glyphs = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, IReadOnlyList<RasterSegment>> _unitSegments = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ShapedText> _shaped = new(StringComparer.Ordinal);

        public FontContext(byte[] data)
        {
            Font = SfntFont.Parse(data);
            Cmap = CmapTable.Parse(Font);
            IsCff = Font.Has("CFF ") || Font.Has("CFF2");
            Outline = Font.IsTrueType && !Font.Has("CFF2")
                ? new GlyfOutliner(Font)
                : new CffOutliner(Font, Cmap, Font.Has("CFF2") ? new Dictionary<string, double>() : null);
        }

        public ManagedGlyph GetGlyphCached(ushort gid) => _glyphs.GetOrAdd(gid, Outline.GetGlyph);

        public IReadOnlyList<RasterSegment> GetUnitSegmentsCached(ushort gid)
            => _unitSegments.GetOrAdd(gid, static (g, self) =>
            {
                var glyph = self.GetGlyphCached(g);
                return self.IsCff
                    ? ToSegmentsCff(glyph.Points, glyph.ContourEnds)
                    : ToSegments(glyph.Points, glyph.ContourEnds);
            }, this);

        public ShapedText ShapeCached(string text)
        {
            if (_shaped.Count >= 4096) _shaped.Clear();
            return _shaped.GetOrAdd(text, static (t, self) => HarfbuzzShaper.Shape(self.Font, t), this);
        }
    }

    private FontContext? GetContext(string? family)
    {
        string key = family ?? string.Empty;
        lock (_sync)
        {
            if (_contexts.TryGetValue(key, out var cached)) return cached;
        }
        byte[]? data = FindFont(family);
        if (data is null) return null;
        lock (_sync)
        {
            if (_contexts.TryGetValue(key, out var cached)) return cached;
            try
            {
                var ctx = new FontContext(data);
                _contexts[key] = ctx;
                return ctx;
            }
            catch
            {
                return null;
            }
        }
    }

    public string Name => "managed-font";

    /// <summary>把 TrueType glyf 点（二次贝塞尔：off/on 交替，连续 off 隐含中点）转为路径段。</summary>
    internal static IReadOnlyList<RasterSegment> ToSegments(IReadOnlyList<GlyphPoint> points, IReadOnlyList<int> contourEnds)
    {
        var segs = new List<RasterSegment>();
        int start = 0;
        foreach (int end in contourEnds)
        {
            if (end < start || end >= points.Count) continue;
            AppendTrueTypeContour(segs, points, start, end);
            start = end + 1;
        }
        return segs;
    }

    private static void AppendTrueTypeContour(List<RasterSegment> segs, IReadOnlyList<GlyphPoint> pts, int start, int end)
    {
        int count = end - start + 1;
        if (count < 1) return;
        // 找到第一个 on-curve 点作为轮廓起点
        int firstOn = start;
        while (firstOn <= end && !pts[firstOn].OnCurve) firstOn++;
        if (firstOn > end) firstOn = start; // 全 off：以最后一个点为起点
        var origin = P(pts[firstOn]);
        segs.Add(new RasterSegment(RasterVerb.Move, origin));

        // 按环形顺序从 firstOn 之后走一整圈，回到 firstOn 即停。
        // 关键：off-curve 分组可能把 firstOn 当作曲线终点（next == firstOn），
        // 此时必须立即结束，不能 i = next + 1 跳到 start+1 再绕一圈，
        // 否则轮廓被重复绘制两遍，winding 翻倍 → 字形填成实心方块（simhei「医」实证）。
        int limit = firstOn;
        int visited = 0;
        int i = firstOn + 1 <= end ? firstOn + 1 : start;
        while (i != limit && visited++ < count + 1)
        {
            var cur = pts[i];
            if (cur.OnCurve)
            {
                segs.Add(new RasterSegment(RasterVerb.Line, P(cur)));
                i++;
                if (i > end) i = start;
                continue;
            }
            var off1 = cur;
            int next = i + 1; if (next > end) next = start;
            var p1 = pts[next];
            if (p1.OnCurve)
            {
                segs.Add(new RasterSegment(RasterVerb.Quad, P(p1), P(off1)));
                // 终点就是起点：轮廓闭合，直接结束（不可再 i = next+1 继续走）
                if (next == limit) break;
                i = next + 1; if (i > end) i = start;
                // 终点是轮廓最后一个 on 点：下一轮会绕回 start（可能 off），
                // 但真正应直接连回起点，故把 i 设为 limit 结束。
                if (next == end && pts[firstOn].OnCurve) break;
            }
            else
            {
                var mid = new RasterPoint((off1.X + p1.X) / 2.0, (off1.Y + p1.Y) / 2.0);
                segs.Add(new RasterSegment(RasterVerb.Quad, mid, P(off1)));
                i = next;
            }
        }
        segs.Add(new RasterSegment(RasterVerb.Close, default));
    }

    /// <summary>把 CFF 点（三次贝塞尔：2 个 off-curve 控制点 + 1 个 on-curve 终点）转为路径段。</summary>
    internal static IReadOnlyList<RasterSegment> ToSegmentsCff(IReadOnlyList<GlyphPoint> points, IReadOnlyList<int> contourEnds)
    {
        var segs = new List<RasterSegment>();
        int start = 0;
        foreach (int end in contourEnds)
        {
            if (end < start || end >= points.Count) continue;
            int i = start;
            bool started = false;
            RasterPoint last = default;
            while (i <= end)
            {
                if (ptsIsOn(points, i))
                {
                    var p = P(points[i]);
                    if (!started) { segs.Add(new RasterSegment(RasterVerb.Move, p)); started = true; }
                    else segs.Add(new RasterSegment(RasterVerb.Line, p));
                    last = p; i++;
                    continue;
                }
                // 收集连续 off 控制点，直到 on-curve 终点
                var c1 = P(points[i]);
                int j = i + 1;
                bool jOff = j <= end && !ptsIsOn(points, j);
                // CFF 常规曲线为 2 个 off 控制点 + 1 个 on 终点；
                // 仅 1 个 off 时退化为二次曲线（用 c1 同时作两个控制点）。
                RasterPoint c2 = jOff ? P(points[j]) : c1;
                int k = jOff ? j + 1 : j;
                RasterPoint dest = (k <= end && ptsIsOn(points, k)) ? P(points[k]) : c2;
                if (!started) { segs.Add(new RasterSegment(RasterVerb.Move, c1)); started = true; }
                segs.Add(new RasterSegment(RasterVerb.Cubic, dest, c1, c2));
                last = dest;
                i = (k <= end && ptsIsOn(points, k)) ? k + 1 : k;
            }
            if (started) segs.Add(new RasterSegment(RasterVerb.Close, default));
            start = end + 1;
        }
        return segs;
    }

    private static bool ptsIsOn(IReadOnlyList<GlyphPoint> pts, int i) => i >= 0 && i < pts.Count && pts[i].OnCurve;

    private static RasterPoint P(GlyphPoint p) => new(p.X, p.Y);

    public GlyphRun? Shape(FontKey key, string text, double sizeMm)
    {
        if (string.IsNullOrEmpty(text)) return new GlyphRun(Array.Empty<GlyphOutline>());
        byte[]? data = FindFont(key.Family);
        if (data is null) return null;
        try
        {
            var ctx = GetContext(key.Family);
            if (ctx is null) return null;
            double scale = sizeMm > 0 && ctx.Font.UnitsPerEm > 0 ? sizeMm / ctx.Font.UnitsPerEm : 1.0;
            var glyphs = new List<GlyphOutline>(text.Length);
            // HarfBuzz 风格整形：bidi/连字/阿拉伯 joining/kern；输出视觉顺序字形
            var shaped = ctx.ShapeCached(text);
            foreach (var sg in shaped.Glyphs)
            {
                ushort gid = sg.GlyphId;
                var g = ctx.GetGlyphCached(gid);
                var segs = ctx.GetUnitSegmentsCached(gid);
                // CFF/TTF 字形 y 向上，OFD/光栅 y 向下：缩放时一并翻转 y。
                // 基线 y=0 保持不动，升部变为负 y（页面上方），与 Skia 直绘一致。
                if (scale != 1.0 || segs.Count > 0)
                {
                    var scaled = new RasterSegment[segs.Count];
                    for (int i = 0; i < segs.Count; i++)
                    {
                        var s = segs[i];
                        scaled[i] = new RasterSegment(s.Verb, FlipY(Scale(s.End, scale)),
                            FlipY(Scale(s.Control1, scale)), FlipY(Scale(s.Control2, scale)));
                    }
                    segs = scaled;
                }
                double advance = (sg.XAdvance != 0 ? sg.XAdvance : g.Advance) * scale;
                glyphs.Add(new GlyphOutline(segs, advance, gid));
            }
            return new GlyphRun(glyphs);
        }
        catch (Exception ex)
        {
            if (Environment.GetEnvironmentVariable("NETOFD_FONT_DIAG") == "1")
                Console.Error.WriteLine($"Shape failed family={key.Family}: {ex.GetType().Name}: {ex.Message}");
            return null; // 解析失败时调用方按包围盒回退
        }
    }

    private static RasterPoint Scale(RasterPoint p, double s) => new(p.X * s, p.Y * s);
    private static RasterPoint FlipY(RasterPoint p) => new(p.X, -p.Y);

    private byte[]? FindFont(string? family)
    {
        string key = family ?? string.Empty;
        lock (_sync)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }
        // Sans/Serif/未指定：直接内置思源字体，保证 OFD 中文不缺字（与 SkiaFontBackend 兜底策略一致）
        if (string.IsNullOrWhiteSpace(family) ||
            family.Equals("Sans", StringComparison.OrdinalIgnoreCase) ||
            family.Equals("Serif", StringComparison.OrdinalIgnoreCase))
        {
            return LoadEmbedded(family?.Equals("Serif", StringComparison.OrdinalIgnoreCase) == true
                ? "NetOfd.Font.Resources.fonts.NotoSerifCJKsc-Regular.otf"
                : "NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf", key);
        }
        foreach (var dir in FontSearchDirs())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var name in CandidateNames(family))
            {
                string path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                byte[] data = File.ReadAllBytes(path);
                lock (_sync) _cache[key] = data;
                return data;
            }
        }
        // 内置兜底（思源黑体 OTF）
        return LoadEmbedded("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf", key);
    }

    private byte[]? LoadEmbedded(string resourceName, string cacheKey)
    {
        lock (_sync)
            if (_cache.TryGetValue(cacheKey, out var cached)) return cached;
        using var s = typeof(NetOfd.Font.EmbeddedFonts).Assembly.GetManifestResourceStream(resourceName);
        if (s is null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        byte[] embedded = ms.ToArray();
        lock (_sync) _cache[cacheKey] = embedded;
        return embedded;
    }

    private static IEnumerable<string> FontSearchDirs()
    {
        string? env = Environment.GetEnvironmentVariable("NETOFD_FONTS");
        if (!string.IsNullOrWhiteSpace(env)) yield return env;
        yield return Path.Combine(AppContext.BaseDirectory, "fonts");
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts");
        }
        else if (OperatingSystem.IsLinux())
        {
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Library/Fonts";
            yield return "/System/Library/Fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Fonts");
        }
    }

    private static IEnumerable<string> CandidateNames(string? family)
    {
        if (!string.IsNullOrWhiteSpace(family))
        {
            // 中文 OFD 常见字体名 → 系统文件名映射（按文件名定位，不用 GDI）。
            // 注意：用户铁律禁止映射微软雅黑/msyh.ttc；宋体/黑体/楷体等按规范名映射。
            foreach (var n in ChineseFontFiles(family))
                yield return n;
            yield return family + ".ttf";
            yield return family + ".otf";
            yield return family.Replace(" ", string.Empty) + ".ttf";
            yield return family.Replace(" ", string.Empty) + ".otf";
        }
        // 常见无衬线/衬线兜底名；Arial 不含中文，放在思源之后避免中文缺字变竖条。
        foreach (var n in new[] { "NotoSansCJKsc-Regular.otf", "NotoSansSC-VF.ttf", "DejaVuSans.ttf", "LiberationSans-Regular.ttf", "Arial.ttf" })
            yield return n;
    }

    private static IEnumerable<string> ChineseFontFiles(string family)
    {
        switch (family)
        {
            case "宋体":
            case "SimSun":
                yield return "simsun.ttc";
                yield return "simsunb.ttf";
                break;
            case "黑体":
            case "SimHei":
                yield return "simhei.ttf";
                break;
            case "楷体":
            case "KaiTi":
                yield return "simkai.ttf";
                break;
            case "仿宋":
            case "FangSong":
                yield return "simfang.ttf";
                break;
        }
    }
}

