using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace NetOfd.Core;

/// <summary>
/// 有界的 OFD ZIP 读取器：所有解压读取都经此入口，防止 zip bomb / 声明值造假 / OOM。
/// <para>
/// 防护三层：
/// 1. 读条目前查 <see cref="ZipArchiveEntry.Length"/>（声明值），超限时快速失败；
/// 2. 读条目时用限长流兜底，实际解压字节超过声明值或 <see cref="OfdInputOptions.MaxEntryBytes"/> 即失败
///    （防 Central Directory 伪造小 Length）；
/// 3. 累计解压总量与条目数全局记账。
/// </para>
/// </summary>
public static class OfdZipGuard
{
    // ZIP 本地文件头签名 PK\003\004。带自解压前缀（SFX/前导字节）的 OFD 需先定位再读，
    // 对齐 Java ZipUtil.skipNonZipPrefix / findDataStartInBytes。
    private static ReadOnlySpan<byte> LocalHeaderSignature => new byte[] { 0x50, 0x4B, 0x03, 0x04 };

    /// <summary>在字节数组中定位第一个 ZIP 本地文件头偏移；未找到返回 -1。</summary>
    public static int FindLocalHeaderOffset(byte[] bytes)
        => FindLocalHeaderOffset(bytes.AsSpan());

    /// <summary>在字节跨度中定位第一个 ZIP 本地文件头偏移；未找到返回 -1。</summary>
    public static int FindLocalHeaderOffset(ReadOnlySpan<byte> data)
    {
        var sig = LocalHeaderSignature;
        if (data.Length < sig.Length) return -1;
        for (int i = 0; i <= data.Length - sig.Length; i++)
            if (data.Slice(i, sig.Length).SequenceEqual(sig)) return i;
        return -1;
    }

    /// <summary>
    /// 在可 Seek 流中按块定位第一个 ZIP 本地文件头偏移（保留跨块 3 字节 carry）。
    /// 未找到返回 0；不移动流的最终位置由调用方重置。
    /// </summary>
    public static long FindLocalHeaderOffset(Stream stream)
    {
        if (!stream.CanSeek) return 0;
        long origin = stream.Position;
        const int window = 65536;
        long length = stream.Length - origin;
        if (length <= 0) return 0;
        int bufferSize = (int)Math.Min(window, length);
        var buffer = new byte[bufferSize];
        long basePos = origin;
        int carry = 0;
        try
        {
            while (true)
            {
                stream.Position = basePos;
                int read = stream.Read(buffer, carry, buffer.Length - carry);
                if (read <= 0) return 0;
                int filled = carry + read;
                int idx = FindLocalHeaderOffset(buffer.AsSpan(0, filled));
                if (idx >= 0) return basePos - carry + idx;
                carry = Math.Min(3, filled);
                if (carry > 0)
                    Buffer.BlockCopy(buffer, filled - carry, buffer, 0, carry);
                basePos += read;
            }
        }
        finally { stream.Position = origin; }
    }

    /// <summary>读取 ZIP 全部条目到字典（键为 FullName，Ordinal 比较）。</summary>
    public static Dictionary<string, byte[]> ReadAll(string path, OfdInputOptions? options = null)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));
        var opt = options ?? OfdInputOptions.Default;
        opt.CheckInputSize(new FileInfo(path).Length);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long start = FindLocalHeaderOffset(fs);
        using var payload = ExtractPayload(fs, start);
        using var za = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        return ReadEntries(za, opt);
    }

    /// <summary>ZIP 中央目录的条目偏移以 ZIP 起点为基准；带前缀时必须切出纯 ZIP 段，
    /// 不能只在原流上 seek，否则偏移错位。未找到前缀时直接返回原流位置 0。</summary>
    private static Stream ExtractPayload(Stream src, long start)
    {
        if (start <= 0) return src;
        src.Position = start;
        var ms = new MemoryStream();
        src.CopyTo(ms);
        ms.Position = 0;
        return ms;
    }
    /// <summary>读取 ZIP 字节流的全部条目到字典。</summary>
    public static Dictionary<string, byte[]> ReadAll(byte[] bytes, OfdInputOptions? options = null)
    {
        if (bytes is null) throw new ArgumentException("输入字节为空（null）");
        if (bytes.Length == 0) throw new InvalidDataException("输入为空字节数组");
        var opt = options ?? OfdInputOptions.Default;
        opt.CheckInputSize(bytes.Length);
        int start = FindLocalHeaderOffset(bytes);
        // ZIP 中央目录记录的条目偏移以 ZIP 起点为基准；带前缀时必须切出纯 ZIP 段，
        // 不能只在原字节流上 seek（否则偏移错位）。
        var payload = start > 0 ? bytes.AsSpan(start).ToArray() : bytes;
        using var ms = new MemoryStream(payload, writable: false);
        using var za = new ZipArchive(ms, ZipArchiveMode.Read);
        return ReadEntries(za, opt);
    }

    /// <summary>读取 ZIP 流的全部条目到字典（不检查输入长度，流可能不可 Seek）。</summary>
    public static Dictionary<string, byte[]> ReadAll(Stream stream, OfdInputOptions? options = null)
    {
        if (stream is null) throw new ArgumentNullException(nameof(stream));
        var opt = options ?? OfdInputOptions.Default;
        long start = FindLocalHeaderOffset(stream);
        using var payload = ExtractPayload(stream, start);
        using var za = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        return ReadEntries(za, opt);
    }

    private static Dictionary<string, byte[]> ReadEntries(ZipArchive za, OfdInputOptions opt)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long total = 0;
        int count = 0;
        foreach (var e in za.Entries)
        {
            if (opt.MaxEntries is int maxEntries && count >= maxEntries)
                throw new OfdInputLimitException($"ZIP 条目数超过上限 {maxEntries}（MaxEntries）");
            count++;

            if (e.FullName.EndsWith("/", StringComparison.Ordinal)) continue;

            long declared = e.Length;
            CheckEntryLimit(declared, opt, e.FullName, "声明长度");
            if (opt.MaxTotalUncompressedBytes is long maxTotal && total + declared > maxTotal)
                throw new OfdInputLimitException(
                    $"ZIP 解压总量将超过上限 {maxTotal} 字节（MaxTotalUncompressedBytes）");

            using var s = e.Open();
            var data = ReadLimited(s, declared, opt, e.FullName);
            total += data.Length;
            map[e.FullName] = data;
        }
        return map;
    }

    private static void CheckEntryLimit(long size, OfdInputOptions opt, string name, string kind)
    {
        if (opt.MaxEntryBytes is long max && size > max)
            throw new OfdInputLimitException(
                $"ZIP 条目「{name}」{kind} {size} 字节，超过上限 {max} 字节（MaxEntryBytes）");
    }

    private static byte[] ReadLimited(Stream src, long declared, OfdInputOptions opt, string name)
    {
        // 上限取 min(声明值+1, MaxEntryBytes) —— 多读 1 字节用于检测声明值造假。
        long cap = declared < 0 ? long.MaxValue : declared + 1;
        if (opt.MaxEntryBytes is long max)
            cap = Math.Min(cap, max + 1);
        if (opt.MaxTotalUncompressedBytes is long totalMax)
            cap = Math.Min(cap, totalMax + 1);

        using var ms = new MemoryStream(declared > 0 && declared <= int.MaxValue ? (int)declared : 4096);
        var buf = new byte[81920];
        long read = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            read += n;
            if (read > cap)
                throw new OfdInputLimitException(
                    $"ZIP 条目「{name}」实际解压字节数超过声明值/上限（{declared} 字节），疑似 zip bomb");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
