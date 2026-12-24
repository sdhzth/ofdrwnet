using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>
/// 纯托管 OpenType Layout 表（GSUB/GPOS）最小解析：Script/Feature/Lookup 选择 +
/// GSUB Single(1)/Ligature(4) + GPOS PairAdjustment(2) format1。用于 HarfbuzzShaper 表驱动整形。
/// </summary>
internal sealed class OpenTypeLayout
{
    private readonly byte[] _d;
    private readonly int _base;
    private readonly bool _gpos;
    private readonly List<int> _lookupOffsets = new();
    private readonly Dictionary<int, Dictionary<int, ushort>> _single = new();       // lookupIndex -> gid->gid
    private readonly Dictionary<int, Dictionary<(ushort, ushort), ushort>> _ligs = new(); // lookupIndex -> (gid1,gid2)->gid
    private readonly Dictionary<int, Dictionary<(ushort, ushort), short>> _pairs = new(); // lookupIndex -> pair -> xAdvance
    // lookupIndex -> markGid -> (markClass, anchorX, anchorY)
    private readonly Dictionary<int, Dictionary<ushort, (int Class, int X, int Y)>> _markAnchors = new();
    // lookupIndex -> (baseGid, markClass) -> (anchorX, anchorY)
    private readonly Dictionary<int, Dictionary<(ushort, int), (int X, int Y)>> _baseAnchors = new();

    public bool IsValid => _lookupOffsets.Count > 0;

    private OpenTypeLayout(byte[] d, int off, bool gpos) { _d = d; _base = off; _gpos = gpos; }

    public static OpenTypeLayout? Parse(SfntFont font, bool gpos)
    {
        string tag = gpos ? "GPOS" : "GSUB";
        if (!font.Has(tag)) return null;
        var (d, o, len) = font.Table(tag);
        if (len < 10) return null;
        var r = new OpenTypeLayout(d, o, gpos);
        int scriptOff = SfntFont.U16(d, o + 4), featureOff = SfntFont.U16(d, o + 6), lookupOff = SfntFont.U16(d, o + 8);
        if (lookupOff <= 0 || o + lookupOff + 2 > o + len) return null;
        int n = SfntFont.U16(d, o + lookupOff);
        for (int i = 0; i < n; i++) r._lookupOffsets.Add(o + lookupOff + SfntFont.U16(d, o + lookupOff + 2 + i * 2));
        if (featureOff > 0) r.ParseFeatures(o + featureOff);
        if (scriptOff > 0) r.ParseScripts(o + scriptOff);
        r.ParseLookups();
        return r;
    }

    private readonly List<int[]> _featureByIndex = new();
    private void ParseFeatures(int p)
    {
        int n = SfntFont.U16(_d, p);
        for (int i = 0; i < n; i++)
        {
            int r = p + 2 + i * 6;
            string tag = SfntFont.Ascii(_d, r, 4);
            int off = SfntFont.U16(_d, r + 4);
            int f = p + off;
            int lc = SfntFont.U16(_d, f + 2);
            var indices = Enumerable.Range(0, lc).Select(k => (int)SfntFont.U16(_d, f + 4 + k * 2)).ToArray();
            _featureByIndex.Add(indices);
            FeatureIndices[tag] = indices;
        }
    }
    public Dictionary<string, int[]> FeatureIndices { get; } = new(StringComparer.Ordinal);

    /// <summary>script tag → (langsys tag → feature 索引集合)；null langsys = DefaultLangSys。</summary>
    private readonly Dictionary<string, Dictionary<string, int[]>> _scripts = new(StringComparer.Ordinal);
    private void ParseScripts(int p)
    {
        int n = SfntFont.U16(_d, p);
        for (int i = 0; i < n; i++)
        {
            int r = p + 2 + i * 6;
            string tag = SfntFont.Ascii(_d, r, 4);
            int off = SfntFont.U16(_d, r + 4);
            int s = p + off;
            if (s + 4 > _d.Length) continue;
            var langs = new Dictionary<string, int[]>(StringComparer.Ordinal);
            int defOff = SfntFont.U16(_d, s);
            if (defOff > 0) langs[string.Empty] = ReadLangSys(s + defOff);
            int lc = SfntFont.U16(_d, s + 2);
            for (int k = 0; k < lc; k++)
            {
                int q = s + 4 + k * 6;
                langs[SfntFont.Ascii(_d, q, 4)] = ReadLangSys(s + SfntFont.U16(_d, q + 4));
            }
            _scripts[tag] = langs;
        }
    }
    private int[] ReadLangSys(int p)
    {
        if (p + 6 > _d.Length) return Array.Empty<int>();
        int n = SfntFont.U16(_d, p + 4);
        return Enumerable.Range(0, n).Select(k => (int)SfntFont.U16(_d, p + 6 + k * 2)).ToArray();
    }

