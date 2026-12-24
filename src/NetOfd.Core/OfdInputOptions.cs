using System;
using System.IO;

namespace NetOfd.Core;

/// <summary>
/// OFD 输入资源上限（防 zip bomb / 超大条目 / 输入过大导致 OOM）。
/// <para>
/// 对标 Go 版 <c>InputOptions.MaxSize/MemoryLimit</c>。默认值面向正常电子病历 OFD：
/// 单文件 256 MB、单条目 128 MB、解压总量 512 MB、条目数 8192。
/// 全部字段为可空，null 表示"不限制该维度"，便于渐进式接入。
/// </para>
/// </summary>
public sealed class OfdInputOptions
{
    /// <summary>默认策略（有界）。</summary>
    public static OfdInputOptions Default { get; } = new();

    /// <summary>不限制策略（兼容旧行为，仅用于显式信任的输入）。</summary>
    public static OfdInputOptions Unlimited { get; } = new()
    {
        MaxInputBytes = null,
        MaxEntryBytes = null,
        MaxTotalUncompressedBytes = null,
        MaxEntries = null,
    };

    /// <summary>输入 OFD 文件/字节流的最大长度。null = 不限制。默认 256 MB。</summary>
    public long? MaxInputBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>单个 ZIP 条目解压后的最大字节数。null = 不限制。默认 128 MB。</summary>
    public long? MaxEntryBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>所有条目解压后累计字节数上限。null = 不限制。默认 512 MB。</summary>
    public long? MaxTotalUncompressedBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>ZIP 条目数量上限。null = 不限制。默认 8192。</summary>
    public int? MaxEntries { get; init; } = 8192;

    /// <summary>对输入字节长度做前置检查。</summary>
    /// <exception cref="OfdInputLimitException">超过 <see cref="MaxInputBytes"/></exception>
    public void CheckInputSize(long bytes)
    {
        if (MaxInputBytes is long max && bytes > max)
            throw new OfdInputLimitException(
                $"输入 OFD 数据 {bytes} 字节，超过上限 {max} 字节（MaxInputBytes）");
    }
}

/// <summary>输入资源超限异常。调用方可捕获并给出友好提示。</summary>
public sealed class OfdInputLimitException : IOException
{
    public OfdInputLimitException(string message) : base(message) { }
}
