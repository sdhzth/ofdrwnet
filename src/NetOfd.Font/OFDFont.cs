using NetOfd.Font.Managed;

namespace NetOfd.Font;

/// <summary>
/// OFD 字体描述，使用纯托管字体度量（cmap + hmtx，零 SkiaSharp / 零平台 API）。
/// 对应 Java: org.ofdrw.font.Font
/// </summary>
public class OFDFont : IDisposable
{
    private bool _disposed;

    // ── 基本属性 ─────────────────────────────────────────────
    /// <summary>字体名称（用于 OFD FontName 属性）</summary>
    public string Name { get; }

    /// <summary>字体族名（用于 OFD FamilyName 属性）</summary>
    public string FamilyName { get; }

    /// <summary>字体文件路径（可选，用于嵌入字体）</summary>
    public string? FontFilePath { get; }

    /// <summary>是否可嵌入</summary>
    public bool Embeddable { get; set; } = true;

    /// <summary>是否为内置字体（不需要嵌入文件）</summary>
    public bool IsBuiltIn { get; }

    /// <summary>可打印 ASCII 字符宽度比例表（字符宽/字体大小）</summary>
    private readonly float[]? _asciiWidthMap;

    // 纯托管度量器（延迟构造）：显式字体文件 > 系统字体文件 > 内置思源字体
    private FontMetrics? _metrics;
    private bool _metricsTried;
    private static FontMetrics? _builtInSansMetrics;
    private static FontMetrics? _builtInSerifMetrics;
    private static readonly object BuiltInSync = new();

    // ── 构造 ─────────────────────────────────────────────────

    /// <summary>使用内置字体名称创建</summary>
    public OFDFont(FontName builtIn)
    {
        Name = FontNames.GetFontNameValue(builtIn);
        FamilyName = FontNames.GetFamilyName(builtIn);
        IsBuiltIn = true;
        _asciiWidthMap = FontNames.GetAsciiWidths(builtIn);
    }

    /// <summary>使用字体文件路径创建</summary>
    public OFDFont(string fontName, string familyName, string fontFilePath)
    {
        Name = fontName;
        FamilyName = familyName;
        FontFilePath = fontFilePath;
        IsBuiltIn = false;
    }

    /// <summary>
    /// 使用字体名 / 字体族名创建（无字体文件，度量走系统字体/内置思源字体回退）。
    /// 对应 Java: <c>new Font(ctFont.getFontName(), ctFont.getFamilyName())</c>。
    /// <para>若 <paramref name="fontName"/> 命中内置字体枚举（如 "Times New Roman"），
    /// 则自动套用该字体的可打印 ASCII 宽度表以保证度量一致（对齐 Java 对 Times New Roman 的特判）。</para>
    /// </summary>
    public OFDFont(string fontName, string? familyName)
    {
        Name = fontName;
        FamilyName = string.IsNullOrWhiteSpace(familyName) ? fontName : familyName;
        FontFilePath = null;
        IsBuiltIn = FontNames.TryParse(fontName, out var builtIn);
        if (IsBuiltIn)
        {
            _asciiWidthMap = FontNames.GetAsciiWidths(builtIn);
            FamilyName = FontNames.GetFamilyName(builtIn);
        }
    }

    // ── 字体度量 ─────────────────────────────────────────────

    /// <summary>
    /// 获取字符相对于字体大小的宽度比例（0~1之间）。
    /// 对于中文字符通常返回 1.0（全宽），ASCII 字符依字体而定。
    /// </summary>
    public float GetCharWidthScale(char c)
    {
        // ASCII 可打印字符：使用预计算表
        if (c >= 32 && c <= 126 && _asciiWidthMap is not null)
        {
            return _asciiWidthMap[c - 32];
        }

        // 中文和其他 Unicode 字符：使用纯托管字体度量（cmap+hmtx）
        return (float)GetMeasuredRatio(c);
    }

    /// <summary>纯托管测量单字符宽度比例；失败时按中文/非中文给保守回退值。</summary>
    private double GetMeasuredRatio(char c)
    {
        var metrics = EnsureMetrics();
        if (metrics is not null)
        {
            double ratio = metrics.GetAdvanceRatio(c);
            // cmap 缺字时 GetAdvanceRatio 回退 0.5；此时对 CJK 仍按全宽更符合 OFD 排版习惯
            if (ratio > 0) return ratio;
        }
        if (c >= 0x4E00 && c <= 0x9FFF) return 1.0;
        if (c >= 0x3000 && c <= 0x303F) return 1.0;
        if (c >= 0xFF00 && c <= 0xFFEF) return 1.0;
        return 0.5;
    }

    private FontMetrics? EnsureMetrics()
    {
        if (_metrics is not null) return _metrics;
        if (_metricsTried) return null;
        _metricsTried = true;

        // 1) 显式字体文件
        if (!string.IsNullOrEmpty(FontFilePath) && File.Exists(FontFilePath))
        {
            _metrics = TryMetricsFromFile(FontFilePath);
            if (_metrics is not null) return _metrics;
        }

        // 2) 系统字体（按文件名定位，遵循 NETOFD_FONTS → 应用 fonts/ → 系统目录）
        string? systemPath = EnvFont.FindFontFile(FamilyName);
        if (!string.IsNullOrEmpty(systemPath))
        {
            _metrics = TryMetricsFromFile(systemPath);
            if (_metrics is not null) return _metrics;
        }

        // 3) 内置思源字体兜底（按族名是否衬线选择）
        bool serif = FamilyName.Contains("Serif", StringComparison.OrdinalIgnoreCase)
                     || FamilyName.Contains("宋", StringComparison.Ordinal)
                     || FamilyName.Contains("Song", StringComparison.OrdinalIgnoreCase);
        _metrics = GetBuiltInMetrics(serif);
        return _metrics;
    }

    private static FontMetrics? TryMetricsFromFile(string path)
    {
        try
        {
            var font = SfntFont.Parse(File.ReadAllBytes(path));
            return FontMetrics.TryCreate(font);
        }
        catch
        {
            return null;
        }
    }

    private static FontMetrics? GetBuiltInMetrics(bool serif)
    {
        lock (BuiltInSync)
        {
            ref FontMetrics? field = ref serif ? ref _builtInSerifMetrics : ref _builtInSansMetrics;
            if (field is not null) return field;
            byte[]? bytes = serif ? EmbeddedFonts.SerifBytes : EmbeddedFonts.SansBytes;
            if (bytes is null) return null;
            try
            {
                field = FontMetrics.TryCreate(SfntFont.Parse(bytes));
            }
            catch
            {
                field = null;
            }
            return field;
        }
    }

    /// <summary>
    /// 计算字符串在给定字体大小（磅值）下的宽度（mm）
    /// </summary>
    public double MeasureTextWidth(string text, double fontSizePt)
    {
        double totalWidth = 0;
        foreach (char c in text)
        {
            totalWidth += GetCharWidthScale(c) * fontSizePt;
        }
        // 磅转毫米：1pt = 25.4/72 mm ≈ 0.3528 mm
        return totalWidth * 25.4 / 72.0;
    }

    // ── Dispose ──────────────────────────────────────────────
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