    /// <summary>按 script/langsys 选择可用 lookup 索引集合；未命中回退 DFLT 再回退所有 feature。</summary>
    public HashSet<int> SelectLookups(string script, string? langsys = null)
    {
        var result = new HashSet<int>();
        Dictionary<string, int[]>? langs = null;
        if (!_scripts.TryGetValue(script, out langs) && !_scripts.TryGetValue("DFLT", out langs))
            langs = _scripts.Values.FirstOrDefault();
        if (langs is not null)
        {
            if ((string.IsNullOrEmpty(langsys) || !langs.TryGetValue(langsys!, out var fi)) && !langs.TryGetValue(string.Empty, out fi))
                fi = langs.Values.FirstOrDefault();
            if (fi is not null)
                foreach (int index in fi)
                    if (index >= 0 && index < _featureByIndex.Count)
                        {
                            // FeatureParams 为 0xFFFF 时表示整个 feature 不可用（rare）；此处按索引取 lookup。
                            foreach (int li in _featureByIndex[index]) result.Add(li);
                        }
        }
        if (result.Count == 0)
            foreach (var indices in _featureByIndex)
                foreach (int li in indices) result.Add(li);
        return result;
    }

    private void ParseLookups()
    {
        for (int i = 0; i < _lookupOffsets.Count; i++)
        {
            int p = _lookupOffsets[i];
            int type = SfntFont.U16(_d, p), flag = SfntFont.U16(_d, p + 2), count = SfntFont.U16(_d, p + 4);
            for (int k = 0; k < count; k++)
            {
                int sub = p + SfntFont.U16(_d, p + 6 + k * 2);
                int extType = type;
                // Extension lookup（GSUB/GPOS type 7）：解包真实 subtype 与偏移
                if (type == 7 && sub + 8 <= _d.Length && SfntFont.U16(_d, sub) == 1)
                { extType = SfntFont.U16(_d, sub + 2); sub += (int)SfntFont.U32(_d, sub + 4); }
                if (_gpos) { if (extType == 2) ParsePairPos(i, sub); else if (extType == 4) ParseMarkBase(i, sub); }
                else
                {
                    if (extType == 1) ParseSingle(i, sub);
                    else if (extType == 4) ParseLigature(i, sub);
                }
            }
        }
    }

    private static ushort[] Coverage(byte[] d, int p)
    {
        int fmt = SfntFont.U16(d, p), n = SfntFont.U16(d, p + 2);
        if (fmt == 1)
        {
            var r = new ushort[n];
            for (int i = 0; i < n; i++) r[i] = SfntFont.U16(d, p + 4 + i * 2);
            return r;
        }
        if (fmt == 2)
        {
            // CoverageFormat2: n = RangeRecord 数量；每条 RangeRecord 为 6 字节：
            // startGlyphID(uint16) + endGlyphID(uint16) + startCoverageIndex(uint16)。
            // 必须按 range 展开到 glyphCount，并用 startCoverageIndex 定位，不能拿 rangeCount 当 glyphCount。
            var list = new List<ushort>();
            for (int i = 0; i < n; i++)
            {
                int q = p + 4 + i * 6;
                ushort s = SfntFont.U16(d, q), e = SfntFont.U16(d, q + 2);
                int startIndex = SfntFont.U16(d, q + 4);
                while (list.Count < startIndex) list.Add(0);
                for (int c = s; c <= e; c++) list.Add((ushort)c);
            }
            return list.ToArray();
        }
        return Array.Empty<ushort>();
    }

