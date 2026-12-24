using System.Collections.Concurrent;
using NetOfd.Core.PageDescription.Font;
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
        new(CachePolicy.Default.MaxPdfFontEntries, static v => v.LongLength, capacity: 128);
    private static BoundedLruCache<string, TrueTypeReader> s_readers =
        new(CachePolicy.Default.MaxPdfFontEntries, static _ => 1, capacity: 128);

    /// <summary>诊断用：PDF 字体查找/解析缓存当前条目数（P1-性能测试）。</summary>
    internal static (int Bytes, int Readers) CacheCounts => (s_cache.Count, s_readers.Count);

    /// <summary>按策略预算重建 PDF 字体缓存（P1-性能）。</summary>
    internal static void Configure(CachePolicy policy)
    {
        // P1-F：原地更新预算，不替换实例，避免与并发 GetOrAdd 竞态。
        s_cache.Reconfigure(policy.MaxPdfFontEntries);
        s_readers.Reconfigure(policy.MaxPdfFontEntries);
    }

    // OFD 内码名 / 中文名 → 字体文件名（在搜索目录中按此名定位）。
    // 注意：不映射微软雅黑（msyh.ttc）——雅黑文档统一走 SimSun→simhei.ttf 兜底。
    private static readonly Dictionary<string, string> s_systemFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SimSun"] = "simhei.ttf", ["宋体"] = "simhei.ttf", ["NSimSun"] = "simhei.ttf", ["新宋体"] = "simhei.ttf",
        ["SimHei"] = "simhei.ttf", ["黑体"] = "simhei.ttf",
        ["Arial"] = "arial.ttf", ["KaiTi"] = "simkai.ttf", ["楷体"] = "simkai.ttf",
        ["FangSong"] = "simfang.ttf", ["仿宋"] = "simfang.ttf",
    };

    /// <summary>跨平台字体搜索目录（懒加载，按存在性过滤）。</summary>
    private static readonly Lazy<string[]> s_searchDirs = new(BuildSearchDirs);

    private static string[] BuildSearchDirs()
    {
        var dirs = new List<string>();

        // 1. 显式配置：环境变量 NETOFD_FONTS（部署侧无需改代码即可指定字体目录）
        string? env = Environment.GetEnvironmentVariable("NETOFD_FONTS");
        if (!string.IsNullOrWhiteSpace(env)) dirs.Add(env!);

        // 2. 应用自带字体：{应用目录}/fonts/（Linux 容器部署推荐把 simhei.ttf/arial.ttf 放这里）
        dirs.Add(Path.Combine(AppContext.BaseDirectory, "fonts"));

        // 3. 各平台系统字体目录（不使用 System.Drawing.Common）
        if (OperatingSystem.IsWindows())
        {
            dirs.Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
        }
        else if (OperatingSystem.IsMacOS())
        {
            dirs.Add("/System/Library/Fonts");
            dirs.Add("/Library/Fonts");
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts"));
        }
        else // Linux 及其他 Unix
        {
            dirs.Add("/usr/share/fonts");
            dirs.Add("/usr/local/share/fonts");
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts"));
            dirs.Add("/usr/share/fonts/truetype"); // Debian/Ubuntu 常见布局
        }

        return dirs.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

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
        return null;
    }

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

    /// <summary>按字体名映射到文件名，并在全部搜索目录中定位读取。</summary>
    public static byte[]? LoadSystemFont(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string key = name!;
        if (s_cache.TryGetValue(key, out var cached))
            return cached.Length == 0 ? null : cached; // 空数组表示 miss

        if (!s_systemFonts.TryGetValue(key, out var file)) return null;

        // 中文候选字体需具备「中」字字形：精简系统（如 GitHub Windows runner）上
        // 可能存在同名但仅含拉丁字形的 stub 字体，会导致 PDF 内嵌空字体。
        bool chinese = IsChineseFontName(key);
        var bytes = s_cache.GetOrAdd(key, _ => TryReadFontFile(file, chinese) ?? Array.Empty<byte>());
        return bytes.Length == 0 ? null : bytes;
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

    /// <summary>在搜索目录中按文件名定位字体文件；中文字体额外校验「中」字字形。</summary>
    private static byte[]? TryReadFontFile(string fileName, bool requireChineseGlyph = false)
    {
        foreach (string dir in s_searchDirs.Value)
        {
            string path = Path.Combine(dir, fileName);
            if (!File.Exists(path)) continue;
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (IOException) { continue; } // 目录不可读，继续找下一个
            if (requireChineseGlyph && !HasChineseGlyph(bytes)) continue;
            return bytes;
        }
        return null;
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
