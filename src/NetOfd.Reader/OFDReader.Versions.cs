using System.Xml.Linq;
using NetOfd.Core.Versions;

namespace NetOfd.Reader;

/// <summary>
/// 文档版本中的文件标识与包内路径（对齐 Go ofdgo <c>VersionFile</c>）。
/// </summary>
/// <param name="Id">文件列表文件标识</param>
/// <param name="Location">包内绝对路径（相对于包根）</param>
public sealed record VersionFileInfo(string Id, string Location);

/// <summary>
/// 文档版本完整信息（对齐 Go ofdgo <c>DocumentVersionInfo</c>）。
/// <para>Location、DocRoot 及 Files 中的路径均相对于包根目录；CreationDate 保留原始日期文本。</para>
/// </summary>
public sealed record DocumentVersionInfo(
    string Id,
    int? Index,
    bool Current,
    string Location,
    string? Version,
    string? Name,
    string? CreationDate,
    string DocRoot,
    IReadOnlyList<VersionFileInfo> Files);

/// <summary>
/// P2-R14：文档版本链读取 API（对齐 Go ofdgo <c>Reader.DocumentVersionCount/DocumentVersions</c>）。
/// <para>
/// 只读取 OFD.xml 的当前 DocBody 下 Versions 入口与各版本描述文件（DocVersion），
/// 不切换当前版本、不读取版本内文件清单的具体内容。
/// 版本描述中的 DocRoot / FileList/File 均按版本描述文件所在目录解析为包内绝对路径，
/// 并校验 DocRoot 必须出现在 FileList 中。
/// </para>
/// </summary>
public partial class OFDReader
{
    /// <summary>获取版本入口数量（不读取版本描述文件）；无版本列表返回 0。</summary>
    public int DocumentVersionCount() => ReadVersionEntries().Count;

    /// <summary>
    /// 按入口顺序读取当前文档的全部版本信息；无版本列表返回空集合。
    /// <para>不以版本号推测默认版本；每个条目都是独立副本，修改不影响 Reader 状态。</para>
    /// </summary>
    /// <exception cref="BadOFDException">版本入口或版本描述文件结构非法、路径越界</exception>
    public IReadOnlyList<DocumentVersionInfo> DocumentVersions()
    {
        var entries = ReadVersionEntries();
        if (entries.Count == 0) return Array.Empty<DocumentVersionInfo>();

        var result = new List<DocumentVersionInfo>(entries.Count);
        foreach (var entry in entries)
        {
            var location = ResolveVersionLocation("OFD.xml", entry.BaseLoc?.Value);
            var descriptor = _ofdDir.GetFile(location)
                ?? throw new BadOFDException($"找不到版本描述文件: {location}");
            result.Add(ReadVersionDescriptor(entry, location, descriptor));
        }
        return result;
    }

    private List<NetOfd.Core.Versions.Version> ReadVersionEntries()
    {
        var body = GetCurrentDocBody();
        var versions = body?.Versions?.GetVersions();
        if (versions is null || versions.Count == 0) return new();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in versions)
        {
            var id = v.ID?.Trim() ?? "";
            if (id.Length == 0 || !seen.Add(id))
                throw new BadOFDException($"版本入口 ID 非法或重复: \"{id}\"");
            if (v.Index is null)
                throw new BadOFDException($"版本 {id} 缺少 Index 属性");
            var current = v.Element.Attribute("Current")?.Value?.Trim();
            if (current is not null && current is not ("true" or "1" or "false" or "0"))
                throw new BadOFDException($"版本 {id} 的 Current 属性非法: \"{current}\"");
            if (v.BaseLoc is null)
                throw new BadOFDException($"版本 {id} 缺少 BaseLoc 属性");
        }
        return versions;
    }

    private static DocumentVersionInfo ReadVersionDescriptor(
        NetOfd.Core.Versions.Version entry, string location, XElement descriptor)
    {
        if (descriptor.Name.LocalName != "DocVersion" ||
            !string.Equals((string?)descriptor.Attribute("ID"), entry.ID, StringComparison.Ordinal))
            throw new BadOFDException($"版本描述文件根元素非法或与入口 ID 不一致: {location}");

        var fileLists = descriptor.Elements().Where(e => e.Name.LocalName == "FileList").ToList();
        if (fileLists.Count != 1)
            throw new BadOFDException($"版本 {entry.ID} 的 FileList 缺失或重复: {location}");

        var docRoots = descriptor.Elements().Where(e => e.Name.LocalName == "DocRoot").ToList();
        if (docRoots.Count != 1)
            throw new BadOFDException($"版本 {entry.ID} 的 DocRoot 缺失或重复: {location}");

        var ids = new HashSet<string>(StringComparer.Ordinal) { entry.ID };
        var files = new List<VersionFileInfo>();
        foreach (var file in fileLists[0].Elements().Where(e => e.Name.LocalName == "File"))
        {
            var fid = (string?)file.Attribute("ID") ?? "";
            if (fid.Length == 0 || !ids.Add(fid))
                throw new BadOFDException($"版本 {entry.ID} 的文件 ID 非法或重复: \"{fid}\"");
            files.Add(new VersionFileInfo(fid, ResolveVersionLocation(location, file.Value)));
        }

        var docRoot = ResolveVersionLocation(location, docRoots[0].Value);
        if (!files.Any(f => string.Equals(f.Location, docRoot, StringComparison.OrdinalIgnoreCase)))
            throw new BadOFDException($"版本 {entry.ID} 的 DocRoot 不在 FileList 中: {docRoot}");

        var current = (string?)descriptor.Attribute("Current")?.Value?.Trim();
        bool isCurrent = entry.Current || current is "true" or "1";

        return new DocumentVersionInfo(
            entry.ID,
            entry.Index,
            isCurrent,
            location,
            (string?)descriptor.Attribute("Version"),
            (string?)descriptor.Attribute("Name"),
            (string?)descriptor.Attribute("CreationDate"),
            docRoot,
            files);
    }

    /// <summary>按所在 XML 文件目录解析 ST_Loc，拒绝空值、绝对路径与越出包根的 .. 路径。</summary>
    private static string ResolveVersionLocation(string owner, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new BadOFDException($"版本引用路径为空（位于 {owner}）");
        var raw = value.Trim().Replace('\\', '/');
        if (raw.Contains(':'))
            throw new BadOFDException($"版本引用路径非法（位于 {owner}）: {value}");

        // OFD 中 ST_Loc 常以 '/' 开头表示包根绝对；OfdVersioner 写入的 DocRoot/File 即为该写法。
        // 不带前导 '/' 时按所在 XML 文件目录相对解析（与 ofdgo versionFileLocation 一致）。
        string combined;
        if (raw.StartsWith('/'))
        {
            combined = raw.TrimStart('/');
        }
        else
        {
            var baseDir = owner.Contains('/') ? owner[..owner.LastIndexOf('/')] : "";
            combined = baseDir.Length > 0 ? baseDir + "/" + raw : raw;
        }
        var segments = new List<string>();
        foreach (var s in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (s == ".") continue;
            if (s == "..")
            {
                if (segments.Count == 0)
                    throw new BadOFDException($"版本引用路径越出包根（位于 {owner}）: {value}");
                segments.RemoveAt(segments.Count - 1);
            }
            else segments.Add(s);
        }
        if (segments.Count == 0)
            throw new BadOFDException($"版本引用路径为空（位于 {owner}）: {value}");
        return string.Join('/', segments);
    }
}
