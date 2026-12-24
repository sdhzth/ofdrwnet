using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription.DrawParam;

namespace NetOfd.Layout.Edit;

/// <summary>
/// K2：重复大底纹颜色提取为共享 DrawParam（对齐 Go ofdgo <c>compressPatternPaints</c>）。
/// <para>
/// 扫描页面内 PathObject / TextObject 的 FillColor/StrokeColor；当单个图元的颜色 XML 序列化长度
/// ≥ <see cref="MinimumPaintBytes"/>（Go 为 4096）且同一颜色组合出现 ≥2 次时，在文档资源中注册
/// 一个 DrawParam，把这些图元改为引用 <c>DrawParam="ID"</c> 并移除内联颜色节点。
/// </para>
/// <para>受签名保护/已声明 DrawParam/页面自带资源引用的图元或页面一律跳过，避免破坏摘要与继承语义。</para>
/// </summary>
internal static class PatternPaintExtractor
{
    internal const int MinimumPaintBytes = 4096;

    internal static int Extract(Dictionary<string, byte[]> map, ISet<string> protectedPaths)
    {
        var ofdKey = map.Keys.FirstOrDefault(k => ZipMapIO.Normalize(k) == "OFD.xml");
        if (ofdKey is null) return 0;
        var ofdRoot = Load(map[ofdKey]);
        var docLoc = ofdRoot.Descendants().FirstOrDefault(e => e.Name.LocalName == "DocRoot")?.Value
            ?? "Doc_0/Document.xml";
        var docKey = map.Keys.FirstOrDefault(k => ZipMapIO.Normalize(k) == ZipMapIO.Normalize(docLoc));
        if (docKey is null) return 0;
        var doc = Load(map[docKey]);
        var docDir = ParentDir(ZipMapIO.Normalize(docKey));

        // 签名/版本/多文档场景整体跳过
        if (map.Keys.Any(k => k.EndsWith("Signature.xml", StringComparison.OrdinalIgnoreCase)
            || k.EndsWith("Signatures.xml", StringComparison.OrdinalIgnoreCase)
            || k.EndsWith("Versions.xml", StringComparison.OrdinalIgnoreCase)))
            return 0;
        if (map.Keys.Count(k => k.EndsWith("/Document.xml", StringComparison.OrdinalIgnoreCase)) > 1) return 0;

        // 已有页面级资源引用（PageRes/Page_Res）时跳过，避免与现有资源优先级冲突
        if (map.Keys.Any(k => k.Contains("/PageRes", StringComparison.OrdinalIgnoreCase))) return 0;

        var candidates = new List<(XElement Element, XElement PageRoot, string Key, XElement? Fill, XElement? Stroke, int Bytes)>();
        foreach (var kv in map.Where(kv =>
            ZipMapIO.Normalize(kv.Key).StartsWith(docDir + "/Pages/", StringComparison.OrdinalIgnoreCase)
            && kv.Key.EndsWith("Content.xml", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var norm = ZipMapIO.Normalize(kv.Key);
            if (protectedPaths.Contains(norm)) continue;
            XElement page;
            try { page = Load(kv.Value); } catch { continue; }
            foreach (var obj in page.Descendants().Where(e =>
                e.Name.LocalName is "PathObject" or "TextObject"))
            {
                if (obj.Attribute("DrawParam") is not null) continue;
                var fill = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "FillColor");
                var stroke = obj.Elements().FirstOrDefault(e => e.Name.LocalName == "StrokeColor");
                if (fill is null && stroke is null) continue;
                int bytes = (fill is null ? 0 : Encoding.UTF8.GetByteCount(fill.ToString()))
                          + (stroke is null ? 0 : Encoding.UTF8.GetByteCount(stroke.ToString()));
                if (bytes < MinimumPaintBytes) continue;
                candidates.Add((obj, page, kv.Key, fill, stroke, bytes));
            }
        }
        if (candidates.Count < 2) return 0;

        // 按颜色组合分组，仅提取出现 ≥2 次的组合
        var groups = candidates.GroupBy(c =>
            (c.Fill?.ToString() ?? "") + "\u0001" + (c.Stroke?.ToString() ?? ""),
            StringComparer.Ordinal).Where(g => g.Count() >= 2).ToList();
        if (groups.Count == 0) return 0;

        // 定位/创建文档资源文件
        var resLoc = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "DocumentRes")?.Value;
        var resKey = string.IsNullOrWhiteSpace(resLoc)
            ? ZipMapIO.Normalize(docDir + "/DocumentRes.xml")
            : ZipMapIO.Normalize(resLoc.StartsWith("/") ? resLoc : docDir + "/" + resLoc);
        var res = map.TryGetValue(resKey, out var resBytes) ? Load(resBytes) : new XElement(OFDElement.OfdNs + "Res");
        var drawParams = res.Elements().FirstOrDefault(e => e.Name.LocalName == "DrawParams");
        if (drawParams is null)
        {
            drawParams = new XElement(OFDElement.OfdNs + "DrawParams");
            res.Add(drawParams);
        }

        long maxId = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "MaxUnitID")?.Value is string s
            && long.TryParse(s, out var v) ? v : 0;
        int extracted = 0;
        foreach (var g in groups)
        {
            long id = ++maxId;
            var dp = new XElement(OFDElement.OfdNs + "DrawParam", new XAttribute("ID", id.ToString()));
            var first = g.First();
            if (first.Fill is not null) dp.Add(new XElement(first.Fill));
            if (first.Stroke is not null) dp.Add(new XElement(first.Stroke));
            drawParams.Add(dp);
            foreach (var use in g)
            {
                use.Fill?.Remove();
                use.Stroke?.Remove();
                use.Element.SetAttributeValue("DrawParam", id.ToString());
                map[use.Key] = Serialize(use.PageRoot);
            }
            extracted++;
        }
        // MaxUnitID 回写
        var maxEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "MaxUnitID");
        if (maxEl is not null) maxEl.Value = (maxId + 1).ToString();
        map[docKey] = Serialize(doc);
        if (string.IsNullOrWhiteSpace(resLoc))
        {
            doc.SetElementValue(OFDElement.OfdNs + "DocumentRes", resKey.Substring(docDir.Length + 1));
            map[docKey] = Serialize(doc);
        }
        map[resKey] = Serialize(res);
        return extracted;
    }

    private static XElement Load(byte[] bytes) => XElement.Parse(Encoding.UTF8.GetString(bytes));
    private static byte[] Serialize(XElement el)
    {
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), el);
        return Encoding.UTF8.GetBytes(doc.ToString());
    }
    private static string ParentDir(string key)
    {
        var i = key.LastIndexOf('/');
        return i < 0 ? string.Empty : key.Substring(0, i);
    }
}
