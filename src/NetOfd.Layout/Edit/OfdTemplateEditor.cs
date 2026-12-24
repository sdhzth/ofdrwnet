using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;

namespace NetOfd.Layout.Edit;

/// <summary>
/// OFD 模板编辑 API（对齐 Go ofdgo <c>Editor.BindTemplate / UnbindTemplate / CreateTemplateFromPage / ...</c>）。
/// <para>
/// 模板定义保存在 Document.xml 的 CommonData/TemplatePage，页面引用保存在各自 Content.xml 的
/// Content/Template（TemplateID + ZOrder）。本类只操作这两类节点与模板内容目录，
/// 不改动页面正文/资源/签名；签名存在时调用方应自行评估引用完整性。
/// </para>
/// </summary>
public static class OfdTemplateEditor
{
    /// <summary>模板定义（只读 DTO）。</summary>
    public sealed record TemplateInfo(long Id, string? Name, LayerType ZOrder, string? BaseLoc);

    // ── 查询 ─────────────────────────────────────────────────────
    public static IReadOnlyList<TemplateInfo> List(Dictionary<string, byte[]> map)
    {
        var (_, doc, _) = Load(map);
        var cd = doc.CommonData;
        return cd is null ? Array.Empty<TemplateInfo>() : cd.GetTemplatePages()
            .Select(t => new TemplateInfo(t.ID?.Value ?? 0, t.Name, t.ZOrder, t.BaseLoc?.Value)).ToList();
    }

    // ── 绑定/解绑/层次 ─────────────────────────────────────────────
    public static void Bind(Dictionary<string, byte[]> map, int pageIndex, long templateId, LayerType zOrder)
    {
        var (docKey, doc, docDir) = Load(map);
        // 先校验页索引、再校验模板，保证页码越界时给出 ArgumentOutOfRangeException。
        var pageKey = PageContentKey(map, doc, docDir, pageIndex);
        EnsureTemplateExists(doc, templateId);
        var page = Parse(map[pageKey]);
        // OFD 的页面内容文件根节点即 <Page>（标准中的 Content 是对象模型称谓，
        // 并非 XML 中的包裹元素）；兼容个别实现额外套一层 <Content> 的写法。
        var content = page.Name.LocalName == "Page" ? page
            : page.Descendants().FirstOrDefault(e => e.Name.LocalName == "Content")
              ?? page;
        if (content.Elements().Any(e => e.Name.LocalName == "Template"
                && e.Attribute("TemplateID")?.Value == templateId.ToString()))
            return;
        var tpl = new XElement(OFDElement.OfdNs + "Template",
            new XAttribute("TemplateID", templateId.ToString()),
            new XAttribute("ZOrder", ZOrderText(zOrder)));
        content.Add(tpl);
        map[pageKey] = Serialize(page);
    }

    public static bool Unbind(Dictionary<string, byte[]> map, int pageIndex, long templateId)
    {
        var (_, doc, docDir) = Load(map);
        var pageKey = PageContentKey(map, doc, docDir, pageIndex);
        var page = Parse(map[pageKey]);
        var node = page.Descendants().FirstOrDefault(e => e.Name.LocalName == "Template"
            && e.Attribute("TemplateID")?.Value == templateId.ToString());
        if (node is null) return false;
        node.Remove();
        map[pageKey] = Serialize(page);
        return true;
    }

    public static bool SetPageZOrder(Dictionary<string, byte[]> map, int pageIndex, long templateId, LayerType zOrder)
    {
        var (_, doc, docDir) = Load(map);
        var pageKey = PageContentKey(map, doc, docDir, pageIndex);
        var page = Parse(map[pageKey]);
        var node = page.Descendants().FirstOrDefault(e => e.Name.LocalName == "Template"
            && e.Attribute("TemplateID")?.Value == templateId.ToString());
        if (node is null) return false;
        node.SetAttributeValue("ZOrder", ZOrderText(zOrder));
        map[pageKey] = Serialize(page);
        return true;
    }

    // ── 模板定义管理 ───────────────────────────────────────────────
    public static long CreateFromPage(Dictionary<string, byte[]> map, int pageIndex, string? name, LayerType zOrder)
    {
        var (docKey, doc, docDir) = Load(map);
        var pageKey = PageContentKey(map, doc, docDir, pageIndex);
        var pageXml = map[pageKey];
        var cd = doc.ObtainCommonData();
        var max = NextMaxUnitId(doc);
        var id = max;
        var tplDirName = $"Tpl_{id}";
        var tplDir = $"{docDir}/{tplDirName}";
        var tplKey = ZipMapIO.Normalize(tplDir + "/Content.xml");
        // 复制页内容作为模板内容（去掉页内 Template 引用，模板不递归引用模板）
        var tplPage = Parse(pageXml);
        foreach (var t in tplPage.Descendants().Where(e => e.Name.LocalName == "Template").ToList()) t.Remove();
        map[tplKey] = Serialize(tplPage);

        var tp = new CTTemplatePage
        {
            ID = new NetOfd.Core.BasicType.STID(id),
            Name = name,
            ZOrder = zOrder,
            BaseLoc = new NetOfd.Core.BasicType.STLoc($"{tplDirName}/Content.xml"),
        };
        cd.AddTemplatePage(tp);
        doc.Element.Descendants().FirstOrDefault(e => e.Name.LocalName == "MaxUnitID")?.SetValue((id + 1).ToString());
        map[docKey] = Serialize(doc.Element);
        return id;
    }

