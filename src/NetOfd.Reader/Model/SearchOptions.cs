namespace NetOfd.Reader.Model;

/// <summary>
/// 关键字搜索选项（对齐 ofdgo <c>SearchOptions</c>）。
/// <para>通过 <see cref="KeywordExtractor.FindKeywordWithOptions(string, SearchOptions)"/> 使用；
/// 原有的 <c>GetKeywordPositionList</c> / <c>FindKeyword</c> 不受影响（等价于全默认选项）。</para>
/// </summary>
public sealed class SearchOptions
{
    /// <summary>
    /// 是否区分大小写。默认 <c>true</c>（与既有精确搜索行为一致）。
    /// <para>注意：ofdgo 零值为 false，此处为保持 NetOfd 既有行为不变取 true。</para>
    /// </summary>
    public bool CaseSensitive { get; set; } = true;

    /// <summary>是否按正则表达式匹配 keyword。默认 false。</summary>
    public bool Regex { get; set; }

    /// <summary>正则匹配超时，默认 1 秒，防止灾难性回溯。</summary>
    public TimeSpan RegexTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 是否要求全词匹配（匹配片段前后须为非单词字符）。默认 false。
    /// 与 <see cref="Regex"/> 可组合（对正则命中结果再校验边界）。
    /// </summary>
    public bool WholeWord { get; set; }
    /// <summary>
    /// 是否允许跨 TextCode 断词拼接（既有行为）。默认 true。
    /// <para>增强匹配（正则/忽略大小写）作用于单个 TextCode 内；断词拼接仍按原精确逻辑执行。</para>
    /// </summary>
    public bool CrossLine { get; set; } = true;
}
