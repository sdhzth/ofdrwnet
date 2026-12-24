using System.Xml.Linq;
using NetOfd.Core.Action;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.Doc.Bookmark;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Core.BasicStructure.Outlines;
using NetOfd.Core.BasicType;
using NetOfd.Core.CustomTags;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Core.Resources;
using NetOfd.Core.Versions;
using NetOfd.Reader.Model;

namespace NetOfd.Reader;

/// <summary>
/// OFDReader 便捷查询 API（对齐 ofdgo Reader 的 DocInfo / Permissions / DocStructure /
/// Outlines / Actions / Bookmarks / CustomTags / CustomDatas / Extensions / Attachments / Fonts）。
/// <para>本文件只新增只读入口，不改动原有方法行为；Core 层模型复用，缺省返回空集合而非 null。</para>
/// </summary>
public partial class OFDReader
{
    // ── 文档元数据 / 版本 ─────────────────────────────────────

    /// <summary>当前文档的 DocInfo（OFD.xml → DocBody → DocInfo）；无 DocBody 时返回 null。</summary>
    public DocInfo? DocInfo()
        => GetCurrentDocBody()?.DocInfo;

    /// <summary>当前文档的版本列表（OFD.xml → DocBody → Versions）。</summary>
    public List<NetOfd.Core.Versions.Version> Versions()
        => GetCurrentDocBody()?.Versions?.GetVersions() ?? new();

    private DocBody? GetCurrentDocBody()
    {
        var bodies = _ofdDir.GetOfd()?.GetDocBodies();
        return bodies is not null && _docIndex >= 0 && _docIndex < bodies.Count
            ? bodies[_docIndex]
            : null;
    }

    // ── 权限 / 文档结构 ───────────────────────────────────────

    /// <summary>电子病历版式文档类型属性值（GB/T 48666—2026 7.1a）。</summary>
    public const string OfdHDocumentType = "OFD-H";

