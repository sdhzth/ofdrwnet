using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>文本方向（UAX#9 段落级简化判定结果）。</summary>
public enum TextDirection { LeftToRight, RightToLeft }

/// <summary>一个整形后的字形：GID、设计单位推进与偏移、原始字符簇索引。</summary>
public readonly record struct ShapedGlyph(ushort GlyphId, int XAdvance, int XOffset, int Cluster, int YOffset = 0);

/// <summary>整形结果：按视觉顺序排列的字形序列和段落方向。</summary>
public sealed record ShapedText(IReadOnlyList<ShapedGlyph> Glyphs, TextDirection Direction);

/// <summary>
/// 纯托管文本整形器（HarfBuzz 风格）：bidi 方向解析 + 阿拉伯语 joining 形式 + 基本连字
/// （fi/fl/ff 与 lam-alef）+ kern format0 字距。不依赖 harfbuzz/ICU/SkiaSharp；跨平台。
/// </summary>
public static class HarfbuzzShaper
{
    /// <summary>对文本整形；返回视觉顺序字形序列（设计单位 advance/offset）。</summary>
    public static ShapedText Shape(SfntFont font, string text, TextDirection? paragraphDirection = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(text);
        var cmap = CmapTable.Parse(font);
        var advances = ReadAdvances(font);
        var kern = ReadKern(font);
        var gsub = OpenTypeLayout.Parse(font, gpos: false);
        var gpos = OpenTypeLayout.Parse(font, gpos: true);
        TextDirection dir = paragraphDirection ?? DetectDirection(text);
        string script = DetectScript(text);
        var allowedGsub = gsub?.SelectLookups(script);
        var allowedGpos = gpos?.SelectLookups(script);
        string ligFeature = dir == TextDirection.RightToLeft ? "rlig" : "liga";

        var logical = new List<(uint Cp, int Index)>();
        for (int i = 0; i < text.Length; i++)
        {
            uint cp = text[i];
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            { cp = (uint)char.ConvertToUtf32(text[i], text[i + 1]); i++; }
            logical.Add((cp, logical.Count));
        }
        if (dir == TextDirection.RightToLeft) logical.Reverse();

        var glyphs = new List<ShapedGlyph>(logical.Count);
        for (int i = 0; i < logical.Count;)
        {
            uint cp = logical[i].Cp;
            uint shapedCp = IsArabic(cp) ? ArabicPresentation(cp, ArabicForm(logical, i)) : cp;
            ushort gid = cmap.GlyphIndex(shapedCp);
            if (gid == 0) gid = cmap.GlyphIndex(cp);
            if (gid != 0 && gsub is not null && gsub.TrySingle("ccmp", gid, out var sub, allowedGsub)) gid = sub;
            bool consumed = false;
            if (i + 1 < logical.Count && gid != 0)
            {
                uint nextCp = logical[i + 1].Cp;
                uint nextShaped = IsArabic(nextCp) ? ArabicPresentation(nextCp, ArabicForm(logical, i + 1)) : nextCp;
                ushort g2 = cmap.GlyphIndex(nextShaped);
                if (g2 == 0) g2 = cmap.GlyphIndex(nextCp);
                if (g2 != 0 && gsub is not null && gsub.TrySingle("ccmp", g2, out var sub2, allowedGsub)) g2 = sub2;
                // GSUB liga/rlig 优先
                if (gsub is not null && gsub.TryLigature(ligFeature, gid, g2, out var ligGid, allowedGsub) && ligGid != 0)
                { AddGlyph(glyphs, advances, kern, ligGid, logical[i].Index, gpos, allowedGpos); i += 2; consumed = true; }
                // 阿拉伯语 lam-alef 连字（fallback）
                if (!consumed && cp == 0x0644 && IsAlef(nextCp))
                {
                    uint form = LamAlefForm(nextCp, ArabicForm(logical, i + 1));
                    ushort l = cmap.GlyphIndex(form);
                    if (l != 0) { AddGlyph(glyphs, advances, kern, l, logical[i].Index, gpos, allowedGpos); i += 2; consumed = true; }
                }
                // 拉丁 fi/fl/ff 预组合字形（fallback）
                if (!consumed && TryLatinLigature(cp, nextCp, out uint ligCp))
                {
                    ushort l = cmap.GlyphIndex(ligCp);
                    if (l != 0) { AddGlyph(glyphs, advances, kern, l, logical[i].Index, gpos, allowedGpos); i += 2; consumed = true; }
                }
            }
            if (!consumed) AddGlyph(glyphs, advances, kern, gid, logical[i].Index, gpos, allowedGpos);
            i++;
        }
        return new ShapedText(glyphs, dir);
    }

