using NetOfd.Core.PageDescription.Font;
using NetOfd.Converter.ManagedSkia;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace NetOfd.Converter;

/// <summary>
/// 字体缓存：将 OFD 的 CT_Font 解析为 SkiaSharp 的 <see cref="SKTypeface"/>。
/// 对应 Java: org.ofdrw.converter.FontLoader
/// <para>
/// 本移植版优先使用系统已安装的字体（如 Windows 上的“宋体/SimSun”、“楷体”等）。
/// </para>
/// <para>
/// <b>字体解析策略（2026-10-23 修复）</b>：
/// <list type="bullet">
/// <item>不能用 <see cref="SKTypeface.FromFamilyName(string)"/> 做可用性判断——字体族不存在时它返回
/// <see cref="SKTypeface.Default"/>（非 null），会把「请求楷体却拿到默认字体（中文方块）」误判为命中，
/// 导致后续中文字体兜底候选永远走不到。改用 <see cref="SKFontManager.MatchFamily(string)"/> 精确匹配（找不到返回 null）。</item>
/// <item>国内 OFD（GB/T 33190）大量使用 GB2312 字体内码名（<c>KaiTi_GB2312</c>/<c>SimHei</c>/<c>FangSong</c> 等），
/// 与 Windows 家族名（楷体/黑体/仿宋）不同名，需经别名表映射后再匹配。</item>
/// <item>最终兜底链：SimSun → 宋体 → Microsoft YaHei → 微软雅黑 → Default。</item>
/// </list>
/// </para>
/// </summary>
public static class OfdFontCache
{
    // P1-性能：纳入带预算 LRU（原 ConcurrentDictionary 无界）。
    // 权重均为条目数；淘汰只移除引用、不 Dispose，理由见 BoundedLruCache 类注释。
    private static BoundedLruCache<string, SKTypeface?> _cache =
        new(CachePolicy.Default.MaxFontTypefaces, static _ => 1, capacity: 256);

    /// <summary>
    /// CT_Font → 最终 Typeface 的一级缓存。每个文字图元都会请求 Typeface，
    /// 而候选链构造（HashSet + 别名展开 + Resolve 字符串拼接）属纯函数重复计算；
    /// 按 (字体名, 样式) 缓存终值可省去这些分配，输入相同结果必然相同。
    /// </summary>
    private readonly record struct FontKey(string? Family, string? Name, int Weight, int Width, SKFontStyleSlant Slant, ulong FontBytesHash);
    private static BoundedLruCache<FontKey, SKTypeface> _resolvedCache =
        new(CachePolicy.Default.MaxResolvedFonts, static _ => 1, capacity: 256);

    /// <summary>
    /// 内嵌字体字节（FontFile）常驻缓存：key 为字节 hash，值为常驻 SKData。
    /// 不缓存 SKTypeface 实例——调用方可能 Dispose 它（如 SKPaint 之外的显式 using），
    /// 共享实例被 Dispose 后再次访问字形会崩溃（同 EmbeddedFonts 的设计约定）。
    /// 每次从 SKData 构造独立 Typeface 是轻量操作。
    /// </summary>
    private static BoundedLruCache<ulong, SKData> _embeddedFontDataCache =
        new(CachePolicy.Default.MaxEmbeddedFontData, static _ => 1, capacity: 64);

    /// <summary>诊断用：三处字体缓存当前条目数（P1-性能测试）。</summary>
    internal static (int Typefaces, int Resolved, int EmbeddedData) CacheCounts
        => (_cache.Count, _resolvedCache.Count, _embeddedFontDataCache.Count);

    /// <summary>按策略预算重建字体缓存（P1-性能）。</summary>
    internal static void Configure(CachePolicy policy)
    {
        // P1-F：原地更新预算，不替换实例，避免与并发 GetOrAdd 竞态。
        _cache.Reconfigure(policy.MaxFontTypefaces);
        _resolvedCache.Reconfigure(policy.MaxResolvedFonts);
        _embeddedFontDataCache.Reconfigure(policy.MaxEmbeddedFontData);
    }

    /// <summary>字体字节内容 hash（SHA256 前 8 字节，小端转 ulong），0 表示无字节。</summary>
    /// 内嵌字体字节由 VirtualContainer.GetRaw 返回同一 byte[] 引用，
    /// 按引用弱缓存 hash 后，同一份字体只做一次 SHA256（intro.ofd 可省约 133MB 重复哈希）。
    private static readonly ConditionalWeakTable<byte[], StrongBox<ulong>> HashByRef = new();
    private static ulong HashFontBytes(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return 0;
        return HashByRef.GetValue(bytes, static b =>
        {
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(b, hash);
            return new StrongBox<ulong>(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(hash));
        }).Value;
    }

