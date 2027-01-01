using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace NetOfd.Pkg.Container;

/// <summary>
/// 虚拟容器 - OFD 包内的内存虚拟文件系统节点。
/// 对应 Java: org.ofdrw.pkg.container.VirtualContainer
/// 
/// 每个 VirtualContainer 代表 OFD ZIP 包内的一个"目录"。
/// - fileCache: 缓存已加载/创建的 XML 文件（XElement）
/// - dirCache:  缓存子目录（VirtualContainer）
/// - rawFiles:  缓存二进制文件（图片、字体等）
/// - physicalPath: 对应磁盘上的临时目录路径（读取时使用）
/// </summary>
public class VirtualContainer : IDisposable
{
    // 标识是否已释放（供子类使用）
    private bool _vcDisposed;
    // ── 容器名称（目录名）───────────────────────────────────
    public string Name { get; }

    // ── 父容器 ──────────────────────────────────────────────
    public VirtualContainer? Parent { get; internal set; }

    /// <summary>
    /// 全局路径兼容策略（P1-正确率）。默认宽松保持历史行为；
    /// 设为 <see cref="NetOfd.Core.OfdCompatibilityOptions.Strict"/> 启用严格模式。
    /// </summary>
    private static NetOfd.Core.OfdCompatibilityOptions s_compatibility
        = NetOfd.Core.OfdCompatibilityOptions.Default;
    // P1-F：策略切换版本号。已打开的容器在访问缓存前比对版本，
    // 发现变化就按新比较器重建字典，避免"改了静态策略但存量对象仍是旧比较器"。
    private static int s_compatibilityVersion;
    /// <summary>兼容策略切换版本号（供跨程序集的资源缓存失效判断，P1-F）。</summary>
    public static int CompatibilityVersion => System.Threading.Volatile.Read(ref s_compatibilityVersion);
    public static NetOfd.Core.OfdCompatibilityOptions Compatibility
    {
        get => System.Threading.Volatile.Read(ref s_compatibility);
        set
        {
            if (value is null) throw new System.ArgumentNullException(nameof(value));
            if (ReferenceEquals(System.Threading.Volatile.Read(ref s_compatibility), value)) return;
            System.Threading.Volatile.Write(ref s_compatibility, value);
            System.Threading.Interlocked.Increment(ref s_compatibilityVersion);
        }
    }

    /// <summary>
    /// 按兼容策略解析字典键：严格模式先精确匹配；宽松回退可检测大小写歧义。
    /// </summary>
    private static bool TryResolve<T>(Dictionary<string, T> map, string key, out T value)
    {
        var opt = Compatibility;
        // 1) 先用策略比较器精确查找（宽松字典下即历史行为）。
        if (map.TryGetValue(key, out value!))
            return true;

        // 2) 严格模式未命中：按配置决定是否做大小写回退。
        if (opt.PathComparison != StringComparison.Ordinal || !opt.EnableCaseInsensitiveFallback)
        {
            value = default!;
            return false;
        }

        var matches = map.Keys
            .Where(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
        {
            value = default!;
            return false;
        }
        if (matches.Count > 1 && opt.RejectAmbiguousCaseInsensitiveMatch)
            throw new InvalidOperationException(
                $"包内路径「{key}」大小写回退命中多个条目（{string.Join(", ", matches)}），无法确定目标文件");

        value = map[matches[0]];
        return true;
    }

    // ── 缓存层 ──────────────────────────────────────────────
    /// <summary>按当前兼容策略选取字典比较器（严格模式区分大小写）。</summary>
    private static StringComparer PathComparer => Compatibility.PathComparison switch
    {
        StringComparison.Ordinal => StringComparer.Ordinal,
        _ => StringComparer.OrdinalIgnoreCase,
    };

    /// <summary>XML 文件缓存：文件名 → XElement</summary>
    protected Dictionary<string, XElement> FileCache;

    /// <summary>子目录缓存：目录名 → VirtualContainer</summary>
    protected Dictionary<string, VirtualContainer> DirCache;

    /// <summary>二进制文件缓存：文件名 → 字节数组</summary>
    protected Dictionary<string, byte[]> RawFiles;

    /// <summary>
    /// 物理目录模式下 <see cref="GetRaw"/> 的有界字节缓存（按文件名）；
    /// 与 <see cref="RawFiles"/> 分开，避免把「读盘缓存」误当作写入容器的数据而被 <see cref="WriteTo"/> 回写。
    /// 同一图像/字体资源被 PDF 预编码与逐页渲染反复读取时复用同一 byte[]，
    /// 消除重复 File.ReadAllBytes 的分配与 I/O（intro 42 页实测重复读盘显著）。
    /// 并发只读安全（ConcurrentDictionary），按全局字节预算淘汰。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LinkedListNode<(string Path, byte[] Data)>> s_physicalRawNodes
        = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Path, byte[] Data)> s_physicalRawLru = new();
    private static readonly object s_physicalRawLock = new();
    private const long PhysicalRawCacheBudget = 32L * 1024 * 1024;
    private static long s_physicalRawCacheBytes;