    /// <summary>按文本首字符推断 OpenType script tag（未覆盖脚本回退 latn）。</summary>
    private static string DetectScript(string text)
    {
        foreach (char c in text)
        {
            uint cp = c;
            if (IsArabic(cp)) return "arab";
            if (IsHebrew(cp)) return "hebr";
            if (cp is >= 0x3040 and <= 0x30FF) return "kana";
            if (cp is >= 0xAC00 and <= 0xD7AF || cp is >= 0x1100 and <= 0x11FF) return "hang";
            if (cp is >= 0x4E00 and <= 0x9FFF || cp is >= 0x3400 and <= 0x4DBF) return "hani";
            if (cp is >= 0x0370 and <= 0x03FF) return "grek";
            if (cp is >= 0x0400 and <= 0x04FF) return "cyrl";
            if (IsLatinLetter(cp) || cp is >= '0' and <= '9') return "latn";
        }
        return "latn";
    }

    /// <summary>段落方向检测：首个强 L/R 字符决定；阿拉伯语/希伯来语为 RTL。</summary>
    public static TextDirection DetectDirection(string text)
    {
        foreach (char c in text)
        {
            uint cp = c;
            if (IsArabic(cp) || IsHebrew(cp)) return TextDirection.RightToLeft;
            if (IsLatinLetter(cp) || cp is >= 0x4E00 and <= 0x9FFF) return TextDirection.LeftToRight;
        }
        return TextDirection.LeftToRight;
    }

    private static bool IsArabic(uint cp) => cp is >= 0x0600 and <= 0x06FF or >= 0x0750 and <= 0x077F or >= 0x08A0 and <= 0x08FF;
    private static bool IsHebrew(uint cp) => cp is >= 0x0590 and <= 0x05FF;
    private static bool IsLatinLetter(uint cp) => cp is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0x00C0 and <= 0x024F;
    private static bool IsAlef(uint cp) => cp is 0x0622 or 0x0623 or 0x0625 or 0x0627;

    private enum JoiningForm { Isolated, Initial, Medial, Final }
    private static JoiningForm ArabicForm(List<(uint Cp, int Index)> text, int i)
    {
        if (!IsArabic(text[i].Cp)) return JoiningForm.Isolated;
        bool prevJoin = i > 0 && IsArabic(text[i - 1].Cp);
        bool nextJoin = i + 1 < text.Count && IsArabic(text[i + 1].Cp);
        return (prevJoin, nextJoin) switch
        {
            (false, false) => JoiningForm.Isolated,
            (false, true) => JoiningForm.Initial,
            (true, true) => JoiningForm.Medial,
            _ => JoiningForm.Final,
        };
    }

    /// <summary>阿拉伯字符 → Arabic Presentation Forms-B 码点（字体含该块时生效）。</summary>
    private static uint ArabicPresentation(uint cp, JoiningForm form)
    {
        uint isolated = cp switch
        {
            0x0627 => 0xFE8D, 0x0628 => 0xFE8F, 0x062A => 0xFE95, 0x062B => 0xFE99,
            0x062C => 0xFE9D, 0x062D => 0xFEA1, 0x062E => 0xFEA5, 0x062F => 0xFEA9,
            0x0630 => 0xFEAB, 0x0631 => 0xFEAD, 0x0632 => 0xFEAF, 0x0633 => 0xFEB1,
            0x0634 => 0xFEB5, 0x0635 => 0xFEB9, 0x0636 => 0xFEBD, 0x0637 => 0xFEC1,
            0x0638 => 0xFEC5, 0x0639 => 0xFEC9, 0x063A => 0xFECD,
            0x0641 => 0xFED1, 0x0642 => 0xFED5, 0x0643 => 0xFED9, 0x0644 => 0xFEDD,
            0x0645 => 0xFEE1, 0x0646 => 0xFEE5, 0x0647 => 0xFEE9, 0x0648 => 0xFEED,
            _ => 0,
        };
        if (isolated == 0) return cp;
        return form switch
        {
            JoiningForm.Isolated => isolated,
            JoiningForm.Initial => isolated + 1,
            JoiningForm.Medial => isolated + 2,
            JoiningForm.Final => isolated + 3,
            _ => cp,
        };
    }