    /// <summary>
    /// 当前打开的是否为电子病历版式文档（OFD.xml 根节点 DocType="OFD-H"）。
    /// <para>GB/T 48666—2026 7.1a。</para>
    /// </summary>
    public bool IsOfdH
        => string.Equals(GetOfd().OfdDocType, OfdHDocumentType, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 阅读软件是否应允许对当前文档执行插入页面、调整页面等编辑操作。
    /// <para>
    /// GB/T 48666—2026 9.2b：打开 DocType="OFD-H" 的 OFD 文件时，阅读软件应自动禁用文档编辑功能。
    /// 该判定与文档内是否声明 Permissions 无关——即使 OFD-H 文档未声明 Permissions、
    /// 或其中 Edit="true"，阅读软件仍应禁用编辑。普通 OFD 文档沿用 Permissions/Edit 声明。
    /// </para>
    /// </summary>
    public bool IsDocumentEditingAllowed => !IsOfdH && Permissions().Edit;

    /// <summary>
    /// 文档权限声明（Document.xml → Permissions）。
    /// <para>对齐 ofdgo <c>Reader.Permissions()</c>。未声明时仍返回对象，<see cref="DocumentPermissions.Declared"/> 为 false。</para>
    /// </summary>
    public DocumentPermissions Permissions()
    {
        var el = _document?.Element.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Permissions");
        return DocumentPermissions.From(el);
    }

    /// <summary>
    /// 获取文档结构对象（Document.xml 根元素），等价于 <see cref="GetDocument"/>。
    /// <para>对齐 ofdgo <c>Reader.Doc()</c> / <c>docStructure()</c>。</para>
    /// </summary>
    public Document DocStructure() => GetDocument();

    /// <summary>文档公共数据（Document.xml → CommonData）。</summary>
    public CTCommonData? CommonData() => _document?.CommonData;

    // ── 大纲 / 动作 / 书签 ─────────────────────────────────────

    /// <summary>文档大纲顶层节点（对齐 ofdgo Reader.Outlines()）。</summary>
    public List<CT_OutlineElem> Outlines()
        => _document?.Outlines?.GetOutlineElems() ?? new();

    /// <summary>文档级动作（对齐 ofdgo Reader.Actions()）。</summary>
    public List<CT_Action> Actions()
        => _document?.Actions?.GetActions() ?? new();

    /// <summary>文档书签（对齐 ofdgo Reader.Bookmarks()）。</summary>
    public List<Bookmark> Bookmarks()
        => _document?.Bookmarks?.GetBookmarks() ?? new();

    // ── 字体 / 页面区域 ────────────────────────────────────────

    /// <summary>
    /// 文档字体表（ID → CT_Font）。含公共/文档资源，必要时懒加载页面级 PageRes。
    /// <para>对齐 ofdgo Reader 的字体查询；本方法返回副本，修改不影响资源管理器缓存。</para>
    /// </summary>
    public Dictionary<long, CT_Font> Fonts()
        => new(_resMgt?.GetFontMap() ?? new Dictionary<long, CT_Font>());

    /// <summary>按 ID 查字体；未找到返回 null。</summary>
    public CT_Font? Font(long id) => _resMgt?.GetFont(id);

    /// <summary>
    /// 全部页面的页面区域（页码从 1 起，与 <see cref="GetPageArea(int)"/> 同规则）。
    /// <para>对齐 ofdgo <c>Reader.PageArea(page)</c> 的集合版本。</para>
    /// </summary>
    public List<CT_PageArea> PageAreas()
    {
        var res = new List<CT_PageArea>();
        int count = GetPageCount();
        for (int p = 1; p <= count; p++) res.Add(GetPageArea(p));
        return res;
    }

    /// <summary>按页枚举 (页码, 页面区域)。</summary>
    public IEnumerable<(int Page, CT_PageArea Area)> PageAreaEntries()
    {
        int count = GetPageCount();
        for (int p = 1; p <= count; p++) yield return (p, GetPageArea(p));
    }

    // ── 自定义标引 / 自定义数据 ─────────────────────────────────

    /// <summary>
    /// 自定义标引列表（Document.xml → CustomTags 入口文件）。
    /// <para>对齐 ofdgo <c>Reader.CustomTags()</c>：入口为路径时读取外部文件；
    /// 若文件缺失则回退 Document.xml 内联的 CustomTag 子元素。返回项的 FileLoc/SchemaLoc
    /// 已解析为包内绝对路径。</para>
    /// </summary>
    public List<CustomTag> CustomTags()
    {
        var res = new List<CustomTag>();
        var loc = _document?.CustomTags;
        if (loc is null)
            return res;

        XElement? el = null;
        string partDir = loc.Parent().Value;
        if (_rl!.Exist(loc))
            el = _rl.Get(loc);
        else if (loc.Value.Contains(":") && _rl.Exist(new STLoc(loc.Value[(loc.Value.IndexOf(':') + 1)..])))
        {
            // 兼容 "CustomTags:xxx.xml" 形式的旧写法
            var alt = new STLoc(loc.Value[(loc.Value.IndexOf(':') + 1)..]);
            el = _rl.Get(alt);
            partDir = alt.Parent().Value;
        }
        if (el is not null)
        {
            var tags = new NetOfd.Core.CustomTags.CustomTags(el);
            foreach (var tag in tags.GetCustomTags())
            {
                var f = tag.FileLoc;
                if (f is not null && !f.IsRootPath)
                    tag.FileLoc = new STLoc(STLoc.Resolve(partDir, f.Value).Value);
                var s = tag.SchemaLoc;
                if (s is not null && !s.IsRootPath)
                    tag.SchemaLoc = new STLoc(STLoc.Resolve(partDir, s.Value).Value);
                res.Add(tag);
            }
        }
        // 内联回退（Document.xml 直接写 <CustomTag>）
        if (res.Count == 0 && _document?.Element is { } docEl)
        {
            foreach (var e in docEl.Elements().Where(e => e.Name.LocalName == "CustomTag"))
                res.Add(new CustomTag(e));
        }
        return res;
    }

    /// <summary>文档元数据中的自定义数据（DocInfo → CustomDatas）。</summary>
    public List<CustomData> CustomDatas()
        => DocInfo()?.GetCustomDatas()?.GetCustomDatas() ?? new();

    // ── 扩展项 ─────────────────────────────────────────────────
    /// <summary>
    /// 文档扩展项（Document.xml → Extensions 入口文件）。
    /// <para>对齐 ofdgo <c>Reader.Extensions()</c>；ExtendData 路径已解析为包内绝对路径。</para>
    /// </summary>
    public List<ReaderExtension> Extensions()
    {
        var res = new List<ReaderExtension>();
        var el = _document?.Element.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Extensions");
        if (el is null) return res;

        // 入口支持两种写法：文本内容为路径，或内联 <Extension> 子元素
        var path = el.Value.Trim();
        var inline = el.Elements().Where(e => e.Name.LocalName == "Extension").ToList();
        if (inline.Count > 0)
        {
            foreach (var e in inline) res.Add(ReaderExtension.From(e, string.Empty));
            return res;
        }
        if (path.Length == 0) return res;

        var loc = new STLoc(path);
        var partDir = loc.Parent().Value;
        var fe = _rl!.Exist(loc) ? _rl.Get(loc) : null;
        if (fe is null)
            return res;
        foreach (var e in fe.Elements().Where(e => e.Name.LocalName == "Extension"))
            res.Add(ReaderExtension.From(e, partDir));
        return res;
    }

    // ── 附件 ───────────────────────────────────────────────────
    /// <summary>
    /// 附件列表（与 <see cref="GetAttachmentList"/> 同数据源）。
    /// <para>对齐 ofdgo <c>Reader.Attachments()</c>；返回的 FileLoc 已解析为绝对路径。</para>
    /// </summary>
    public List<NetOfd.Core.Attachment.CTAttachment> Attachments() => GetAttachmentList();

    /// <summary>按附件 ID 获取附件（与按名称查询互补）。</summary>
    public NetOfd.Core.Attachment.CTAttachment? AttachmentById(string id)
        => GetAttachmentList().FirstOrDefault(a => string.Equals(a.ID, id, StringComparison.Ordinal));

    /// <summary>读取附件内容；ID 或名称均可。</summary>
    public byte[]? AttachmentData(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return null;
        var list = GetAttachmentList();
        var att = list.FirstOrDefault(a => string.Equals(a.ID, idOrName, StringComparison.Ordinal))
                  ?? list.FirstOrDefault(a => string.Equals(a.Name, idOrName, StringComparison.Ordinal));
        return att?.FileLoc is null ? null : _rl!.GetRaw(att.FileLoc);
    }
}
