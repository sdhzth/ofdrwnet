using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Core.BasicStructure.PageTree;
using NetOfd.Core.BasicType;

namespace NetOfd.Tool;

/// <summary>
/// OFD 页子集写出（对齐 Go ofdgo <c>Editor.WritePagesTo</c>）。
/// <para>
/// 按给定的零基页索引挑选页面，按给定顺序写入新 OFD：保留被选页的内容、注释、签章外观与资源；
/// 移除未选页的页面节点与页面内容文件；重排页面目录为 <c>Page_0..Page_{n-1}</c>；
/// 生成新的文档标识与修改时间。原 OFD 字节/文件不变。
/// </para>
/// <para>
/// 注意：与被移除页关联的签名在新文档中不再有效（Go 同样声明"签章外观不代表原签名在导出文档中仍有效"）。
/// 共享资源（PublicRes / Res）不做裁剪，以免破坏被选页引用；未用资源裁剪见 P1-K3。
/// </para>
/// </summary>
public static class OfdPageSubsetWriter
{
    /// <summary>从 OFD 字节写出选中页子集。</summary>
    /// <param name="inputOfd">源 OFD 字节</param>
    /// <param name="pageIndexes">零基页码，顺序即输出顺序；不可为空、不可重复、不可越界</param>
    public static byte[] Write(byte[] inputOfd, IReadOnlyList<int> pageIndexes)
    {
        var map = OfdZip.ReadZip(inputOfd);
        WriteCore(map, pageIndexes);
        return OfdZip.WriteZip(map);
    }

    /// <summary>从 OFD 文件写出选中页子集到目标文件。</summary>
    public static void Write(string inputPath, string outputPath, IReadOnlyList<int> pageIndexes)
    {
        var map = OfdZip.ReadZip(inputPath);
        WriteCore(map, pageIndexes);
        File.WriteAllBytes(outputPath, OfdZip.WriteZip(map));
    }

    /// <summary>
    /// 从 OFD 字节按页范围表达式写出选中页子集（对齐 Go ofdgo <c>ParsePageRange</c>）。
    /// </summary>
    /// <param name="inputOfd">源 OFD 字节</param>
    /// <param name="pageRangeExpression">一基页码表达式，如 <c>"1-3,5"</c>；支持中文逗号。</param>
    public static byte[] Write(byte[] inputOfd, string pageRangeExpression)
    {
        var map = OfdZip.ReadZip(inputOfd);
        var count = CountPages(map);
        WriteCore(map, PageRange.Parse(pageRangeExpression, count));
        return OfdZip.WriteZip(map);
    }

    /// <summary>
    /// 从 OFD 文件按页范围表达式写出选中页子集到目标文件。
    /// </summary>
    public static void Write(string inputPath, string outputPath, string pageRangeExpression)
    {
        var map = OfdZip.ReadZip(inputPath);
        var count = CountPages(map);
        WriteCore(map, PageRange.Parse(pageRangeExpression, count));
        File.WriteAllBytes(outputPath, OfdZip.WriteZip(map));
    }

    /// <summary>读取 OFD 文档的页面总数（用于页范围表达式校验）。</summary>
    private static int CountPages(Dictionary<string, byte[]> map)
    {
        var ofdXml = OfdZip.TryLoad(map, "OFD.xml")
            ?? throw new ToolException("错误的OFD结构，缺少 OFD.xml");
        var ofd = new OFDRoot(ofdXml);
        var docLoc = ofd.GetFirstDocBody()?.DocRoot?.Value ?? "Doc_0/Document.xml";
        var docXml = OfdZip.TryLoad(map, OfdZip.NormalizeKey(docLoc))
            ?? throw new ToolException($"错误的OFD结构，缺少 {docLoc}");
        return new Document(docXml).ObtainPages().GetPages().Count;
    }