    private static uint LamAlefForm(uint alef, JoiningForm form)
    {
        uint b = alef switch
        {
            0x0622 => 0xFEF5, 0x0623 => 0xFEF7, 0x0625 => 0xFEF9, 0x0627 => 0xFEFB, _ => 0,
        };
        return b == 0 ? alef : b + (form == JoiningForm.Final ? 1u : 0u);
    }

    private static bool TryLatinLigature(uint a, uint b, out uint lig)
    {
        lig = (a, b) switch
        {
            ('f', 'i') => 0xFB01,
            ('f', 'l') => 0xFB02,
            ('f', 'f') => 0xFB00,
            _ => 0,
        };
        return lig != 0;
    }

    private static void AddGlyph(List<ShapedGlyph> output, ushort[] advances, Dictionary<int, short> kern, ushort gid, int cluster, OpenTypeLayout? gpos = null, IReadOnlySet<int>? allowedGpos = null)
    {
        int adv = gid < advances.Length ? advances[gid] : 0;
        int off = 0;
        if (output.Count > 0)
        {
            int prev = output[^1].GlyphId;
            if (gpos is not null && gpos.TryPairAdjustment("kern", (ushort)prev, gid, out short gp, allowedGpos)) off = gp;
            else if (gpos is not null && gpos.TryPairAdjustment("vkrn", (ushort)prev, gid, out short vk, allowedGpos)) off = vk;
            else if (kern.TryGetValue((prev << 16) | gid, out short k)) off = k;
        }
        output.Add(new ShapedGlyph(gid, adv + off, off, cluster));
        // GPOS mark/base：mark 相对最近 base 的锚点偏移（相对 base 原点），不改变 advance。
        // 不用 IsMark(baseGid) 排除候选：某些字体其它 lookup 的 markCoverage 会误伤普通 base GID，
        // TryMarkBase 本身会验证 base anchor 存在，天然只匹配真正的 base。
        if (gpos is not null && gid != 0 && gpos.IsMark(gid, allowedGpos))
        {
            for (int j = output.Count - 2; j >= 0; j--)
            {
                ushort baseGid = output[j].GlyphId;
                if (baseGid == 0) continue;
                if (gpos.TryMarkBase("mark", gid, baseGid, out int dx, out int dy, allowedGpos) ||
                    gpos.TryMarkBase("mkmk", gid, baseGid, out dx, out dy, allowedGpos))
                {
                    output[^1] = output[^1] with { XOffset = dx, XAdvance = adv, YOffset = dy };
                    break;
                }
            }
        }
    }

    private static ushort[] ReadAdvances(SfntFont font)
    {
        var result = new ushort[font.NumGlyphs];
        if (!font.Has("hmtx")) return result;
        var (d, off, _) = font.Table("hmtx");
        int n = font.Has("hhea") ? SfntFont.U16(font.Data, font.Table("hhea").Offset + 34) : font.NumGlyphs;
        if (n <= 0) n = font.NumGlyphs;
        for (int i = 0; i < font.NumGlyphs; i++)
        {
            int p = off + (i < n ? i * 4 : (n - 1) * 4);
            if (p + 2 <= d.Length) result[i] = SfntFont.U16(d, p);
        }
        return result;
    }

    private static Dictionary<int, short> ReadKern(SfntFont font)
    {
        var result = new Dictionary<int, short>();
        if (!font.Has("kern")) return result;
        var (d, off, _) = font.Table("kern");
        if (off + 4 > d.Length) return result;
        int n = SfntFont.U16(d, off + 2);
        for (int i = 0; i < n; i++)
        {
            int p = off + 4 + i * 14;
            if (p + 14 > d.Length) break;
            int len0 = SfntFont.U16(d, p);
            int coverage = SfntFont.U16(d, p + 2);
            if ((coverage & 1) != 0 || len0 < 14) continue; // 只处理水平 format0
            int q = p + 14;
            if (q + 6 > d.Length) break;
            int pairs = SfntFont.U16(d, q);
            q += 6;
            for (int j = 0; j < pairs && q + 6 <= d.Length; j++, q += 6)
                result[(SfntFont.U16(d, q) << 16) | SfntFont.U16(d, q + 2)] = SfntFont.I16(d, q + 4);
        }
        return result;
    }
}
