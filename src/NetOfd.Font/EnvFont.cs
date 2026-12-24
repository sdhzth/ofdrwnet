namespace NetOfd.Font;

/// <summary>
/// 系统/环境字体管理器，负责扫描和查找系统中已安装的字体。
/// 对应 Java: org.ofdrw.font.EnvFont
/// </summary>
public static class EnvFont
{
    private static Dictionary<string, string>? _fontMap;
    private static readonly Dictionary<string, string> _userMappings =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object _lock = new();

    /// <summary>获取系统字体目录列表</summary>
    public static IEnumerable<string> GetFontDirs()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
            string? localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userFonts = Path.Combine(localAppData, "Microsoft", "Windows", "Fonts");
            if (Directory.Exists(userFonts)) yield return userFonts;
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/System/Library/Fonts";
            yield return "/Library/Fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Fonts");
        }
        else // Linux
        {
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fonts");
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/fonts");
        }
    }

    /// <summary>
    /// 扫描系统字体，返回 字体名称（小写） → 字体文件路径 的映射
    /// </summary>
    public static Dictionary<string, string> GetFontMap()
    {
        if (_fontMap is not null) return _fontMap;

        lock (_lock)
        {
            if (_fontMap is not null) return _fontMap;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dir in GetFontDirs())
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    if (ext is ".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2")
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        map.TryAdd(name.ToLowerInvariant(), file);
                    }
                }
            }
            // 显式映射优先级最高（对齐 Java EnvFont.setMapping 覆盖 fMap）
            foreach (var (name, path) in _userMappings) map[name] = path;
            _fontMap = map;
        }
        return _fontMap;
    }

    /// <summary>
    /// 注册字体名→字体文件路径的显式映射（对齐 Java EnvFont.setMapping）。
    /// 用户映射优先级高于系统扫描结果，且在 ClearCache 后依然保留。
    /// </summary>
    public static void SetMapping(string name, string filePath)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("字体文件不存在", filePath);
        lock (_lock) { _userMappings[name.ToLowerInvariant()] = filePath; _fontMap = null; }
    }

    /// <summary>
    /// 从目录加载字体（对齐 Java EnvFont.load(Path)）：扫描 .ttf/.otf/.ttc，
    /// 以文件名（去扩展名）注册映射；已存在的显式映射不被覆盖。
    /// </summary>
    public static void Load(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".ttf" or ".otf" or ".ttc" or ".woff" or ".woff2")) continue;
            string name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrEmpty(name)) continue;
            lock (_lock) { _userMappings.TryAdd(name.ToLowerInvariant(), file); _fontMap = null; }
        }
    }

    /// <summary>按名称查找系统字体路径</summary>
    public static string? FindFontFile(string fontName)
    {
        var map = GetFontMap();
        if (map.TryGetValue(fontName.ToLowerInvariant(), out var path))
            return path;

        // 模糊匹配
        string lowerName = fontName.ToLowerInvariant();
        foreach (var (key, value) in map)
        {
            if (key.Contains(lowerName) || lowerName.Contains(key))
                return value;
        }
        return null;
    }

    /// <summary>检查是否安装了指定字体</summary>
    public static bool IsFontInstalled(string fontName)
        => FindFontFile(fontName) is not null;

    /// <summary>重置字体缓存（用于测试）</summary>
    public static void ClearCache()
    {
        lock (_lock) { _fontMap = null; }
    }
}
