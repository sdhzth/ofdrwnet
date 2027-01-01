using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace NetOfd.Pkg.Container;

/// <summary>
/// OFD 包（ZIP）解压工具。
/// 对应 Java: org.ofdrw.reader.ZipUtil
/// <para>
/// 与 <see cref="ZipFile.ExtractToDirectory(string, string)"/> 相比，本工具提供三项
/// OFD 实战必需的防护（Java 版均具备，.NET BCL 版缺失）：
/// <list type="number">
/// <item><b>Zip Slip 路径穿越防护</b>：拒绝 <c>../</c> 形式的条目名，防止写穿解压根目录；</item>
/// <item><b>异常结尾容错</b>：部分 OFD 生成器产出的压缩包结尾不完整，读取到 <c>EndOfStreamException</c>
/// / <c>InvalidDataException</c> 时<b>忽略并保持已解压内容</b>，而不是整包失败；</item>
/// <item><b>条目名编码可配置</b>：默认 UTF-8；当条目未置 UTF-8 标志位（bit 11）而实际为 GBK 时，
/// 设 <see cref="DefaultEncoding"/> 为 GBK 即可正确解码中文条目名。</item>
/// </list>
/// </para>
/// </summary>
public static class ZipUtil
{
    /// <summary>
    /// 解压默认字符集，默认 UTF-8。
    /// <para>若压缩包条目设置了 UTF-8 标志位，.NET 仍优先按 UTF-8 解码，
    /// 因此设为 GBK 只会影响未置位（多为老旧国产工具生成）的条目，是安全的回退。</para>
    /// </summary>
    public static Encoding DefaultEncoding { get; set; } = Encoding.UTF8;

    /// <summary>解压到指定目录（按文件路径）。</summary>
    /// <param name="zipPath">待解压的压缩包路径</param>
    /// <param name="descDir">解压目标目录</param>
    /// <exception cref="IOException">压缩包不存在，或条目名非法（路径穿越）</exception>
    public static void UnZipFiles(string zipPath, string descDir)
        => UnZipFiles(zipPath, descDir, null);

