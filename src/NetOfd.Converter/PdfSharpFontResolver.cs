using System.Collections.Concurrent;
using PdfSharp.Fonts;

namespace NetOfd.Converter;

/// <summary>
/// PdfSharp 字体解析器：把 OFD 字体（内嵌 FontFile 或系统字体）交给 PdfSharp。
/// <para>
/// PdfSharp 6 默认不扫描系统字体，必须实现 <see cref="IFontResolver"/>。
/// 本解析器同时支持：
/// <list type="bullet">
///   <item>OFD 包内嵌字体字节（由 <see cref="RegisterFont"/> 注册，按逻辑字体名索引）；</item>
///   <item>Windows 系统字体（SimSun / SimHei / 微软雅黑等，按字体文件读取）。</item>
/// </list>
/// PdfSharp 会对真正绘制过的字形做 <b>TrueType 子集化</b>，只嵌入使用到的字形，
/// 这是体积远小于 SkiaSharp 路径化 / 全量嵌入的关键。
/// </para>
/// </summary>
public sealed class PdfSharpFontResolver : IFontResolver
{
    private static readonly ConcurrentDictionary<string, byte[]> s_embedded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly PdfSharpFontResolver s_instance = new();

    /// <summary>全局唯一实例（PdfSharp 要求进程级设置一次）。</summary>
    public static PdfSharpFontResolver Instance => s_instance;

    /// <summary>
    /// 注册 OFD 内嵌字体字节。同名重复注册以最后一次为准。
    /// </summary>
    public static void RegisterFont(string faceName, byte[] fontData)
    {
        if (string.IsNullOrWhiteSpace(faceName) || fontData is null || fontData.Length == 0) return;
        s_embedded[faceName] = fontData;
    }

    /// <summary>清除所有已注册的内嵌字体（用于测试隔离）。</summary>
    public static void ClearRegisteredFonts() => s_embedded.Clear();

    // OFD 内码名 / 中文名 → Windows 字体文件
    private static readonly Dictionary<string, string> s_systemFonts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SimSun"] = "simhei.ttf", ["宋体"] = "simhei.ttf", ["NSimSun"] = "simhei.ttf", ["新宋体"] = "simhei.ttf",
        ["SimHei"] = "simhei.ttf", ["黑体"] = "simhei.ttf",
        ["Microsoft YaHei"] = "simhei.ttf", ["Arial"] = "arial.ttf", ["微软雅黑"] = "msyh.ttc",
        ["KaiTi"] = "simkai.ttf", ["楷体"] = "simkai.ttf", ["KaiTi_GB2312"] = "simkai.ttf", ["楷体_GB2312"] = "simkai.ttf",
        ["FangSong"] = "simfang.ttf", ["仿宋"] = "simfang.ttf", ["FangSong_GB2312"] = "simfang.ttf",
        ["LiSu"] = "SIMLI.TTF", ["隶书"] = "SIMLI.TTF",
        ["YouYuan"] = "SIMYOU.TTF", ["幼圆"] = "SIMYOU.TTF",
        ["STSong"] = "STSONG.TTF", ["华文宋体"] = "STSONG.TTF",
        ["STKaiti"] = "STKAITI.TTF", ["华文楷体"] = "STKAITI.TTF",
        ["STHeiti"] = "STHEITI.TTF", ["华文黑体"] = "STHEITI.TTF",
    };

    private static readonly object s_lock = new();
    private static bool s_installed;

    /// <summary>安装为 PdfSharp 全局解析器（幂等）。</summary>
    public static void Install()
    {
        lock (s_lock)
        {
            if (s_installed) return;
            GlobalFontSettings.FontResolver = s_instance;
            s_installed = true;
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic)
    {
        if (string.IsNullOrWhiteSpace(familyName)) return null;

        // 内嵌字体优先（faceName 即 OFD 字体资源名）
        if (s_embedded.ContainsKey(familyName))
            return new FontResolverInfo(familyName);

        if (s_systemFonts.TryGetValue(familyName, out var file))
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
            if (File.Exists(path)) return new FontResolverInfo(familyName);
        }

        // 未知字体：用宋体兜底，避免绘制失败（与 OfdFontCache 的最终兜底一致）
        if (s_systemFonts.TryGetValue("SimSun", out var fallback))
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), fallback);
            if (File.Exists(path)) return new FontResolverInfo("SimSun");
        }
        return null;
    }

    public byte[] GetFont(string faceName)
    {
        if (s_embedded.TryGetValue(faceName, out var data)) return data;
        if (s_systemFonts.TryGetValue(faceName, out var file))
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
            if (File.Exists(path)) return File.ReadAllBytes(path);
        }
        return Array.Empty<byte>();
    }
}