    public static bool Rename(Dictionary<string, byte[]> map, long templateId, string name)
    {
        var (docKey, doc, _) = Load(map);
        var tp = doc.CommonData?.GetTemplatePages().FirstOrDefault(t => t.ID?.Value == templateId);
        if (tp is null) return false;
        tp.Name = name;
        map[docKey] = Serialize(doc.Element);
        return true;
    }

    public static bool SetTemplateZOrder(Dictionary<string, byte[]> map, long templateId, LayerType zOrder)
    {
        var (docKey, doc, _) = Load(map);
        var tp = doc.CommonData?.GetTemplatePages().FirstOrDefault(t => t.ID?.Value == templateId);
        if (tp is null) return false;
        tp.ZOrder = zOrder;
        map[docKey] = Serialize(doc.Element);
        return true;
    }

    public static bool Delete(Dictionary<string, byte[]> map, long templateId)
    {
        var (docKey, doc, docDir) = Load(map);
        var cd = doc.CommonData;
        var tp = cd?.GetTemplatePages().FirstOrDefault(t => t.ID?.Value == templateId);
        if (tp is null) return false;
        var baseLoc = tp.BaseLoc?.Value;
        tp.Element.Remove();
        map[docKey] = Serialize(doc.Element);

        // 移除所有页面的该模板引用
        foreach (var kv in map.Where(kv => kv.Key.EndsWith("Content.xml", StringComparison.OrdinalIgnoreCase)
                 && kv.Key.StartsWith(docDir + "/Pages/", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var page = Parse(kv.Value);
            var nodes = page.Descendants().Where(e => e.Name.LocalName == "Template"
                && e.Attribute("TemplateID")?.Value == templateId.ToString()).ToList();
            if (nodes.Count == 0) continue;
            foreach (var n in nodes) n.Remove();
            map[kv.Key] = Serialize(page);
        }
        // 删除模板内容目录
        if (!string.IsNullOrWhiteSpace(baseLoc))
        {
            var prefix = ZipMapIO.Normalize(docDir + "/" + baseLoc);
            prefix = prefix.Substring(0, prefix.LastIndexOf('/') + 1);
            foreach (var key in map.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                map.Remove(key);
        }
        return true;
    }

    // ── 内部 ───────────────────────────────────────────────────────
    private static (string DocKey, Document Doc, string DocDir) Load(Dictionary<string, byte[]> map)
    {
        var ofdKey = map.Keys.FirstOrDefault(k => ZipMapIO.Normalize(k) == "OFD.xml")
            ?? throw new InvalidOperationException("缺少 OFD.xml");
        var ofdBytes = map[ofdKey];
        var ofd = XElement.Parse(System.Text.Encoding.UTF8.GetString(ofdBytes));
        var loc = ofd.Descendants().FirstOrDefault(e => e.Name.LocalName == "DocRoot")?.Value ?? "Doc_0/Document.xml";
        var docKey = map.Keys.FirstOrDefault(k => ZipMapIO.Normalize(k) == ZipMapIO.Normalize(loc))
            ?? throw new InvalidOperationException($"缺少 {loc}");
        var doc = new Document(Parse(map[docKey]));
        var idx = docKey.LastIndexOf('/');
        return (docKey, doc, idx < 0 ? string.Empty : docKey.Substring(0, idx));
    }

    private static string PageContentKey(Dictionary<string, byte[]> map, Document doc, string docDir, int pageIndex)
    {
        var pages = doc.ObtainPages().GetPages();
        if (pageIndex < 0 || pageIndex >= pages.Count)
            throw new ArgumentOutOfRangeException(nameof(pageIndex), $"页码越界（共 {pages.Count} 页）");
        var loc = pages[pageIndex].BaseLoc?.Value ?? $"Pages/Page_{pageIndex}/Content.xml";
        if (!loc.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) loc = loc.TrimEnd('/') + "/Content.xml";
        var key = ZipMapIO.Normalize(loc.StartsWith("/") ? loc : docDir + "/" + loc);
        if (!map.ContainsKey(key))
            throw new InvalidOperationException($"缺少页面内容文件 {key}");
        return key;
    }

    private static void EnsureTemplateExists(Document doc, long id)
    {
        if (doc.CommonData?.GetTemplatePages().Any(t => t.ID?.Value == id) != true)
            throw new InvalidOperationException($"模板 {id} 不存在");
    }
    private static long NextMaxUnitId(Document doc)
    {
        var v = doc.Element.Descendants().FirstOrDefault(e => e.Name.LocalName == "MaxUnitID")?.Value;
        return long.TryParse(v, out var n) ? Math.Max(n, 1) : 1;
    }
    private static XElement Parse(byte[] bytes) => XElement.Parse(System.Text.Encoding.UTF8.GetString(bytes));
    private static byte[] Serialize(XElement el)
        => System.Text.Encoding.UTF8.GetBytes(new XDocument(new XDeclaration("1.0", "UTF-8", null), el).ToString());
    private static string ZOrderText(LayerType z) => z switch
    {
        LayerType.Background => "Background",
        LayerType.Body => "Body",
        LayerType.Foreground => "Foreground",
        LayerType.Background_Template => "Background_Template",
        LayerType.Body_Template => "Body_Template",
        LayerType.Foreground_Template => "Foreground_Template",
        _ => "Background",
    };
}