    private static void WriteCore(Dictionary<string, byte[]> map, IReadOnlyList<int> pageIndexes)
    {
        if (pageIndexes is null || pageIndexes.Count == 0)
            throw new ArgumentException("至少选择一页", nameof(pageIndexes));
        var seen = new HashSet<int>();
        foreach (var i in pageIndexes)
        {
            if (i < 0) throw new ArgumentOutOfRangeException(nameof(pageIndexes), $"页码 {i} 越界（负数）");
            if (!seen.Add(i)) throw new ArgumentException($"页码 {i} 重复", nameof(pageIndexes));
        }

        var ofdXml = OfdZip.TryLoad(map, "OFD.xml")
            ?? throw new ToolException("错误的OFD结构，缺少 OFD.xml");
        var ofd = new OFDRoot(ofdXml);
        var docLoc = ofd.GetFirstDocBody()?.DocRoot?.Value ?? "Doc_0/Document.xml";
        var docPath = OfdZip.NormalizeKey(docLoc);
        var docXml = OfdZip.TryLoad(map, docPath)
            ?? throw new ToolException($"错误的OFD结构，缺少 {docPath}");
        var document = new Document(docXml);
        var pages = document.ObtainPages();
        var all = pages.GetPages();
        if (seen.Any(i => i >= all.Count))
            throw new ArgumentOutOfRangeException(nameof(pageIndexes), $"页码越界（共 {all.Count} 页）");

        // 跨平台：不能用 Path.GetDirectoryName——Linux 上反斜杠不是分隔符，
        // "Doc_0\\Document.xml" 会返回空串导致 docDir 丢失、页面前缀匹配失败。
        var docSlash = docPath.LastIndexOf('/');
        var docDir = docSlash > 0 ? docPath.Substring(0, docSlash) : string.Empty;

        // 1. 收集被选页的原始 BaseLoc（相对 Doc 目录）
        var selected = pageIndexes.Select(i => new
        {
            Index = i,
            Page = all[i],
            OldLoc = NormalizePageLoc(all[i].BaseLoc?.Value),
        }).ToList();

        // 2. 重排 Page 节点：Remove 全部再按选定顺序 Add，ID 保持原值
        foreach (var p in all) p.Element.Remove();
        foreach (var s in selected) pages.AddPage(s.Page);

        // 3. 重建 Pages/Page_* 子树：仅拷贝被选页目录下的全部文件到新的 Page_{n} 目录。
        //    从原映射快照读取，避免乱序选择时新旧目录名相撞覆盖源数据；未选页目录自然丢弃。
        var snapshot = new Dictionary<string, byte[]>(map, StringComparer.OrdinalIgnoreCase);
        var pagesPrefix = OfdZip.NormalizeKey($"{docDir}/Pages/");
        foreach (var key in map.Keys.Where(k => k.StartsWith(pagesPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
            map.Remove(key);

        for (int n = 0; n < selected.Count; n++)
        {
            var oldLoc = selected[n].OldLoc;
            var newLoc = $"Pages/Page_{n}/Content.xml";
            var oldPrefix = OfdZip.NormalizeKey($"{docDir}/{OldDir(oldLoc)}/");
            var newPrefix = OfdZip.NormalizeKey($"{docDir}/Pages/Page_{n}/");
            bool found = false;
            foreach (var key in snapshot.Keys.Where(k => k.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                var suffix = key.Substring(oldPrefix.Length);
                map[newPrefix + suffix] = snapshot[key];
                found = true;
            }
            if (!found)
                throw new ToolException($"缺少页面内容文件 {oldPrefix}Content.xml");
            selected[n].Page.BaseLoc = new STLoc(newLoc);
        }

        // 5. 新文档标识与修改时间（保留 DocID 结构，按 Go 语义生成新 ID）
        var body = ofd.GetFirstDocBody() ?? ofd.ObtainDocBody();
        var di = body.ObtainDocInfo();
        di.RandomDocID();
        di.ModDate = DateTime.Now.ToString("yyyy-MM-dd");
        map["OFD.xml"] = OfdZip.ToBytes(ofd.Element);
        map[docPath] = OfdZip.ToBytes(document.Element);
    }

    /// <summary>BaseLoc 归一化为相对 Doc 目录的正斜杠路径。</summary>
    private static string NormalizePageLoc(string? loc)
    {
        if (string.IsNullOrWhiteSpace(loc)) return "Pages/Page_0/Content.xml";
        var v = loc.Replace('\\', '/').TrimStart('/');
        // 去掉可能的 Doc_N/ 前缀
        var slash = v.IndexOf('/');
        if (slash > 0 && v.Substring(0, slash).StartsWith("Doc_", StringComparison.OrdinalIgnoreCase))
            v = v.Substring(slash + 1);
        // BaseLoc 可能指向页面目录（OfdMerger 产物，如 Pages/Page_1），
        // 也可能直接指向内容文件（Pages/Page_0/Content.xml）——统一为内容文件路径。
        if (!v.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            v = v.TrimEnd('/') + "/Content.xml";
        return v;
    }

    private static string OldDir(string loc)
    {
        // BaseLoc 可为目录（"Pages/Page_0"）或文件路径（"Pages/Page_0/Content.xml"），
        // 两者按 GB/T 33190-2016 均合法；目录形态下整个 loc 即为页面目录。
        if (!loc.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            return loc.TrimEnd('/');
        var slash = loc.LastIndexOf('/');
        return slash < 0 ? string.Empty : loc.Substring(0, slash);
    }
}
