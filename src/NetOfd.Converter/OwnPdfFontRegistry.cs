using System.Collections.Concurrent;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Font;
using NetOfd.Reader;
using NetOfd.PdfWriter;

namespace NetOfd.Converter;

/// <summary>
/// 字体解析：OFD 字体名 → TrueType 字节。
/// <para>查找优先级：OFD 内嵌 FontFile → NETOFD_FONTS 环境变量目录 → 应用自带 fonts/ 目录
/// → 当前平台系统字体目录（Windows/Linux/macOS）。</para>
/// <para>跨平台约定：不依赖 System.Drawing.Common，全部按文件名在搜索目录中定位 TTF/TTC。</para>
/// </summary>
public static class OwnPdfFontRegistry
{
    // 显式注册的字节是权威数据，保留全量（淘汰会导致内嵌字体找不到）。
    private static readonly ConcurrentDictionary<string, byte[]> s_embedded = new(StringComparer.OrdinalIgnoreCase);
    // P1-性能：查找缓存与解析结果改为带预算 LRU（原 ConcurrentDictionary 无界）。
    private static BoundedLruCache<string, byte[]> s_cache =
        new(CachePolicy.Default.MaxPdfFontBytes, static v => v.LongLength, capacity: 128);
    private static BoundedLruCache<string, TrueTypeReader> s_readers =
        new(CachePolicy.Default.MaxPdfFontEntries, static _ => 1, capacity: 128);

    /// <summary>诊断用：PDF 字体查找/解析缓存当前条目数（P1-性能测试）。</summary>
    internal static (int Bytes, int Readers) CacheCounts => (s_cache.Count, s_readers.Count);

    /// <summary>按策略预算重建 PDF 字体缓存（P1-性能）。</summary>
    internal static void Configure(CachePolicy policy)
    {
        // P1-F：原地更新预算，不替换实例，避免与并发 GetOrAdd 竞态。
        s_cache.Reconfigure(policy.MaxPdfFontBytes);
        s_readers.Reconfigure(policy.MaxPdfFontEntries);
    }

