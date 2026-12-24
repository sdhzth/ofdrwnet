using System;
using System.Collections.Generic;
using System.Linq;

namespace NetOfd.Core;

/// <summary>
/// 页范围表达式解析（对齐 Go ofdgo <c>ParsePageRange</c> / <c>exportPageIndices</c>）。
/// <para>
/// 表达式为一基页码、闭区间，逗号分隔，如 <c>"1-6,7,8-10"</c>；兼容中文逗号 <c>"，"</c> 与首尾空格。
/// 返回零基页索引，升序去重。越界、非法片段、空表达式均抛异常，不静默截断。
/// </para>
/// </summary>
public static class PageRange
{
    /// <summary>
    /// 解析页范围表达式为零基页索引（升序、去重）。
    /// </summary>
    /// <param name="expression">一基页码表达式，如 <c>"1-6,7,8-10"</c>；不可为 null/空白。</param>
    /// <param name="pageCount">文档总页数，必须大于 0。</param>
    /// <returns>升序去重的零基页索引。</returns>
    /// <exception cref="ArgumentNullException">表达式为 null。</exception>
    /// <exception cref="ArgumentException">表达式空白、含非法片段或区间越界。</exception>
    /// <exception cref="ArgumentOutOfRangeException">pageCount 小于等于 0。</exception>
    public static IReadOnlyList<int> Parse(string? expression, int pageCount)
    {
        if (expression is null) throw new ArgumentNullException(nameof(expression));
        if (pageCount <= 0) throw new ArgumentOutOfRangeException(nameof(pageCount), "文档总页数必须大于 0");
        if (string.IsNullOrWhiteSpace(expression))
            throw new ArgumentException("页范围表达式不能为空", nameof(expression));

        // 中文逗号统一为半角；按逗号切分，逐段解析
        var intervals = new List<(int Start, int End)>();
        foreach (var raw in expression.Replace('，', ',').Split(','))
        {
            var part = raw.Trim();
            if (part.Length == 0)
                throw new ArgumentException($"页范围表达式含空片段: \"{expression}\"", nameof(expression));

            var dash = part.IndexOf('-');
            int first;
            if (!int.TryParse(dash < 0 ? part : part[..dash].Trim(), out first))
                throw new ArgumentException($"无效的页范围片段: \"{part}\"", nameof(expression));

            int last = first;
            if (dash >= 0)
            {
                if (!int.TryParse(part[(dash + 1)..].Trim(), out last))
                    throw new ArgumentException($"无效的页范围片段: \"{part}\"", nameof(expression));
            }

            if (first < 1 || last < first || last > pageCount)
                throw new ArgumentException($"页范围 \"{part}\" 超出 1-{pageCount}", nameof(expression));

            intervals.Add((first - 1, last)); // 转零基、闭区间 [start, end)
        }

        return Expand(intervals);
    }

    /// <summary>
    /// 校验显式页索引并按原顺序去重（对齐 Go <c>exportPageIndices</c>）。
    /// 省略索引（null 或空）时返回全部页 0..pageCount-1。
    /// </summary>
    public static IReadOnlyList<int> NormalizeIndices(int pageCount, IReadOnlyList<int>? indices)
    {
        if (pageCount <= 0) throw new ArgumentOutOfRangeException(nameof(pageCount), "文档总页数必须大于 0");
        if (indices is null || indices.Count == 0)
            return Enumerable.Range(0, pageCount).ToArray();

        foreach (var i in indices)
            if (i < 0 || i >= pageCount)
                throw new ArgumentOutOfRangeException(nameof(indices), $"页码 {i} 越界（共 {pageCount} 页）");

        var seen = new HashSet<int>();
        var result = new List<int>(indices.Count);
        foreach (var i in indices)
            if (seen.Add(i)) result.Add(i);
        return result;
    }

    /// <summary>合并重叠区间并展开为零基索引（升序去重）。</summary>
    private static IReadOnlyList<int> Expand(List<(int Start, int End)> intervals)
    {
        intervals.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.End.CompareTo(b.End));
        var merged = new List<(int Start, int End)>();
        foreach (var cur in intervals)
        {
            if (merged.Count > 0 && cur.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, cur.End));
            else
                merged.Add(cur);
        }
        long total = 0;
        foreach (var (start, end) in merged) total += (long)end - start;
        if (total > int.MaxValue) throw new ArgumentException("页范围过大", nameof(intervals));
        var result = new List<int>((int)total);
        foreach (var (start, end) in merged)
            for (int i = start; i < end; i++) result.Add(i);
        return result;
    }
}