    /// <summary>
    /// OFD 常见字体内码名/别名 → 系统字体族名候选映射。
    /// 国内 OFD 多用 GB2312 字体内码名（KaiTi_GB2312 等），Windows 家族名为中文（楷体），
    /// Linux/macOS 上常又是 KaiTi/SimSun 等英文名，逐一登记，按序 MatchFamily 精确匹配。
    /// 空数组 = 该名本身即系统字体名，无需展开。
    /// </summary>
    private static readonly Dictionary<string, string[]> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // 楷体
        ["KaiTi_GB2312"] = new[] { "楷体", "KaiTi" },
        ["楷体_GB2312"] = new[] { "楷体", "KaiTi" },
        ["KaiTi"] = new[] { "楷体", "KaiTi" },
        ["楷体"] = Array.Empty<string>(),
        // 宋体
        ["SimSun"] = new[] { "宋体", "SimSun" },
        ["宋体"] = Array.Empty<string>(),
        ["NSimSun"] = new[] { "新宋体", "SimSun" },
        ["新宋体"] = new[] { "新宋体", "SimSun" },
        // 黑体
        ["SimHei"] = new[] { "黑体", "SimHei" },
        ["黑体"] = Array.Empty<string>(),
        // 仿宋
        ["FangSong"] = new[] { "仿宋", "FangSong" },
        ["仿宋"] = Array.Empty<string>(),
        ["FangSong_GB2312"] = new[] { "仿宋", "FangSong" },
        ["仿宋_GB2312"] = new[] { "仿宋", "FangSong" },
        // 微软雅黑
        ["Microsoft YaHei"] = new[] { "微软雅黑", "Microsoft YaHei" },
        ["微软雅黑"] = Array.Empty<string>(),
        // 隶书 / 幼圆 / 华文系
        ["LiSu"] = new[] { "隶书", "LiSu" },
        ["隶书"] = Array.Empty<string>(),
        ["YouYuan"] = new[] { "幼圆", "YouYuan" },
        ["幼圆"] = Array.Empty<string>(),
        ["STXihei"] = new[] { "华文细黑", "STXihei" },
        ["STHeiti"] = new[] { "华文黑体", "STHeiti" },
        ["STKaiti"] = new[] { "华文楷体", "STKaiti" },
        ["STSong"] = new[] { "华文宋体", "STSong" },
        ["STZhongsong"] = new[] { "华文中宋", "STZhongsong" },
        ["STFangsong"] = new[] { "华文仿宋", "STFangsong" },
    };

    /// <summary>根据 CT_Font 获取字形绘制所需的 Typeface（带缓存）。</summary>
    public static SKTypeface GetTypeface(CT_Font? ctFont)
        => GetTypeface(ctFont, false, false);

    /// <summary>
    /// 根据 CT_Font 获取字形绘制所需的 Typeface（带缓存）。
    /// <paramref name="textBold"/> / <paramref name="textItalic"/> 为 CT_Text 上的
    /// 文本级覆盖，优先级高于字体资源自身的 Bold/Italic 标记——很多 OFD 在 Text 上标粗而非在 Font 上。
    /// </summary>
    public static SKTypeface GetTypeface(CT_Font? ctFont, bool textBold, bool textItalic)
        => GetTypeface(ctFont, textBold, textItalic, null);

    /// <summary>
    /// 根据 CT_Font 获取字形绘制所需的 Typeface（带缓存），并优先使用 OFD 包内嵌字体字节
    /// （<paramref name="fontFileBytes"/> 来自 CT_Font.FontFile，子集字体/外字必须用内嵌字节渲染）。
    /// 对齐 Go MatchFontFiles / Java AWTMaker：内嵌字体优先于系统同名字体。
    /// </summary>
    public static SKTypeface GetTypeface(CT_Font? ctFont, bool textBold, bool textItalic, byte[]? fontFileBytes)
    {
        ulong hash = HashFontBytes(fontFileBytes);
        if (ctFont is null && hash == 0) return SKTypeface.Default;

        var style = MakeStyle(ctFont ?? new CT_Font(), textBold, textItalic);
        var key = new FontKey(ctFont?.FamilyName, ctFont?.FontName,
            style.WeightValue, style.WidthValue, style.Slant, hash);
        if (_resolvedCache.TryGetValue(key, out var cached))
            return cached;

        // 内嵌字体字节优先（子集字体/外字）：按字节 hash 缓存常驻 SKData，失败回退系统字体链。
        SKTypeface? resolved = null;
        if (hash != 0)
        {
            try
            {
                var data = _embeddedFontDataCache.GetOrAdd(hash, static (_, bytes) => SKData.CreateCopy(bytes), fontFileBytes!);
                resolved = SKTypeface.FromData(data);
            }
            catch
            {
                // 损坏/不支持的字体字节：回退系统字体链（零兼容风险）。
                resolved = null;
            }
        }

        // 候选链：FamilyName/FontName 原名 → 别名展开 → 中文字体兜底。
        // 对中文字体候选额外校验「中」字字形，防止精简系统上的同名假命中（如 GitHub
        // Windows runner 的 SimHei 只有拉丁字形）挡住内置思源 OTF 兜底。
        if (resolved is null && ctFont is not null)
            foreach (var (name, chineseCandidate) in BuildCandidates(ctFont))
            {
                var tf = Resolve(name, style);
                if (tf is not null && (!chineseCandidate || HasChineseGlyph(tf)))
                {
                    resolved = tf;
                    break;
                }
            }

        // 系统无对应字体（如 Linux 容器未装中文字体）时，回退内置思源字体。
        // 与 Java 2.5.3 内置思源黑体/宋体策略一致；粗体/斜体由 Skia 合成。
        resolved ??= EmbeddedSkiaFonts.ForSerif(ctFont is null || PreferSerif(ctFont))
                     ?? SKTypeface.Default;

        return _resolvedCache.GetOrAdd(key, _ => resolved);
    }

    /// <summary>构造候选字体名链（去重、保序），并标注是否为中文字体候选。</summary>
    private static IEnumerable<(string Name, bool ChineseCandidate)> BuildCandidates(CT_Font ctFont)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in new[] { ctFont.FamilyName, ctFont.FontName })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var cand in Expand(raw.Trim()))
            {
                if (seen.Add(cand)) yield return (cand, IsChineseFontCandidate(cand));
            }
        }
        // 中文字体兜底链（中文 Windows 必有；Linux 需装有中文字体方可，全部落空才回 Default）
        foreach (var fallback in new[] { "SimSun", "宋体", "Microsoft YaHei", "微软雅黑" })
        {
            if (seen.Add(fallback)) yield return (fallback, true);
        }
    }

    /// <summary>判断候选名是否指向中文字体（中文名或已知中文字体别名）。</summary>
    private static bool IsChineseFontCandidate(string name)
    {
        foreach (var ch in name)
            if (ch > 0x7F) return true;
        return name.Contains("Kai", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Sim", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Fang", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Song", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Hei", StringComparison.OrdinalIgnoreCase)
            || name.Contains("YaHei", StringComparison.OrdinalIgnoreCase)
            || name.Contains("LiSu", StringComparison.OrdinalIgnoreCase)
            || name.Contains("YouYuan", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("ST", StringComparison.OrdinalIgnoreCase)
            || Aliases.ContainsKey(name);
    }

    private static bool HasChineseGlyph(SKTypeface tf)
    {
        var glyphs = tf.GetGlyphs("中");
        return glyphs.Length > 0 && glyphs[0] != 0;
    }

    /// <summary>展开单个字体名：原名 + 别名表中的系统字体族名。</summary>
    private static IEnumerable<string> Expand(string name)
    {
        yield return name;
        if (Aliases.TryGetValue(name, out var targets))
        {
            foreach (var t in targets)
            {
                if (!string.IsNullOrWhiteSpace(t)) yield return t;
            }
        }
    }

    private static SKTypeface? Resolve(string name, SKFontStyle style)
    {
        string key = $"{name}|{(int)style.Weight}|{(int)style.Width}|{(int)style.Slant}";
        // 精确匹配：族不存在返回 null（区别于 FromFamilyName 找不到时返回 Default 的兜底行为）
        return _cache.GetOrAdd(key, _ => SKFontManager.Default.MatchFamily(name, style));
    }

    /// <summary>按 OFD 字体名判断是否偏好衬线体（宋体/仿宋/楷体），用于内置字体兜底选择。</summary>
    private static bool PreferSerif(CT_Font ctFont)
    {
        var name = $"{ctFont.FamilyName} {ctFont.FontName}";
        return name.Contains("宋", StringComparison.Ordinal)
            || name.Contains("仿宋", StringComparison.Ordinal)
            || name.Contains("楷", StringComparison.Ordinal)
            || name.Contains("Serif", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Song", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Kai", StringComparison.OrdinalIgnoreCase);
    }

    private static SKFontStyle MakeStyle(CT_Font ctFont)
        => MakeStyle(ctFont, false, false);

    private static SKFontStyle MakeStyle(CT_Font ctFont, bool textBold, bool textItalic)
    {
        // 文本级标记与字体资源标记“或”合并：任一为粗体/斜体即生效
        var weight = (textBold || ctFont.Bold) ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal;
        var slant = (textItalic || ctFont.Italic) ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
        return new SKFontStyle(weight, SKFontStyleWidth.Normal, slant);
    }
}
