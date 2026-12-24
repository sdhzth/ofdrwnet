namespace NetOfd.Reader;

/// <summary>
/// 纯文本导出的段落/换行判定选项（P1-R2）。
/// <para>
/// 几何判定移植自 ofdgo <c>textRunSeparator</c>：根据相邻 TextCode 的基线方向、
/// 字高与空间距离决定两个片段之间应拼接空串、空格还是换行，从而还原段落结构。
/// </para>
/// </summary>
public sealed class TextLayoutOptions
{
    /// <summary>TextCode 未声明字号时使用的默认字高（mm）。OFD 规范默认 9。</summary>
    public double DefaultFontSize { get; init; } = 9.0;

    /// <summary>相邻行高差异超过该倍数时判定为不同行（Go: maxH &gt; refH*3）。</summary>
    public double MaxHeightRatio { get; init; } = 3.0;

    /// <summary>垂直方向偏移超过字高的该比例时判定换行（Go: perp &gt; maxH*0.45）。</summary>
    public double PerpendicularRatio { get; init; } = 0.45;

    /// <summary>沿阅读方向的间隔超过字高该倍数时判定换行（Go: along &gt; maxH*2.5）。</summary>
    public double MaxGapRatio { get; init; } = 2.5;

    /// <summary>沿阅读方向的间隔小于字高该倍数时视为回退换行（Go: along &lt; -refH*0.35）。</summary>
    public double MinGapRatio { get; init; } = -0.35;

    /// <summary>西文词间空格阈值（Go: along ≥ refH*0.32）。</summary>
    public double WordSpaceRatio { get; init; } = 0.32;

    /// <summary>中文词间空格阈值（Go: CJK → refH*0.65）。</summary>
    public double CjkWordSpaceRatio { get; init; } = 0.65;

    /// <summary>是否跳过纯空白片段，默认 true。</summary>
    public bool SkipBlank { get; init; } = true;

    public static TextLayoutOptions Default { get; } = new();
}