    private static byte[] ReadPhysicalRawWithCache(string filePath)
    {
        if (s_physicalRawNodes.TryGetValue(filePath, out var node))
        {
            lock (s_physicalRawLock)
            {
                if (s_physicalRawNodes.TryGetValue(filePath, out var fresh))
                {
                    s_physicalRawLru.Remove(fresh);
                    s_physicalRawLru.AddLast(fresh);
                    return fresh.Value.Data;
                }
            }
        }
        var data = File.ReadAllBytes(filePath);
        if (data.Length > PhysicalRawCacheBudget / 4) return data; // 超大单文件不缓存，避免挤掉其余
        lock (s_physicalRawLock)
        {
            if (s_physicalRawNodes.TryGetValue(filePath, out var existing))
            {
                s_physicalRawLru.Remove(existing);
                s_physicalRawLru.AddLast(existing);
                return existing.Value.Data;
            }
            var created = s_physicalRawLru.AddLast((filePath, data));
            s_physicalRawNodes[filePath] = created;
            s_physicalRawCacheBytes += data.Length;
            while (s_physicalRawCacheBytes > PhysicalRawCacheBudget && s_physicalRawLru.Count > 1)
            {
                var first = s_physicalRawLru.First!;
                s_physicalRawLru.RemoveFirst();
                s_physicalRawNodes.TryRemove(first.Value.Path, out _);
                s_physicalRawCacheBytes -= first.Value.Data.Length;
            }
        }
        return data;
    }

    /// <summary>清空物理文件读盘缓存（供显式释放内存使用）。</summary>
    public static void ClearPhysicalRawCache()
    {
        lock (s_physicalRawLock)
        {
            s_physicalRawNodes.Clear();
            s_physicalRawLru.Clear();
            s_physicalRawCacheBytes = 0;
        }
    }

    // P1-F：本容器缓存字典创建时所依据的兼容策略版本
    private int _cacheVersion;

    // ── 磁盘路径（解包后的临时路径，读取时使用）─────────────
    internal string? PhysicalPath { get; set; }

    public VirtualContainer(string name, string? physicalPath = null)
    {
        Name = name;
        PhysicalPath = physicalPath;
        _cacheVersion = CompatibilityVersion;
        FileCache = new(PathComparer);
        DirCache = new(PathComparer);
        RawFiles = new(PathComparer);
    }

    /// <summary>
    /// P1-F：若全局兼容策略已切换，按新比较器重建本容器的三个缓存字典并保留全部条目。
    /// 数据不丢，仅键的比较语义随策略更新；对每个公开缓存入口调用。
    /// </summary>
    private void EnsureCacheComparerCurrent()
    {
        if (_cacheVersion == CompatibilityVersion) return;
        var version = CompatibilityVersion;
        var comparer = PathComparer;
        FileCache = new Dictionary<string, XElement>(FileCache, comparer);
        DirCache = new Dictionary<string, VirtualContainer>(DirCache, comparer);
        RawFiles = new Dictionary<string, byte[]>(RawFiles, comparer);
        _cacheVersion = version;
    }

