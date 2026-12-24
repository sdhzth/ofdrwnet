using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NetOfd.Layout.Edit;

/// <summary>
/// 包映射（Dictionary）读写辅助：zip 解包/打包、路径解析、XML 序列化。
/// 供 <see cref="OfdAnnotator"/>、<see cref="OfdAttacher"/> 等映射式编辑器共用。
/// </summary>
internal static class ZipMapIO
{
    // ── 路径辅助 ─────────────────────────────────────────────────

    public static string Normalize(string p) =>
        (p ?? "").Trim().TrimStart('/').Replace('\\', '/');

    public static string ParentDir(string path)
    {
        var n = Normalize(path);
        var idx = n.LastIndexOf('/');
        return idx <= 0 ? "Doc_0" : n[..idx];
    }

    /// <summary>在包映射中解析资源位置（支持绝对与相对文档目录两种写法）。</summary>
    public static string? TryResolve(Dictionary<string, byte[]> map, string loc, string baseDir)
    {
        var n = Normalize(loc);
        if (n.Length == 0) return null;
        if (map.TryGetValue(n, out _)) return n;
        if (baseDir.Length > 0)
        {
            var alt = $"{baseDir}/{n}";
            if (map.TryGetValue(alt, out _)) return alt;
        }
        return null;
    }

    // ── XML 序列化 ───────────────────────────────────────────────

    public static XDocument LoadXml(Dictionary<string, byte[]> map, string path) =>
        XDocument.Parse(Encoding.UTF8.GetString(map[path]));

