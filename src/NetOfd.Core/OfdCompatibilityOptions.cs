namespace NetOfd.Core;

/// <summary>
/// OFD 包内路径兼容策略。
/// <para>
/// 历史行为：路径查找一律大小写不敏感（OrdinalIgnoreCase），且大小写回退命中多个候选时
/// 直接取字典枚举的第一个——两个仅大小写不同的条目可能导致随机解析到错误文件。
/// 本选项提供严格模式与歧义拒绝，默认保持旧行为不影响既有调用方。
/// </para>
/// </summary>
public sealed class OfdCompatibilityOptions
{
    /// <summary>默认策略：宽松（历史行为）。</summary>
    public static OfdCompatibilityOptions Default { get; } = new();

    /// <summary>严格策略：路径大小写敏感，且拒绝有歧义的大小写回退。</summary>
    public static OfdCompatibilityOptions Strict { get; } = new()
    {
        PathComparison = System.StringComparison.Ordinal,
        RejectAmbiguousCaseInsensitiveMatch = true,
    };

    /// <summary>路径比较方式。默认 OrdinalIgnoreCase（历史行为）。</summary>
    public System.StringComparison PathComparison { get; init; } = System.StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// 是否允许大小写不敏感回退。默认 true（历史行为）。
    /// 仅当 <see cref="PathComparison"/> 为 Ordinal 时才有意义。
    /// </summary>
    public bool EnableCaseInsensitiveFallback { get; init; } = true;

    /// <summary>
    /// 大小写回退命中多个候选（如 a.xml 与 A.xml）时是否拒绝（抛异常）。
    /// 默认 false（历史行为：取第一个）。严格模式建议开启。
    /// </summary>
    public bool RejectAmbiguousCaseInsensitiveMatch { get; init; }

    /// <summary>按当前策略比较两个路径片段。</summary>
    public bool PathEquals(string a, string b) => string.Equals(a, b, PathComparison);

    /// <summary>按当前策略判断路径是否以给定前缀开头。</summary>
    public bool PathStartsWith(string value, string prefix) => value.StartsWith(prefix, PathComparison);
}