    /// <summary>解压到指定目录（按文件路径，带资源上限）。</summary>
    public static void UnZipFiles(string zipPath, string descDir, NetOfd.Core.OfdInputOptions? options)
    {
        if (!File.Exists(zipPath))
            throw new IOException("解压文件不存在: " + zipPath);
        if (string.IsNullOrWhiteSpace(descDir)) throw new ArgumentException("解压目标目录不能为空", nameof(descDir));
        var opt = options ?? NetOfd.Core.OfdInputOptions.Default;
        opt.CheckInputSize(new FileInfo(zipPath).Length);

        var root = Path.GetFullPath(descDir);
        Directory.CreateDirectory(root);

        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var za = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: DefaultEncoding);
        var files = PlanEntries(za, root, opt);
        // 实测中解压耗时的大头是"每条目一个文件"的落盘开销（解压本身仅占 ~10%），
        // 因此条目数较多时按文件并行写盘（每个工作线程各自打开归档，ZipArchive 非线程安全）。
        if (files.Count >= 4 && Environment.ProcessorCount > 1)
            ExtractParallel(zipPath, za.Entries.Count, files, opt);
        else
            ExtractSequential(za, files, opt);
    }

    /// <summary>解压到指定目录（按流）。</summary>
    /// <param name="src">压缩包数据流（需可读取）</param>
    /// <param name="descDir">解压目标目录</param>
    /// <exception cref="IOException">条目名非法（路径穿越）</exception>
    public static void UnZipFiles(Stream src, string descDir)
        => UnZipFiles(src, descDir, (NetOfd.Core.OfdInputOptions?)null);

    /// <summary>解压到指定目录（按流，带资源上限）。</summary>
    public static void UnZipFiles(Stream src, string descDir, NetOfd.Core.OfdInputOptions? options)
    {
        if (src is null) throw new ArgumentNullException(nameof(src));
        if (string.IsNullOrWhiteSpace(descDir)) throw new ArgumentException("解压目标目录不能为空", nameof(descDir));
        var opt = options ?? NetOfd.Core.OfdInputOptions.Default;

        // 规范化解压根目录（去结尾分隔符），用于后续路径穿越判定
        var root = Path.GetFullPath(descDir);
        Directory.CreateDirectory(root);

        using var za = new ZipArchive(src, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: DefaultEncoding);
        var files = PlanEntries(za, root, opt);
        ExtractSequential(za, files, opt);
    }

    /// <summary>待解压文件条目（预扫描阶段生成：索引 + 条目名 + 目标路径）。</summary>
    private readonly struct EntryPlan
    {
        public readonly int Index;
        public readonly string Name;
        public readonly string Dest;
        public EntryPlan(int index, string name, string dest) { Index = index; Name = name; Dest = dest; }
    }

    /// <summary>解压实际字节计数（跨工作线程共享，供总量上限判定）。</summary>
    private sealed class ExtractCounters { public long Total; }

    /// <summary>单个工作线程的归档句柄 + 写缓冲（ZipArchive 读模式不支持并发访问同一实例）。</summary>
    private sealed class WorkerArchive : IDisposable
    {
        private readonly FileStream _fs;
        private readonly ZipArchive _za;
        public readonly byte[] Buf = new byte[65536];
        private readonly int _entryCount;

        public WorkerArchive(string zipPath, int entryCount)
        {
            _entryCount = entryCount;
            _fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            _za = new ZipArchive(_fs, ZipArchiveMode.Read, leaveOpen: true, entryNameEncoding: DefaultEncoding);
        }

        public ZipArchiveEntry GetEntry(in EntryPlan item)
        {
            var entries = _za.Entries;
            if ((uint)item.Index < (uint)entries.Count && entries[item.Index].FullName == item.Name)
                return entries[item.Index];
            // 索引失配（理论上不会发生）时按名称回退查找
            return _za.GetEntry(item.Name)
                   ?? throw new IOException($"解压失败：归档中缺少条目「{item.Name}」");
        }

        public void Dispose() { _za.Dispose(); _fs.Dispose(); }
    }

    /// <summary>
    /// 预扫描并校验全部条目：条目数/单条目/总量上限、Zip Slip 路径穿越。
    /// 校验在任何写盘之前完成，避免非法压缩包在半途留下部分文件。
    /// </summary>
    private static List<EntryPlan> PlanEntries(ZipArchive za, string root, NetOfd.Core.OfdInputOptions opt)
    {
        var files = new List<EntryPlan>(za.Entries.Count);
        // 目录只在「全部条目校验通过」之后才创建（见方法尾部），
        // 避免非法包（路径穿越/超限）在报错前已留下部分目录树。
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        int count = 0;
        int idx = 0;
        foreach (var entry in za.Entries)
        {
            int entryIndex = idx++;
            if (opt.MaxEntries is int maxEntries && count >= maxEntries)
                throw new NetOfd.Core.OfdInputLimitException($"ZIP 条目数超过上限 {maxEntries}（MaxEntries）");
            count++;
            var size = entry.Length;
            if (opt.MaxEntryBytes is long maxEntry && size > maxEntry)
                throw new NetOfd.Core.OfdInputLimitException(
                    $"ZIP 条目「{entry.FullName}」声明长度 {size} 字节，超过上限 {maxEntry} 字节（MaxEntryBytes）");
            if (opt.MaxTotalUncompressedBytes is long maxTotal && total + size > maxTotal)
                throw new NetOfd.Core.OfdInputLimitException(
                    $"ZIP 解压总量将超过上限 {maxTotal} 字节（MaxTotalUncompressedBytes）");
            total += size;
            string name = entry.FullName;
            if (string.IsNullOrEmpty(name)) continue;

            // ── 1. 路径穿越防护（Zip Slip）──────────────────────
            string dest;
            try
            {
                dest = Path.GetFullPath(Path.Combine(root, name.Replace('\\', '/')));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new IOException($"不合法的路径：{name}", e);
            }

            if (!IsUnderRoot(dest, root))
                throw new IOException($"不合法的路径：{name}");

            // ── 2. 目录条目 ────────────────────────────────────
            if (name.EndsWith("/", StringComparison.Ordinal))
            {
                dirs.Add(dest);
                continue;
            }

            // ── 3. 文件条目 ────────────────────────────────────
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(parent)) dirs.Add(parent);
            files.Add(new EntryPlan(entryIndex, name, dest));
        }
        foreach (var dir in dirs)
            Directory.CreateDirectory(dir);
        return files;
    }

    /// <summary>顺序解压（流输入 / 条目很少时；逐条解压，遇"结尾不完整"即停止）。</summary>
    private static void ExtractSequential(ZipArchive za, List<EntryPlan> files, NetOfd.Core.OfdInputOptions opt)
    {
        var buf = new byte[65536];
        var ctr = new ExtractCounters();
        foreach (var item in files)
        {
            if (ExtractOne(za.Entries[item.Index], item, opt, buf, ctr))
                break; // 仅"压缩包结尾不完整"可容错
        }
    }

    /// <summary>并行解压（文件输入且条目较多时；每工作线程独立归档句柄）。</summary>
    private static void ExtractParallel(string zipPath, int entryCount, List<EntryPlan> files, NetOfd.Core.OfdInputOptions opt)
    {
        var ctr = new ExtractCounters();
        var firstError = new Exception?[1];
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };
        Parallel.ForEach(
            files, po,
            () => new WorkerArchive(zipPath, entryCount),
            (item, loopState, ws) =>
            {
                if (Volatile.Read(ref firstError[0]) is not null) { loopState.Stop(); return ws; }
                try
                {
                    ExtractOne(ws.GetEntry(item), item, opt, ws.Buf, ctr);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError[0], ex, null);
                    loopState.Stop();
                }
                return ws;
            },
            ws => ws.Dispose());

        if (Volatile.Read(ref firstError[0]) is Exception err)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
    }

    /// <summary>
    /// 解压单个文件条目。返回 true 表示命中"压缩包结尾不完整"（已忽略，调用方决定是否继续）。
    /// <para>P1-I：实际解压字节有界化，不再裸用 ExtractToFile（只查声明长度）。
    /// 逐条写入并在读取流上计数字节；超出上限立即抛，避免 zip bomb 打爆磁盘。</para>
    /// </summary>
    private static bool ExtractOne(ZipArchiveEntry entry, in EntryPlan item,
        NetOfd.Core.OfdInputOptions opt, byte[] buf, ExtractCounters ctr)
    {
        try
        {
            using var entryStream = entry.Open();
            using var dst = new FileStream(item.Dest, FileMode.Create, FileAccess.Write, FileShare.None);
            long written = 0;
            int n;
            while ((n = entryStream.Read(buf, 0, buf.Length)) > 0)
            {
                written += n;
                if (opt.MaxEntryBytes is long maxEntryBytes && written > maxEntryBytes)
                    throw new NetOfd.Core.OfdInputLimitException(
                        $"ZIP 条目「{item.Name}」实际解压 {written} 字节，超过单条目上限 {maxEntryBytes}（MaxEntryBytes），疑似 zip bomb");
                if (opt.MaxTotalUncompressedBytes is long totalLimit &&
                    Interlocked.Add(ref ctr.Total, n) > totalLimit)
                    throw new NetOfd.Core.OfdInputLimitException(
                        $"ZIP 解压总量将超过上限 {totalLimit} 字节（MaxTotalUncompressedBytes）");
                dst.Write(buf, 0, n);
            }
            return false;
        }
        catch (Exception e) when (e is EndOfStreamException || (e is InvalidDataException && IsTruncatedTailOnly(e)))
        {
            // 仅"压缩包结尾不完整"可容错；CRC 错误等 InvalidDataException 必须冒泡，
            // 否则损坏/篡改内容会被静默当成正常解压结果。
            return true;
        }
    }

    /// <summary>判断目标路径是否位于解压根目录之内（含根自身）。</summary>
    private static bool IsUnderRoot(string dest, string root)
    {
        var cmp = StringComparison.Ordinal;
        if (dest.Equals(root, cmp)) return true;

        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return dest.StartsWith(prefix, cmp);
    }

    /// <summary>
    /// P1-I：仅当异常链中明确是"结尾不完整"时才容错。
    /// <para>CRC 校验失败（"CRC"/"checksum"）代表数据损坏或篡改，必须冒泡，不能当结尾忽略。</para>
    /// </summary>
    private static bool IsTruncatedTailOnly(Exception e)
    {
        for (Exception? cur = e; cur is not null; cur = cur.InnerException)
        {
            var msg = cur.Message;
            if (msg.Contains("CRC", StringComparison.OrdinalIgnoreCase) ||
                msg.Contains("checksum", StringComparison.OrdinalIgnoreCase))
                return false;
            if (cur is EndOfStreamException) return true;
            if (cur is InvalidDataException &&
                (msg.Contains("end of", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("truncat", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("central directory", StringComparison.OrdinalIgnoreCase) ||
                 msg.Contains("catalog", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}
