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
        var transforms = text.GetCGTransforms();
        if (transforms.Count == 0) return null;

        int total = 0;
        var ends = new int[codeLengths.Count];
        for (int i = 0; i < codeLengths.Count; i++)
        {
            total += Math.Max(0, codeLengths[i]);
            ends[i] = total;
        }
        if (total == 0) return null;

        // 按 CodePosition 稳定排序；缺失视为 0（Java 兼容非法情况）
        var sorted = transforms
            .Select((t, idx) => (Index: idx, Pos: t.CodePosition ?? 0, T: t))
            .OrderBy(x => x.Pos).ThenBy(x => x.Index)
            .ToList();

        var byStart = new Dictionary<int, Rule>();
        int previous = 0, boundary = 0;
        foreach (var item in sorted)
        {
            int start = item.Pos;
            int count = item.T.CodeCount;
            if (start < previous || count <= 0 || start >= total || count > total - start)
                return null; // 非法字符区间

            int end = start + count;
            while (boundary < ends.Length && ends[boundary] <= start) boundary++;
            if (boundary >= ends.Length || end > ends[boundary])
                return null; // 映射跨越 TextCode

            var array = item.T.Glyphs;
            if (array is null) return null;
            var raw = array.ToDoubleArray();
            if (raw.Length == 0 || raw.Length != item.T.GlyphCount)
                return null; // GID 数量与 GlyphCount 不符

            var gids = new ushort[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                double v = raw[i];
                if (v < 0 || v != Math.Floor(v) || v > ushort.MaxValue) return null;
                if (fontGlyphCount > 0 && v >= fontGlyphCount) return null; // GID 越界
                gids[i] = (ushort)v;
            }
            // 同 CodePosition 时取最后一条（Java CGTransformMap 语义）
            byStart[start] = new Rule(start, count, gids);
            previous = end;
        }
        return byStart.Count == 0 ? null : new GlyphTransformMap(byStart, total);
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
