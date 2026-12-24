using System;
using System.Linq;
using NetOfd.Core;
using Xunit;

namespace NetOfd.Tests.Core;

/// <summary>P1-R11：页范围表达式解析（对齐 Go ofdgo ParsePageRange / exportPageIndices）。</summary>
public class PageRangeTest
{
    [Fact]
    public void Parse_SinglePage_ReturnsZeroBased()
    {
        Assert.Equal(new[] { 0 }, PageRange.Parse("1", 10));
        Assert.Equal(new[] { 9 }, PageRange.Parse("10", 10));
    }

    [Fact]
    public void Parse_Intervals_AndMixed()
    {
        Assert.Equal(new[] { 0, 1, 2, 6, 7, 8, 9 }, PageRange.Parse("1-3,7-10", 10));
        Assert.Equal(new[] { 2, 6, 7 }, PageRange.Parse("3,7-8", 10));
    }

    [Fact]
    public void Parse_ChineseComma_AndWhitespace()
    {
        Assert.Equal(new[] { 0, 1, 4 }, PageRange.Parse(" 1 - 2 ， 5 ", 10));
    }

    [Fact]
    public void Parse_UnsortedAndOverlapping_DedupAndSort()
    {
        // 乱序 + 重叠 + 重复：合并区间后升序去重
        Assert.Equal(new[] { 1, 2, 3, 4, 7 }, PageRange.Parse("8,2-5,4-5,3", 10));
    }

    [Fact]
    public void Parse_OutOfRange_Throws()
    {
        Assert.Throws<ArgumentException>(() => PageRange.Parse("0", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("-1", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("3-2", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("11", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("8-11", 10));
    }

    [Fact]
    public void Parse_Malformed_Throws()
    {
        Assert.Throws<ArgumentException>(() => PageRange.Parse("", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("   ", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("1,,3", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("1-", 10));
        Assert.Throws<ArgumentException>(() => PageRange.Parse("a-b", 10));
        Assert.Throws<ArgumentNullException>(() => PageRange.Parse(null!, 10));
        Assert.Throws<ArgumentOutOfRangeException>(() => PageRange.Parse("1", 0));
    }

    [Fact]
    public void NormalizeIndices_Omitted_ReturnsAllPages()
    {
        Assert.Equal(Enumerable.Range(0, 5), PageRange.NormalizeIndices(5, null));
        Assert.Equal(Enumerable.Range(0, 5), PageRange.NormalizeIndices(5, Array.Empty<int>()));
    }

    [Fact]
    public void NormalizeIndices_Dedup_KeepsFirstOccurrence()
    {
        Assert.Equal(new[] { 2, 0, 4 }, PageRange.NormalizeIndices(5, new[] { 2, 0, 2, 4, 0 }));
    }
}