    /// <summary>
    /// 将 XElement 序列化为 UTF-8（无 BOM）且带 XML 声明的字节。
    /// <para>
    /// GB/T 33190-2016 §7.1 / GB/T 48666-2026 §6.2：包内各 XML 文档的根节点应声明
    /// <c>defaults</c> 前缀形式的 OFD 命名空间。此处是映射式编辑器产出 XML 的<b>唯一出口</b>，
    /// 故在此统一收口，保证编辑器写出的 OFD 与容器层产物一致。
    /// </para>
    /// <para>
    /// 注入在<b>已序列化的文本</b>上完成——LINQ-to-XML 追加命名空间声明会把元素前缀
    /// 改写为 <c>defaults</c> 前缀形式（违反「标识符宜为 ofd」），文本层注入是唯一可行路径。
    /// </para>
    /// </summary>
    public static byte[] ToUtf8Bytes(XElement root)
    {
        var doc = new XDocument(root);
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            OmitXmlDeclaration = false,
            Indent = false,
            NewLineHandling = NewLineHandling.None
        };
        using var ms = new MemoryStream();
        using (var w = XmlWriter.Create(ms, settings))
            doc.Save(w);
        return NetOfd.Core.OFDElement.NormalizeOfdXmlBytes(ms.ToArray(), NetOfd.Core.OFDElement.OfdNs.NamespaceName);
    }

    // ── zip 读写 ─────────────────────────────────────────────────

    public static Dictionary<string, byte[]> ReadZip(string path)
        => ReadZip(path, NetOfd.Core.OfdInputOptions.Default);

    public static Dictionary<string, byte[]> ReadZip(string path, NetOfd.Core.OfdInputOptions options)
    {
        try
        {
            return NetOfd.Core.OfdZipGuard.ReadAll(path, options);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FileNotFoundException)
        {
            throw new InvalidOperationException($"无法读取 OFD 文件「{path}」：不是有效的 ZIP/OFD 数据", ex);
        }
    }

    public static Dictionary<string, byte[]> ReadZip(byte[] bytes)
        => ReadZip(bytes, NetOfd.Core.OfdInputOptions.Default);

    public static Dictionary<string, byte[]> ReadZip(byte[] bytes, NetOfd.Core.OfdInputOptions options)
    {
        try
        {
            return NetOfd.Core.OfdZipGuard.ReadAll(bytes, options);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
        {
            throw new InvalidOperationException("无法读取 OFD 数据：不是有效的 ZIP/OFD 字节流", ex);
        }
    }

    public static void WriteZip(string path, Dictionary<string, byte[]> map, CompressionOptions? compression = null)
    {
        if (File.Exists(path)) File.Delete(path);
        using var za = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteEntries(za, map, compression);
    }

    public static byte[] WriteZipToBytes(Dictionary<string, byte[]> map, CompressionOptions? compression = null)
    {
        using var ms = new MemoryStream();
        using (var za = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            WriteEntries(za, map, compression);
        }
        return ms.ToArray();
    }

    private static void WriteEntries(ZipArchive za, Dictionary<string, byte[]> map, CompressionOptions? compression)
    {
        var opt = compression ?? CompressionOptions.Unchanged;
        // P1-L：已签文档中受摘要保护的文件（含内嵌图片）不得重编码，
        // 否则签名 References 校验必然失败 —— 对齐 Go outputSignatureProtection 的跳过策略。
        var protectedPaths = opt.Mode == OfdCompressionMode.Lossy
            ? GetSignatureProtectedPaths(map) : null;
        // K2：非 Unchanged 模式下把重复的大底纹颜色提取为共享 DrawParam（签名/版本/多文档自动跳过）。
        if (opt.Mode != OfdCompressionMode.Unchanged)
        {
            try { PatternPaintExtractor.Extract(map, protectedPaths ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase)); }
            catch { /* 提取失败不影响主写出流程 */ }
        }
        foreach (var kv in map)
        {
            byte[] content = kv.Value;
            // 仅有损模式重编码图片；无损模式图片字节原样，仅提升 ZIP 级别（不引入任何额外损失）
            if (opt.Mode == OfdCompressionMode.Lossy &&
                protectedPaths is not null && !protectedPaths.Contains(Normalize(kv.Key)))
                content = ImageCompressor.TryRecompress(kv.Key, kv.Value, opt) ?? kv.Value;
            var e = za.CreateEntry(kv.Key, opt.Mode == OfdCompressionMode.Unchanged
                ? System.IO.Compression.CompressionLevel.Optimal : opt.ZipLevel);
            // 确定性写出：ZipArchive.CreateEntry 默认写入当前时间，跨秒会导致同一份
            // 输入两次输出字节不同（DOS 时间字段）。对齐 Go archive/zip 零值时间戳
            // （1980-01-01），使相同 map 的 ZIP 字节稳定可复现。
            e.LastWriteTime = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
            using var s = e.Open();
            s.Write(content, 0, content.Length);
        }
    }

    /// <summary>
    /// P1-L：从包内签名描述文件提取 References/@FileRef（受摘要保护的文件）。
    /// 纯 XML 解析、不依赖 Sign 程序集；签名描述缺失/损坏时返回空集合（没有可保护的签名）。
    /// </summary>
    private static HashSet<string> GetSignatureProtectedPaths(Dictionary<string, byte[]> map)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in map)
        {
            var name = Normalize(kv.Key);
            var fileName = name[(name.LastIndexOf('/') + 1)..];
            if (!fileName.Equals("Signatures.xml", StringComparison.OrdinalIgnoreCase) &&
                !fileName.StartsWith("Signature", StringComparison.OrdinalIgnoreCase))
                continue;
            XElement root;
            try { root = XElement.Parse(Encoding.UTF8.GetString(kv.Value)); }
            catch { continue; }
            var baseDir = ParentDir(name);
            foreach (var reference in root.Descendants().Where(e => e.Name.LocalName == "Reference"))
            {
                var fileRef = reference.Attribute("FileRef")?.Value;
                if (string.IsNullOrWhiteSpace(fileRef)) continue;
                var normalized = Normalize(fileRef);
                // FileRef 通常是相对签名描述所在目录的路径
                result.Add(normalized.Contains('/') ? normalized : baseDir + "/" + normalized);
                result.Add(normalized); // 也存原值以兼容绝对路径写法
                // P1-L：保守保护——同名文件（任意目录）一律不重编码。
                // 签名安全优先于压缩率；误保护只意味着少压一点，漏保护会破坏签名。
                var leafName = normalized[(normalized.LastIndexOf('/') + 1)..];
                foreach (var key in map.Keys)
                {
                    var keyName = Normalize(key);
                    if (keyName.EndsWith("/" + leafName, StringComparison.OrdinalIgnoreCase))
                        result.Add(keyName);
                }
            }
        }
        return result;
    }

    private static byte[] ReadAll(Stream s)
    {
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
