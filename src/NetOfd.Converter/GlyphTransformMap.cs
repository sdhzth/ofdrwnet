using System.Xml.Linq;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Text;

namespace NetOfd.Converter;

/// <summary>
/// CGTransform 显式字形映射：把 <see cref="CTText"/> 的全部字形变换按 CodePosition 排序、校验，
/// 提供"全局字符偏移 → 显式 GID 序列"查询。
/// <para>
/// 对齐 Java <c>CGTransformMap</c>（按位置排序、同位置取最后一条）与 Go
/// <c>validateTextGlyphs</c>（区间/跨 TextCode/GID 数/越界校验）。
/// 任何非法输入一律返回 <c>null</c>，由渲染器安全回退到 Unicode cmap 路径。
/// </para>
/// </summary>
internal sealed class GlyphTransformMap
{
    private sealed class Rule(int start, int codeCount, ushort[] gids)
    {
        public readonly int Start = start;
        public readonly int CodeCount = codeCount;
        public readonly ushort[] Gids = gids;
    }

    private readonly Dictionary<int, Rule> _byStart;
    private readonly int _total;

    private GlyphTransformMap(Dictionary<int, Rule> byStart, int total)
    {
        _byStart = byStart;
        _total = total;
    }

    /// <summary>
    /// 构造并校验映射。<paramref name="codeLengths"/> 为各 TextCode 去除换行后的字符数（用于跨码校验）。
    /// <paramref name="fontGlyphCount"/> 为当前字体可用字形数；≤0 表示无法校验越界（跳过该项）。
    /// </summary>
    public static GlyphTransformMap? TryCreate(CTText text, IReadOnlyList<int> codeLengths, int fontGlyphCount)
    {
        // 热路径：直接扫描 CGTransform 子元素，避免每个文字图元都构造 List<CT_CGTransform> 包装器。
        XElement? singleEl = null;
        int transformCount = 0;
        foreach (var e in text.Element.Elements())
        {
            if (e.Name.LocalName != "CGTransform") continue;
            transformCount++;
            if (transformCount == 1) singleEl = e;
            else break;
        }
        if (transformCount == 0) return null;

        int total = 0;
        var ends = new int[codeLengths.Count];
        for (int i = 0; i < codeLengths.Count; i++)
        {
            total += Math.Max(0, codeLengths[i]);
            ends[i] = total;
        }
        if (total == 0) return null;

        // 热路径：绝大多数文本只有一条 CGTransform（PDF 转 OFD 的逐字轮廓字即如此）。
        // 原实现对单元素也走 LINQ Select/OrderBy/ToList + 字典建表，每个文字图元都分配多处；
        // 单条映射无需排序，直接校验后构造（语义与排序路径完全一致）。
        if (transformCount == 1)
        {
            // 最快路径：单条映射 + 单字形（Glyphs 只有一 token）完全在 XElement 上解析，
            // 不构造 CT_CGTransform / STArray / List<double>。多字形或非常规格式回退通用路径。
            if (TryFastSingleGlyph(singleEl!, ends, total, fontGlyphCount, out var fastRule))
                return fastRule is null ? null
                    : new GlyphTransformMap(new Dictionary<int, Rule>(1) { [fastRule.Start] = fastRule }, total);
            var t1 = new CT_CGTransform(singleEl!);
            var rule = BuildRule(t1, t1.CodePosition ?? 0, ends, total, fontGlyphCount);
            if (rule is null) return null;
            return new GlyphTransformMap(new Dictionary<int, Rule>(1) { [rule.Start] = rule }, total);
        }

        // 多条映射：按 CodePosition 稳定排序；缺失视为 0（Java 兼容非法情况）
        var transforms = text.GetCGTransforms();
        var sorted = transforms
            .Select((t, idx) => (Index: idx, Pos: t.CodePosition ?? 0, T: t))
            .OrderBy(x => x.Pos).ThenBy(x => x.Index)
            .ToList();

        var byStart = new Dictionary<int, Rule>();
        int previous = 0;
        foreach (var item in sorted)
        {
            if (item.Pos < previous) return null; // 非法字符区间（回退）
            var rule = BuildRule(item.T, item.Pos, ends, total, fontGlyphCount);
            if (rule is null) return null;
            // 同 CodePosition 时取最后一条（Java CGTransformMap 语义）
            byStart[rule.Start] = rule;
            previous = rule.Start + rule.CodeCount;
        }
        return byStart.Count == 0 ? null : new GlyphTransformMap(byStart, total);
    }