    private void ParseSingle(int lookup, int p)
    {
        if (!_single.TryGetValue(lookup, out var map)) _single[lookup] = map = new Dictionary<int, ushort>();
        int fmt = SfntFont.U16(_d, p);
        var cov = Coverage(_d, p + SfntFont.U16(_d, p + 2));
        if (fmt == 1)
        {
            short delta = SfntFont.I16(_d, p + 4);
            foreach (var g in cov) map[g] = unchecked((ushort)(g + delta));
        }
        else if (fmt == 2)
        {
            int n = SfntFont.U16(_d, p + 4);
            for (int i = 0; i < n && i < cov.Length; i++) map[cov[i]] = SfntFont.U16(_d, p + 6 + i * 2);
        }
    }

    private void ParseLigature(int lookup, int p)
    {
        if (!_ligs.TryGetValue(lookup, out var map)) _ligs[lookup] = map = new Dictionary<(ushort, ushort), ushort>();
        if (SfntFont.U16(_d, p) != 1) return;
        var cov = Coverage(_d, p + SfntFont.U16(_d, p + 2));
        int n = SfntFont.U16(_d, p + 4);
        for (int i = 0; i < n && i < cov.Length; i++)
        {
            int set = p + SfntFont.U16(_d, p + 6 + i * 2);
            int cnt = SfntFont.U16(_d, set);
            for (int j = 0; j < cnt; j++)
            {
                int q = set + 2 + SfntFont.U16(_d, set + 2 + j * 2);
                ushort ligGid = SfntFont.U16(_d, q), compCount = SfntFont.U16(_d, q + 2);
                if (compCount == 2) map[(cov[i], SfntFont.U16(_d, q + 4))] = ligGid;
            }
        }
    }

    private void ParsePairPos(int lookup, int p)
    {
        if (!_pairs.TryGetValue(lookup, out var map)) _pairs[lookup] = map = new Dictionary<(ushort, ushort), short>();
        int fmt = SfntFont.U16(_d, p);
        if (fmt != 1) return;
        int f1 = SfntFont.U16(_d, p + 6), f2 = SfntFont.U16(_d, p + 8);
        if ((f1 & 1) == 0) return; // 只取 XAdvance 存在的 pair
        var cov = Coverage(_d, p + SfntFont.U16(_d, p + 4));
        int n = SfntFont.U16(_d, p + 10);
        for (int i = 0; i < n && i < cov.Length; i++)
        {
            int set = p + SfntFont.U16(_d, p + 12 + i * 2);
            int cnt = SfntFont.U16(_d, set);
            int q = set + 2;
            for (int j = 0; j < cnt; j++, q += 2 + ((f1 & 1) == 1 ? 2 : 0) + ((f2 & 1) == 1 ? 2 : 0))
            {
                ushort g2 = SfntFont.U16(_d, q);
                short adv = f1 != 0 ? SfntFont.I16(_d, q + 2) : (short)0;
                map[(cov[i], g2)] = adv;
            }
        }
    }