    // ────────────────────────────────────────────────────────
    //  XML 文件操作
    // ────────────────────────────────────────────────────────

    /// <summary>向容器写入 XElement（XML 文件）</summary>
    public void PutFile(string fileName, XElement element)
    {
        EnsureCacheComparerCurrent();
        FileCache[fileName] = element;
    }

    /// <summary>
    /// 仅从磁盘解析 XML 文件，不读写 FileCache。
    /// <para>供并行预热使用：FileCache 是非线程安全的 Dictionary，多线程直接调用 GetFile
    /// 会有竞态；预热线程各自解析出 XElement 后由调用方存入自己的并发字典，导出阶段
    /// GetPage 命中预热缓存即可，不触碰容器缓存，保证线程安全与字节一致。</para>
    /// </summary>
    public XElement? LoadFileNoCache(string fileName)
    {
        if (PhysicalPath is null) return null;
        string filePath = Path.Combine(PhysicalPath, fileName);
        return File.Exists(filePath) ? XElement.Load(filePath) : null;
    }

    /// <summary>获取 XML 文件（优先缓存，其次从磁盘读取）</summary>
    public XElement? GetFile(string fileName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(FileCache, fileName, out var cached))
            return cached;

        if (PhysicalPath is not null)
        {
            string filePath = Path.Combine(PhysicalPath, fileName);
            if (File.Exists(filePath))
            {
                var el = XElement.Load(filePath);
                FileCache[fileName] = el;
                return el;
            }
        }
        return null;
    }

    /// <summary>检查 XML 文件是否存在</summary>
    public bool FileExists(string fileName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(FileCache, fileName, out _)) return true;
        if (PhysicalPath is not null)
            return File.Exists(Path.Combine(PhysicalPath, fileName));
        return false;
    }

    /// <summary>
    /// 删除容器内文件（XML 缓存与原始字节均移除；物理文件存在则尽力一并删除）。
    /// 对应 Java VirtualContainer.deleteFile（ofdrw-layout areaholder AreaHolderBlocksProcess 使用）。
    /// </summary>
    public void DeleteFile(string fileName)
    {
        EnsureCacheComparerCurrent();
        FileCache.Remove(fileName);
        RawFiles.Remove(fileName);
        if (PhysicalPath is not null)
        {
            string filePath = Path.Combine(PhysicalPath, fileName);
            try
            {
                if (File.Exists(filePath)) File.Delete(filePath);
            }
            catch (IOException)
            {
                // 临时目录尽力删除，失败静默（缓存层已移除，写入 zip 时不会再输出）
            }
        }
    }

    // ────────────────────────────────────────────────────────
    //  二进制文件操作
    // ────────────────────────────────────────────────────────

    /// <summary>写入二进制文件（图片/字体等）</summary>
    public void AddRaw(string fileName, byte[] data)
    {
        EnsureCacheComparerCurrent();
        RawFiles[fileName] = data;
    }

    /// <summary>写入二进制文件（从 Stream）</summary>
    public void AddRaw(string fileName, Stream stream)
    {
        EnsureCacheComparerCurrent();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        RawFiles[fileName] = ms.ToArray();
    }

    /// <summary>获取二进制文件字节</summary>
    public byte[]? GetRaw(string fileName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(RawFiles, fileName, out var data))
            return data;

        if (PhysicalPath is not null)
        {
            string filePath = Path.Combine(PhysicalPath, fileName);
            if (File.Exists(filePath))
                return ReadPhysicalRawWithCache(filePath);
        }
        return null;
    }

    // ────────────────────────────────────────────────────────
    //  子目录操作
    // ────────────────────────────────────────────────────────

    /// <summary>获取或创建子目录</summary>
    public VirtualContainer ObtainContainer(string dirName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(DirCache, dirName, out var existing))
            return existing;

        string? childPhysicalPath = PhysicalPath is not null
            ? Path.Combine(PhysicalPath, dirName)
            : null;

        // 只在磁盘上存在时才设置物理路径
        if (childPhysicalPath is not null && !Directory.Exists(childPhysicalPath))
            childPhysicalPath = null;

        var container = CreateChildContainer(dirName, childPhysicalPath);
        container.Parent = this;
        DirCache[dirName] = container;
        return container;
    }

    /// <summary>子类可以重写，以创建具体类型的子容器</summary>
    protected virtual VirtualContainer CreateChildContainer(string name, string? physicalPath)
        => new VirtualContainer(name, physicalPath);

    /// <summary>检查子目录是否存在</summary>
    public bool DirExists(string dirName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(DirCache, dirName, out _)) return true;
        if (PhysicalPath is not null)
            return Directory.Exists(Path.Combine(PhysicalPath, dirName));
        return false;
    }

    /// <summary>获取子目录（不存在则返回 null）</summary>
    public VirtualContainer? GetContainer(string dirName)
    {
        EnsureCacheComparerCurrent();
        if (TryResolve(DirCache, dirName, out var c)) return c;
        if (PhysicalPath is not null)
        {
            string path = Path.Combine(PhysicalPath, dirName);
            if (Directory.Exists(path))
                return ObtainContainer(dirName);
        }
        return null;
    }

    // ────────────────────────────────────────────────────────
    //  获取完整路径
    // ────────────────────────────────────────────────────────

    /// <summary>获取从根容器到当前容器的路径</summary>
    public string GetAbsolutePath()
    {
        if (Parent is null) return "/" + Name;
        string parentPath = Parent.GetAbsolutePath();
        return parentPath.TrimEnd('/') + "/" + Name;
    }

    // ────────────────────────────────────────────────────────
    //  写出到 ZIP
    // ────────────────────────────────────────────────────────

    /// <summary>
    /// 将此容器内的所有内容写入 ZipArchive。
    /// prefix 是在 ZIP 中的路径前缀，如 "" / "Doc_0/" 等。
    /// </summary>
    /// <summary>
    /// 将 XElement 转换为带 ofd: 前缀的 XML 字符串。
    /// 用于生成 ofd.js 兼容的 OFD 文件（ofd.js 期望 ofd: 前缀）。
    /// </summary>
    private static string OfdXmlWithPrefix(XElement source)
    {
        const string ofdNs = "http://www.ofdspec.org/2016";
        // 输出默认命名空间格式（无前缀）
        string xml = source.ToString(SaveOptions.DisableFormatting);
        // 正则替换所有 XML 标签为 ofd: 前缀（开标签和闭标签都要处理）
        // 模式：</?TagName 后面跟空白、> 或 />
        // 捕获组 1 = 可选的 /，捕获组 2 = 标签名
        var regex = new System.Text.RegularExpressions.Regex(
            @"<(/?)([a-zA-Z_][\w\-.]*)(?=\s|>|/)",
            System.Text.RegularExpressions.RegexOptions.Compiled);
        xml = regex.Replace(xml, "<$1ofd:$2");
        // 将默认 xmlns 声明替换为 xmlns:ofd
        xml = xml.Replace("xmlns=\"" + ofdNs + "\"", "xmlns:ofd=\"" + ofdNs + "\"");
        return xml;
    }

    /// <summary>
    /// 写出前补全缓存：将 <see cref="PhysicalPath"/> 磁盘目录中尚未进入内存缓存
    /// （FileCache/RawFiles/DirCache）的文件与子目录补载入缓存。
    /// <para>
    /// 适用场景：从既有 OFD 解包（FromFile/FromStream 仅 ExtractToDirectory + 记录 PhysicalPath，
    /// 不预填内存缓存）后、再 <c>Jar</c> 写回——若不补全，被 Flush 流程未触达的文件
    /// （如根级 OFD.xml、既有字体/图片资源）会丢失。已存在于缓存的条目（被修改/新写入者）
    /// 优先，不回退到磁盘旧版本。
    /// </para>
    /// </summary>
    private void HydrateFromPhysical()
    {
        EnsureCacheComparerCurrent();
        if (PhysicalPath is null || !Directory.Exists(PhysicalPath)) return;

        foreach (var filePath in Directory.EnumerateFiles(PhysicalPath))
        {
            string name = Path.GetFileName(filePath);
            if (FileCache.ContainsKey(name) || RawFiles.ContainsKey(name)) continue;
            // OFD 元数据文件均为 .xml；其余（字体/图像/附件/签名值）按二进制加载
            if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                GetFile(name);   // GetFile 会把元素写入 FileCache
            else
                // ⚠️ 必须用 AddRaw 而非 GetRaw：GetRaw 只从磁盘读、不写缓存，
                // 而 WriteToZip 只遍历 RawFiles —— 用 GetRaw 会导致编辑模式保存时
                // 字体/图像/附件/签名值等二进制资源被整体丢弃（实测踩过）。
                AddRaw(name, File.ReadAllBytes(filePath));
        }

        foreach (var dirPath in Directory.EnumerateDirectories(PhysicalPath))
        {
            string name = Path.GetFileName(dirPath);
            if (DirCache.ContainsKey(name)) continue;
            ObtainContainer(name); // 递归：子容器 PhysicalPath 同步指向磁盘目录
        }
    }

    internal void WriteToZip(ZipArchive zip, string prefix)
    {
        EnsureCacheComparerCurrent();
        // 先补全磁盘上尚未进入缓存的文件/子目录（编辑模式从既有 OFD 续写时必需）
        HydrateFromPhysical();

        // OFD 标准命名空间
        var ofdNs = XNamespace.Get("http://www.ofdspec.org/2016");

        // 写 XML 文件
        foreach (var (fileName, element) in FileCache)
        {
            string entryPath = prefix + fileName;
            var entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
            using var stream = entry.Open();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            // 写 XML 声明 + 内容
            writer.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");

            // ofd.js 期望所有 OFD XML 标签带 ofd: 前缀
            // 对 OFD 命名空间（而非 xmlns 声明根）的文件，转换为前缀格式
            string xml;
            if (element.Name.Namespace == ofdNs && element.Name.LocalName != "OFD")
            {
                xml = OfdXmlWithPrefix(element);
            }
            else
            {
                xml = element.ToString(SaveOptions.DisableFormatting);
            }

            // GB/T 33190-2016 §7.1 / GB/T 48666-2026 §6.2：
            // 「容器内各 XML 文件的根节点中应声明 defaults:ofd」。
            // 在已序列化的文本上注入（唯一可行路径——LINQ-to-XML 追加命名空间声明
            // 会把元素前缀改写为 defaults:，违反「标识符宜为 ofd」，详见 OFDElement 注释）。
            writer.Write(NetOfd.Core.OFDElement.InjectDefaultsDeclaration(xml, ofdNs.NamespaceName));
        }
        // 写二进制文件
        foreach (var (fileName, data) in RawFiles)
        {
            string entryPath = prefix + fileName;
            var entry = zip.CreateEntry(entryPath, CompressionLevel.Optimal);
            using var stream = entry.Open();
            stream.Write(data, 0, data.Length);
        }

        // 写子目录
        foreach (var (dirName, child) in DirCache)
        {
            child.WriteToZip(zip, prefix + dirName + "/");
        }
    }

    // ────────────────────────────────────────────────────────
    //  IDisposable
    // ────────────────────────────────────────────────────────
    protected virtual void Dispose(bool disposing)
    {
        if (!_vcDisposed)
        {
            if (disposing)
            {
                FileCache.Clear();
                DirCache.Clear();
                RawFiles.Clear();
            }
            _vcDisposed = true;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