    /// <summary>
    /// 单条映射 + 单字形快速解析：返回 true 表示已处理（rule 为 null 表示非法输入应整体回退）；
    /// 返回 false 表示格式不符合快速路径（多字形/含空格等），由调用方走通用解析。
    /// </summary>
    private static bool TryFastSingleGlyph(XElement el, int[] ends, int total, int fontGlyphCount, out Rule? rule)
    {
        rule = null;
        string? glyphText = null;
        foreach (var c in el.Elements())
        {
            if (c.Name.LocalName == "Glyphs") { glyphText = c.Value; break; }
        }
        if (string.IsNullOrWhiteSpace(glyphText)) return true; // Glyphs 缺失：与原逻辑一致返回 null
        var token = glyphText.Trim();
        if (token.IndexOfAny(new[] { ' ', '\t', '\r', '\n' }) >= 0) return false; // 多字形：回退通用路径

        int start = ReadIntAttr(el, "CodePosition", 0);
        int count = ReadIntAttr(el, "CodeCount", 1);
        int glyphCount = ReadIntAttr(el, "GlyphCount", 1);
        if (glyphCount != 1) return false; // 声明多字形但只给一个 token：交给通用路径判定

        if (count <= 0 || start < 0 || start >= total || count > total - start) return true;
        int end = start + count;
        int ei = ends.Length == 0 ? -1 : SpanEndIndex(ends, start);
        if (ei < 0 || end > ends[ei]) return true;

        double v = STBase.ToDouble(token);
        if (v < 0 || v != Math.Floor(v) || v > ushort.MaxValue) return true;
        if (fontGlyphCount > 0 && v >= fontGlyphCount) return true;
        rule = new Rule(start, count, new[] { (ushort)v });
        return true;
    }

    private static int SpanEndIndex(int[] ends, int start)
    {
        int lo = 0, hi = ends.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (ends[mid] <= start) lo = mid + 1;
            else hi = mid;
        }
        return ends[lo] <= start ? -1 : lo;
    }

    private static int ReadIntAttr(XElement el, string name, int fallback)
    {
        string? v = null;
        foreach (var a in el.Attributes())
            if (a.Name.LocalName == name) { v = a.Value; break; }
        if (string.IsNullOrWhiteSpace(v)) return fallback;
        return (int)STBase.ToDouble(v!);
    }

    /// <summary>校验并构造单条映射规则；非法返回 null（与历史回退语义一致）。</summary>
    private static Rule? BuildRule(CT_CGTransform t, int start, int[] ends, int total, int fontGlyphCount)
    {
        int count = t.CodeCount;
        if (count <= 0 || start < 0 || start >= total || count > total - start)
            return null; // 非法字符区间

        // 二分定位该起点所属 TextCode（codeLengths 单调累加），替代逐条从头扫描
        int end = start + count;
        int lo = 0, hi = ends.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (ends[mid] <= start) lo = mid + 1;
            else hi = mid;
        }
        if (ends.Length == 0 || ends[lo] <= start || end > ends[lo])
            return null; // 映射跨越 TextCode

        var array = t.Glyphs;
        if (array is null) return null;
        var raw = array.ToDoubleArray();
        if (raw.Length == 0 || raw.Length != t.GlyphCount)
            return null; // GID 数量与 GlyphCount 不符

        var gids = new ushort[raw.Length];
        for (int i = 0; i < raw.Length; i++)
        {
            double v = raw[i];
            if (v < 0 || v != Math.Floor(v) || v > ushort.MaxValue) return null;
            if (fontGlyphCount > 0 && v >= fontGlyphCount) return null; // GID 越界
            gids[i] = (ushort)v;
        }
        return new Rule(start, count, gids);
    }

    /// <summary>区间 [globalStart, globalStart+length) 内是否存在显式映射。</summary>
    public bool Covers(int globalStart, int length)
    {
        for (int i = 0; i < length; i++)
            if (_byStart.ContainsKey(globalStart + i)) return true;
        return false;
    }

    /// <summary>按全局字符偏移取显式 GID 序列（未命中返回 false）。</summary>
    public bool TryGet(int globalOffset, out ushort[] gids, out int codeCount)
    {
        if (_byStart.TryGetValue(globalOffset, out var rule))
        {
            gids = rule.Gids;
            codeCount = rule.CodeCount;
            return true;
        }
        gids = Array.Empty<ushort>();
        codeCount = 0;
        return false;
    }

    /// <summary>文档总字符数（校验用）。</summary>
    public int TotalChars => _total;
}