    /// <summary>GPOS MarkBaseAttachment format1：markCoverage/markClass/anchor + baseCoverage/baseAnchor。</summary>
    private void ParseMarkBase(int lookup, int p)
    {
        if (SfntFont.U16(_d, p) != 1 || p + 12 > _d.Length) return;
        var markCov = Coverage(_d, p + SfntFont.U16(_d, p + 2));
        var baseCov = Coverage(_d, p + SfntFont.U16(_d, p + 4));
        int markClassCount = SfntFont.U16(_d, p + 6);
        int markArray = p + SfntFont.U16(_d, p + 8);
        int baseArray = p + SfntFont.U16(_d, p + 10);
        if (!_markAnchors.TryGetValue(lookup, out var marks)) _markAnchors[lookup] = marks = new Dictionary<ushort, (int, int, int)>();
        if (!_baseAnchors.TryGetValue(lookup, out var bases)) _baseAnchors[lookup] = bases = new Dictionary<(ushort, int), (int, int)>();
        // MarkArray
        int mc = SfntFont.U16(_d, markArray);
        for (int i = 0; i < mc && i < markCov.Length; i++)
        {
            int r = markArray + 2 + i * 4;
            int markClass = SfntFont.U16(_d, r);
            var (ax, ay) = ReadAnchor(markArray + SfntFont.U16(_d, r + 2));
            marks[markCov[i]] = (markClass, ax, ay);
        }
        // BaseArray：每个 base 有 markClassCount 个 anchor offset
        int bc = SfntFont.U16(_d, baseArray);
        for (int i = 0; i < bc && i < baseCov.Length; i++)
        {
            int r = baseArray + 2 + i * 2 * markClassCount;
            for (int c = 0; c < markClassCount; c++)
            {
                int anchorPos = baseArray + SfntFont.U16(_d, r + c * 2);
                bases[(baseCov[i], c)] = ReadAnchor(anchorPos);
            }
        }
    }
    private (int X, int Y) ReadAnchor(int p)
    {
        // Anchor 表：uint16 format + int16 x + int16 y（format 2/3 后面还有 device offsets）
        if (p + 6 > _d.Length) return (0, 0);
        return (SfntFont.I16(_d, p + 2), SfntFont.I16(_d, p + 4));
    }

    /// <summary>该 gid 是否为 GPOS mark（任意 lookup 的 markCoverage）。</summary>
    public bool IsMark(ushort gid, IReadOnlySet<int>? allowed = null)
    {
        foreach (var kv in _markAnchors)
        {
            if (allowed is not null && !allowed.Contains(kv.Key)) continue;
            if (kv.Value.ContainsKey(gid)) return true;
        }
        return false;
    }

    /// <summary>按 feature tag 查 mark 相对 base 的锚点位置偏移（相对 base 原点）。</summary>
    public bool TryMarkBase(string feature, ushort markGid, ushort baseGid, out int dx, out int dy, IReadOnlySet<int>? allowed = null)
    {
        dx = dy = 0;
        if (!FeatureIndices.TryGetValue(feature, out var indices)) return false;
        foreach (int li in indices)
        {
            if (allowed is not null && !allowed.Contains(li)) continue;
            if (!_markAnchors.TryGetValue(li, out var marks) || !marks.TryGetValue(markGid, out var m)) continue;
            if (!_baseAnchors.TryGetValue(li, out var bases) || !bases.TryGetValue((baseGid, m.Class), out var b)) continue;
            dx = b.X - m.X; dy = b.Y - m.Y;
            return true;
        }
        return false;
    }

    /// <summary>按 feature tag 取 GSUB single 映射（用于简单替换）。</summary>
    public bool TrySingle(string feature, ushort gid, out ushort result, IReadOnlySet<int>? allowed = null)
    {
        result = gid;
        if (!FeatureIndices.TryGetValue(feature, out var indices)) return false;
        foreach (int li in indices) if ((allowed is null || allowed.Contains(li)) && _single.TryGetValue(li, out var m) && m.TryGetValue(gid, out var g)) { result = g; return true; }
        return false;
    }
    /// <summary>按 feature tag 查二字连字（ligature）。</summary>
    public bool TryLigature(string feature, ushort a, ushort b, out ushort result, IReadOnlySet<int>? allowed = null)
    {
        result = 0;
        if (!FeatureIndices.TryGetValue(feature, out var indices)) return false;
        foreach (int li in indices) if ((allowed is null || allowed.Contains(li)) && _ligs.TryGetValue(li, out var m) && m.TryGetValue((a, b), out var g)) { result = g; return true; }
        return false;
    }
    /// <summary>按 feature tag 查字距对 XAdvance 调整。</summary>
    public bool TryPairAdjustment(string feature, ushort a, ushort b, out short advance, IReadOnlySet<int>? allowed = null)
    {
        advance = 0;
        if (!FeatureIndices.TryGetValue(feature, out var indices)) return false;
        foreach (int li in indices) if ((allowed is null || allowed.Contains(li)) && _pairs.TryGetValue(li, out var m) && m.TryGetValue((a, b), out var v)) { advance = v; return true; }
        return false;
    }
}
