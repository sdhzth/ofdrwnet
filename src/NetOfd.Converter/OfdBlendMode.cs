using System;

namespace NetOfd.Converter;

/// <summary>
/// OFD <c>DrawParam/@Composite</c> 混合模式 → PDF <c>ExtGState /BM</c> 名称映射。
/// <para>
/// OFD 规范（GB/T 33190）与 PDF 32000 的混合模式集合基本一致；Java ofdrw 的
/// <c>org.ofdrw.converter.renderer.BlendMode</c> 与 PDFBox <c>BlendMode</c> 同名同义。
/// 这里采用「白名单 + 未知值不写出」策略：未知值写进 PDF 会产生阅读器解析错误，
/// 宁可退化为 Normal（缺省语义）也不生成非法名称。
/// </para>
/// </summary>
internal static class OfdBlendMode
{
    /// <summary>Normal（缺省）在 PDF 中无需显式写出 /BM。</summary>
    public const string Normal = "Normal";

    /// <summary>
    /// 映射到 PDF 混合模式名称。
    /// </summary>
    /// <param name="composite">OFD Composite 值（可含空格/大小写混写）。</param>
    /// <param name="pdfName">PDF /BM 名称；Normal 或未知值也返回 "Normal"。</param>
    /// <returns>true 表示识别到有效混合模式；false 表示未知值（调用方应退化为不写 /BM）。</returns>
    public static bool TryMapToPdf(string? composite, out string pdfName)
    {
        pdfName = Normal;
        if (string.IsNullOrWhiteSpace(composite)) return true; // 未声明 = Normal

        // 去掉分隔符与大小写差异：ColorDodge / Color Dodge / color-dodge 都接受
        string key = composite.Replace(" ", "").Replace("-", "").Replace("_", "");
        pdfName = key.ToLowerInvariant() switch
        {
            "normal" => Normal,
            "multiply" => "Multiply",
            "screen" => "Screen",
            "overlay" => "Overlay",
            "darken" => "Darken",
            "lighten" => "Lighten",
            "colordodge" => "ColorDodge",
            "colorburn" => "ColorBurn",
            "hardlight" => "HardLight",
            "softlight" => "SoftLight",
            "difference" => "Difference",
            "exclusion" => "Exclusion",
            "hue" => "Hue",
            "saturation" => "Saturation",
            "color" => "Color",
            "luminosity" => "Luminosity",
            _ => Normal
        };
        return pdfName != Normal || key.Equals("normal", StringComparison.OrdinalIgnoreCase);
    }
}