    // OFD 内码名 / 中文名 → 字体文件名（在搜索目录中按此名定位）。
    // 注意：不映射微软雅黑（msyh.ttc）——雅黑文档统一走系统宋体/内置思源宋体兜底。
    private static readonly Dictionary<string, string> s_systemFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SimSun"] = "simhei.ttf", ["宋体"] = "simhei.ttf", ["NSimSun"] = "simhei.ttf", ["新宋体"] = "simhei.ttf",
        ["SimHei"] = "simhei.ttf", ["黑体"] = "simhei.ttf",
        ["Arial"] = "arial.ttf", ["KaiTi"] = "simkai.ttf", ["楷体"] = "simkai.ttf",
        ["FangSong"] = "simfang.ttf", ["仿宋"] = "simfang.ttf",
        ["Courier New"] = "cour.ttf", ["Times New Roman"] = "times.ttf",
    };

    /// <summary>跨平台字体搜索目录（懒加载，按存在性过滤）。</summary>
    private static readonly Lazy<string[]> s_searchDirs = new(() =>
        SystemFontIndex.GetSearchDirs().Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

    /// <summary>注册 OFD 内嵌字体字节（key 为字体名或资源 ID）。</summary>
    public static void Register(string key, byte[] bytes)
    {
        if (!string.IsNullOrWhiteSpace(key) && bytes is { Length: > 0 }) s_embedded[key] = bytes;
    }

    public static void Clear() { s_embedded.Clear(); s_cache.Clear(); s_readers.Clear(); }

    /// <summary>缓存解析后的 TrueTypeReader，避免每个图元重复解析 9.7MB 的 simhei.ttf。</summary>
    public static TrueTypeReader GetReader(string key, byte[] bytes)
        => s_readers.GetOrAdd(key, _ => TrueTypeReader.Parse(bytes));

    /// <summary>取内嵌字体字节（若调用方已注册）。</summary>
    public static byte[]? ResolveBytes(ResourceManage resMgt, CT_Font? ctFont)
    {
        if (ctFont is null) return null;
        foreach (var key in new[] { ctFont.FontName, ctFont.FamilyName, ctFont.ID.Value.ToString() })
        {
            if (!string.IsNullOrWhiteSpace(key) && s_embedded.TryGetValue(key!, out var bytes)) return bytes;
        }
        // 未显式注册时使用 OFD 包内真正的内嵌字体文件（Font/@FontFile），
        // 与光栅渲染共用同一份字体字节（按 CT_Font 引用缓存）。
        return resMgt?.GetFontFileBytes(ctFont);
    }

    // 内嵌字体字节（引用相等）→ PDF 字体资源 key。同一份字节始终得到同一个 key，
    // 不同字体（哪怕同名字体但字节不同）得到不同 key，避免 PDF 字体对象串用。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> s_embedKeys = new();
    private static int s_embedKeySeq;

    /// <summary>为内嵌字体字节生成稳定的 PDF 字体资源 key（O(1)，按字节数组引用记忆）。</summary>
    public static string EmbeddedKey(string canonical, byte[] bytes)
        => s_embedKeys.GetValue(bytes, _ => "embed:" + canonical + "#" + System.Threading.Interlocked.Increment(ref s_embedKeySeq));

    public static string? Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return name!.Trim();
    }

    /// <summary>
    /// 字体规范名：映射到实际使用的系统字体文件名，使多个 OFD 字体 ID
    /// （宋体/黑体/楷体等都回退到 simhei.ttf）共用同一个 PDF 字体对象。
    /// </summary>
    public static string? CanonicalName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string n = name!.Trim();
        return s_systemFonts.TryGetValue(n, out var file) ? file : n;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[], string> s_builtinKeys = new();

    /// <summary>字体名是否偏衬线（宋/仿宋/楷/Serif/Song/Kai）：无系统字体时决定内置思源宋体还是黑体。</summary>
    public static bool PreferSerif(string? name, string? family)
    {
        string n = (name ?? "") + " " + (family ?? "");
        return n.Contains('宋', StringComparison.Ordinal)
            || n.Contains('楷', StringComparison.Ordinal)
            || n.Contains("Serif", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Song", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Kai", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 无系统字体环境的内置兜底字体字节（随包思源黑体/宋体 OTF，CFF 轮廓）。
    /// 返回 null 表示内置资源缺失。
    /// </summary>
    public static byte[]? LoadBuiltinFont(bool serif)
    {
        byte[]? bytes = serif
            ? NetOfd.Font.EmbeddedFonts.SerifBytes ?? NetOfd.Font.EmbeddedFonts.SansBytes
            : NetOfd.Font.EmbeddedFonts.SansBytes;
        return bytes;
    }

    // 测试钩子：模拟无系统字体环境（返回 null 表示系统无该字体）。
    // 用 AsyncLocal 而非普通静态字段：xUnit 并行跑不同测试类时，某测试设的
    // "无系统字体" 不能串到兄弟测试的同进程导出里（否则其它测试字体度量/嵌入类型被污染）。
    private static readonly AsyncLocal<Func<string?, byte[]?>?> s_systemFontLoaderOverride = new();
    internal static Func<string?, byte[]?>? SystemFontLoaderOverride
    {
        get => s_systemFontLoaderOverride.Value;
        set => s_systemFontLoaderOverride.Value = value;
    }

    /// <summary>按字体名映射到文件名，并在全部搜索目录（递归）中定位读取。</summary>
    public static byte[]? LoadSystemFont(string? name)
    {
        if (SystemFontLoaderOverride is { } loader) return loader(name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        string key = name!;
        if (s_cache.TryGetValue(key, out var cached))
            return cached.Length == 0 ? null : cached; // 空数组表示 miss

        bool chinese = IsChineseFontName(key);
        if (!s_systemFonts.TryGetValue(key, out var file))
        {
            // 未登记的系统字体：按字体内部族名索引定位（Courier New / Arial Bold 等拉丁字体及其他族名）
            var byFamily = s_cache.GetOrAdd(key, _ => ReadSystemFontByFamily(key, chinese) ?? Array.Empty<byte>());
            return byFamily.Length == 0 ? null : byFamily;
        }

        var bytes = s_cache.GetOrAdd(key, _ => LoadMappedFont(file, chinese, key) ?? Array.Empty<byte>());
        return bytes.Length == 0 ? null : bytes;
    }

    /// <summary>
    /// 先按映射文件名查找；文件名缺失时按族名索引查找；中文字体最后退回其他常见中文字体文件名，
    /// 避免精简系统上仅装有一种中文字体时 PDF 缺字。
    /// </summary>
    private static byte[]? LoadMappedFont(string file, bool chinese, string familyName)
    {
        byte[]? bytes = TryReadFontFile(file, chinese);
        if (bytes is not null) return bytes;
        bytes = ReadSystemFontByFamily(familyName, chinese);
        if (bytes is not null) return bytes;
        if (chinese)
        {
            foreach (string alt in new[] { "simsun.ttc", "simhei.ttf", "simfang.ttf", "simkai.ttf" })
            {
                if (alt.Equals(file, StringComparison.OrdinalIgnoreCase)) continue;
                bytes = TryReadFontFile(alt, requireChineseGlyph: true);
                if (bytes is not null) return bytes;
            }
        }
        return null;
    }

    private static byte[]? ReadSystemFontByFamily(string name, bool requireChineseGlyph)
    {
        string? path = SystemFontIndex.FindByFamily(name);
        if (path is null)
        {
            if (requireChineseGlyph) path = SystemFontIndex.FindByFamily("宋体") ?? SystemFontIndex.FindByFamily("SimSun");
            if (path is null) return null;
        }
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (requireChineseGlyph && !HasChineseGlyph(bytes)) return null;
            return bytes;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsChineseFontName(string name)
    {
        foreach (var ch in name)
            if (ch > 0x7F) return true;
        return name.Equals("SimSun", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NSimSun", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SimHei", StringComparison.OrdinalIgnoreCase)
            || name.Equals("KaiTi", StringComparison.OrdinalIgnoreCase)
            || name.Equals("FangSong", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>在搜索目录（递归，含 XDG 用户字体目录）中按文件名定位字体文件；中文字体额外校验「中」字字形。</summary>
    private static byte[]? TryReadFontFile(string fileName, bool requireChineseGlyph = false)
    {
        string? path = SystemFontIndex.FindByFileName(fileName);
        if (path is null) return null;
        byte[] bytes;
        try { bytes = File.ReadAllBytes(path); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        if (requireChineseGlyph && !HasChineseGlyph(bytes)) return null;
        return bytes;
    }

    private static bool HasChineseGlyph(byte[] bytes)
    {
        try { return TrueTypeReader.Parse(bytes).TryGetGlyph('中', out _); }
        catch { return false; }
    }

    /// <summary>
    /// 回退西文字体首次定位到的文件名（null=尚未定位，""=无可用字体）。
    /// 避免每个 Latin-1 符号都逐目录扫盘 + Parse 9.7MB 字体。
    /// </summary>
    private static string? s_arialFile;

    /// <summary>取得用于 Latin-1 符号回退的西文字体资源（Arial 及跨平台等价字体）。</summary>
    public static PdfFontResource? GetArial(PdfFontManager fonts)
    {
        string? file = s_arialFile;
        if (file is null)
        {
            // 回退链：Arial → Liberation Sans / DejaVu Sans（Linux 常见）→ simhei.ttf（含 Latin-1 字形）
            foreach (string candidate in new[] { "arial.ttf", "LiberationSans-Regular.ttf", "DejaVuSans.ttf", "simhei.ttf" })
            {
                byte[]? bytes = TryReadFontFile(candidate);
                if (bytes is null) continue;
                file = candidate;
                GetReader("sys:" + file, bytes); // 预热解析缓存
                s_arialFile = file;
                break;
            }
            if (file is null) { s_arialFile = ""; return null; }
        }
        if (file.Length == 0) return null;
        try
        {
            var reader = s_readers.GetOrAdd("sys:" + file, _ => TrueTypeReader.Parse(TryReadFontFile(file)!));
            return fonts.Register("sys:" + file, reader);
        }
        catch { return null; }
    }
}
