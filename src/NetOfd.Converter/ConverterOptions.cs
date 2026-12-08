using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>
/// OFD 转图像的可选配置。
/// 对应 Java: org.ofdrw.converter.Config
/// </summary>
public class ConverterOptions
{
    /// <summary>
    /// 像素/毫米 (Pixels Per Millimeter)。默认 15，约等于 380 DPI。
    /// 等价于 Java ImageExporter 的默认 ppm=15。
    /// </summary>
    public double PPM { get; set; } = 15;

    /// <summary>
    /// 文字 Size 的缩放系数。
    /// <para>
    /// 本移植版写入器（NetOfd.Layout）将 TextObject 的 Size 字段直接以
    /// <b>毫米</b> 为单位写入（与 Java 版约定一致，但不同于 OFD 标准的“磅”）。
    /// 因此默认 1.0 表示“直接使用文件中的 Size 值（视为 mm）”。
    /// </para>
    /// <para>
    /// 若需要渲染标准合规 OFD（Size 单位为磅），请设为 25.4 / 72 ≈ 0.353，
    /// 将磅转换为毫米。
    /// </para>
    /// </summary>
    public double TextSizeScale { get; set; } = 1.0;

    /// <summary>页面背景色，默认白色。</summary>
    public SKColor Background { get; set; } = SKColors.White;

    /// <summary>是否抗锯齿，默认 true。</summary>
    public bool AntiAlias { get; set; } = true;

    /// <summary>
    /// SVG 输出时文本是否转为字形轮廓路径。默认 <c>true</c>。
    /// <para>
    /// <c>true</c>（推荐）：字形以内嵌轮廓 <c>&lt;path&gt;</c> 输出。视觉与光栅渲染完全一致、
    /// 跨机器不依赖查看端字体（旧 <c>&lt;text&gt;</c> 方式在未装楷体/宋体的环境会退化为替代字体），
    /// 且绕开 SKSvgCanvas 每次 DrawText 调用 ~6-15ms 的固定序列化开销（SVG 导出快一个数量级）；
    /// 代价是文件体积增大且文字不可选中复制。
    /// </para>
    /// <para>
    /// <c>false</c>：保持旧的 <c>&lt;text&gt;</c> 元素（文字可选中、文件小），性能与旧版一致。
    /// </para>
    /// </summary>
    public bool SvgTextAsPath { get; set; } = true;

    /// <summary>
    /// PDF 输出时文字是否转为字形轮廓路径。默认 <c>true</c>。
    /// <para>
    /// 文字转为轮廓后不再依赖嵌入字体：999.ofd 实测 PDF 体积 16.8MB → 1.34MB、
    /// 生成耗时 6-12s → 0.1s，且不同 PDF 查看器的字体渲染/缩放表现一致
    /// （避免放大后文字发虚、彩色重影）。适合发票/票据等以打印和视觉保真为主的场景。
    /// </para>
    /// <para>
    /// 设为 <c>false</c> 可保留可选中/可检索文字（Skia 会嵌入完整中文字体，
    /// 体积与耗时会显著增加）。
    /// </para>
    /// </summary>
    public bool PdfTextAsPath { get; set; } = true;
}
