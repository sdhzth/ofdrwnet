using System.Globalization;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.Action;
using NetOfd.Core.Action.ActionType;
using NetOfd.Core.Action.ActionType.ActionGoto;
using NetOfd.Core.Annotation.PageAnnot;
using NetOfd.Core.BasicStructure.Outlines;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Core.BasicType;
using NetOfd.Core.Graph.Tight;
using NetOfd.PdfWriter;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 原生 PDF 文档级结构写入：对齐 Java ofdrw 2.5.4 <c>PdfStructureWriter.writeAll()</c> 的
/// 五项——文档信息（/Info）、书签大纲（/Outlines）、交互链接注释（/Annots /Link）、
/// 嵌入附件（/Names /EmbeddedFiles）、打开动作（/OpenAction）。
/// <para>水印/图章类注释的外观已由页面内容流重绘，不写出无 /AP 的注释对象（与 Java 决策一致）。</para>
/// </summary>
internal static class NativePdfStructureWriter
{
    private const double MmToPt = 72.0 / 25.4;
    private const string Producer = "NetOfd (native PDF exporter)";

    /// <param name="doc">目标 PDF</param>
    /// <param name="reader">OFD 读取器</param>
    /// <param name="exported">已导出页在原文档中的页码（0 起，与 PDF 页序一致）</param>
    public static void Write(PdfDocument doc, OFDReader reader, IReadOnlyList<int> exported)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(reader);

        var ctx = new Context(doc, reader, exported);
        WriteInfo(doc, reader);
        ctx.CollectBookmarkTargets();
        ctx.WriteOutlines();
        ctx.WriteAttachments();
        ctx.WriteAnnotations();
        ctx.WriteOpenAction();
    }

    private sealed class Context
    {
        private readonly PdfDocument _doc;
        private readonly OFDReader _reader;
        private readonly double[] _heights = [];
        private readonly Dictionary<string, int> _pageById = new(StringComparer.Ordinal);
        /// <summary>书签名 → PDF 目标数组（Goto/Bookmark 前向引用）。</summary>
        private readonly Dictionary<string, PdfArray> _bookmarkTargets = new(StringComparer.Ordinal);
        /// <summary>附件 ID / 名称 → Filespec 引用（GotoA 动作）。</summary>
        private readonly Dictionary<string, PdfReference> _attachmentSpecs = new(StringComparer.Ordinal);

        public Context(PdfDocument doc, OFDReader reader, IReadOnlyList<int> exported)
        {
            _doc = doc;
            _reader = reader;
            _heights = new double[exported.Count];
            for (int i = 0; i < exported.Count; i++)
            {
                var id = reader.GetPageObjectId(exported[i] + 1)?.Value.ToString();
                if (id is not null) _pageById[id] = i;
                _heights[i] = PageSizeUtil.GetPageSize(reader, exported[i]).Height;
            }
        }

        /// <summary>第一遍收集所有书签的标题 → 目标，供 Goto/Bookmark 前向引用。</summary>
        public void CollectBookmarkTargets()
        {
            var elements = _reader.GetDocument()?.Outlines?.GetOutlineElems();
            if (elements is null) return;
            void Walk(IEnumerable<CT_OutlineElem> list)
            {
                foreach (var elem in list)
                {
                    var dest = ResolveDest(elem);
                    if (!string.IsNullOrWhiteSpace(elem.Title) && dest is not null)
                        _bookmarkTargets[elem.Title!] = dest;
                    Walk(elem.GetOutlineElems());
                }
            }
            Walk(elements);
        }

        public void WriteOutlines()
        {
            var elements = _reader.GetDocument()?.Outlines?.GetOutlineElems();
            if (elements is null || elements.Count == 0) return;
            var roots = new List<PdfOutlineItem>(elements.Count);
            foreach (var elem in elements) roots.Add(BuildItem(elem));
            _doc.SetOutlines(roots);
        }

        private PdfOutlineItem BuildItem(CT_OutlineElem elem)
        {
            var item = new PdfOutlineItem(elem.Title ?? string.Empty)
            {
                Expanded = elem.Expanded,
                Destination = ResolveDest(elem)
            };
            foreach (var child in elem.GetOutlineElems()) item.AddChild(BuildItem(child));
            return item;
        }

        private PdfArray? ResolveDest(CT_OutlineElem elem)
        {
            var action = elem.Actions?.GetActions()
                .Select(a => a.GetAction())
                .OfType<Goto>()
                .FirstOrDefault();
            return action is null ? null : ResolveGoto(action.GetTarget());
        }

        private PdfArray? ResolveGoto(IOFDGotoTarget? target) => target switch
        {
            CT_Dest dest => BuildDest(dest),
            Bookmark bookmark when bookmark.BookmarkName is { } name =>
                _bookmarkTargets.TryGetValue(name, out var t) ? t : null,
            _ => null
        };

        private PdfArray? BuildDest(CT_Dest dest)
        {
            var pageId = dest.PageID?.Value.ToString();
            if (pageId is null || !_pageById.TryGetValue(pageId, out int index) ||
                index < 0 || index >= _heights.Length)
                return null; // 目标页未导出时跳过，与 Java 一致

            PdfObject? X(string name)
            {
                var v = Attribute(dest.Element, name);
                return v is null ? PdfNull.Instance : new PdfNumber(v.Value * MmToPt);
            }
            // OFD Top 自页顶向下，PDF /XYZ /FitH /FitR 的 Y 自页底向上。
            PdfObject? Y(string name)
            {
                var v = Attribute(dest.Element, name);
                return v is null ? PdfNull.Instance
                    : new PdfNumber((_heights[index] - v.Value) * MmToPt);
            }
            var page = _doc.PageReference(index);
            return dest.Type switch
            {
                DestType.Fit => new PdfArray().Add(page).Add("Fit"),
                DestType.FitH => new PdfArray().Add(page).Add("FitH").Add(Y("Top")!),
                DestType.FitV => new PdfArray().Add(page).Add("FitV").Add(X("Left")!),
                DestType.FitR => new PdfArray().Add(page).Add("FitR")
                    .Add(X("Left")!).Add(Y("Bottom")!).Add(X("Right")!).Add(Y("Top")!),
                _ => new PdfArray().Add(page).Add("XYZ").Add(X("Left")!).Add(Y("Top")!)
                    .Add(Attribute(dest.Element, "Zoom") is { } z ? new PdfNumber(z) : PdfNull.Instance)
            };
        }

        private static double? Attribute(XElement element, string name)
        {
            var value = element.Attribute(name)?.Value;
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number : null;
        }

        public void WriteAttachments()
        {
            foreach (var attachment in _reader.GetAttachmentList())
            {
                if (string.IsNullOrWhiteSpace(attachment.Name)) continue;
                var bytes = _reader.GetAttachmentFile(attachment.Name);
                if (bytes is null) continue;
                var spec = _doc.AddEmbeddedFile(attachment.Name, bytes, MimeType(attachment.Format));
                if (!string.IsNullOrWhiteSpace(attachment.ID)) _attachmentSpecs[attachment.ID] = spec;
                _attachmentSpecs[attachment.Name] = spec;
            }
        }

        /// <summary>
        /// 写入交互链接注释：每页的 Link 注释 + Goto/URI/GotoA 动作。
        /// 对齐 Java AnnotationMapper + PdfStructureWriter.toPdfAnnotation 的语义：
        /// 只有 Link 类型生成 /Link 注释，静态外观类（Path/Stamp/Watermark/Highlight）由页面内容流绘制。
        /// </summary>
        public void WriteAnnotations()
        {
            foreach (var entity in _reader.GetAnnotationEntities())
            {
                if (!_pageById.TryGetValue(entity.PageId, out int pageIndex)) continue;
                foreach (var annot in entity.Annots)
                {
                    if (annot.Visible == false) continue;
                    if (annot.Type != AnnotType.Link) continue;
                    var boundary = BoundaryOf(annot);
                    if (boundary is null || boundary.Width <= 0 || boundary.Height <= 0) continue;
                    var action = MapAction(annot);
                    if (action is null) continue;

                    double x0 = boundary.TopLeftX * MmToPt;
                    double urx = (boundary.TopLeftX + boundary.Width) * MmToPt;
                    double ury = (_heights[pageIndex] - boundary.TopLeftY) * MmToPt;
                    double lly = (_heights[pageIndex] - boundary.TopLeftY - boundary.Height) * MmToPt;
                    _doc.AddLinkAnnotation(pageIndex, new[] { x0, lly, urx, ury }, action);
                }
            }
        }

        /// <summary>注释热区：优先 Appearance.Boundary，否则取动作区域的包围盒。</summary>
        private static STBox? BoundaryOf(Annot annot)
        {
            if (annot.Appearance?.Boundary is { } b) return b;
            var actionsEl = annot.Element.Element(OFDElement.OfdNs + "Actions")
                ?? annot.Element.Elements().FirstOrDefault(e => e.Name.LocalName == "Actions");
            if (actionsEl is null) return null;
            foreach (var actionEl in actionsEl.Elements().Where(e => e.Name.LocalName == "Action"))
            {
                var region = actionEl.Elements().FirstOrDefault(e => e.Name.LocalName == "Region");
                if (region is null) continue;
                foreach (var areaEl in region.Elements().Where(e => e.Name.LocalName == "Area"))
                {
                    var box = BoundaryOf(new CT_Area(areaEl));
                    if (box is not null) return box;
                }
            }
            return null;
        }

        private static STBox? BoundaryOf(CT_Area area)
        {
            if (area.Start is not { } start) return null;
            double minX = start.X, maxX = start.X, minY = start.Y, maxY = start.Y;
            void Add(double x, double y)
            {
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }
            foreach (var cmd in area.GetCommands())
            {
                var v = cmd.OperandValues;
                for (int i = 0; i + 1 < v.Length; i += 2) Add(v[i], v[i + 1]);
            }
            return new STBox(minX, minY, maxX - minX, maxY - minY);
        }

        /// <summary>注释动作 → PDF /A 字典。Sound/Movie 不支持，跳过。</summary>
        private PdfDictionary? MapAction(Annot annot)
        {
            var actionsEl = annot.Element.Element(OFDElement.OfdNs + "Actions")
                ?? annot.Element.Elements().FirstOrDefault(e => e.Name.LocalName == "Actions");
            if (actionsEl is null) return null;
            foreach (var ctAction in actionsEl.Elements().Where(e => e.Name.LocalName == "Action"))
            {
                var action = new CT_Action(ctAction).GetAction();
                switch (action)
                {
                    case URI uri when !string.IsNullOrWhiteSpace(uri.UriValue):
                        return PdfDocument.UriAction(uri.UriValue!);
                    case GotoA gotoA when !string.IsNullOrWhiteSpace(gotoA.AttachID):
                        return _attachmentSpecs.TryGetValue(gotoA.AttachID!, out var spec)
                            ? PdfDocument.LaunchAction(spec) : null;
                    case Goto gotoAction:
                        var dest = ResolveGoto(gotoAction.GetTarget());
                        return dest is null ? null : PdfDocument.GoToAction(dest);
                    default:
                        continue;
                }
            }
            return null;
        }

        /// <summary>文档级打开动作（Document/Actions 的第一个可映射动作）。</summary>
        public void WriteOpenAction()
        {
            var actions = _reader.GetDocument()?.Actions;
            if (actions is null) return;
            foreach (var ctAction in actions.GetActions())
            {
                switch (ctAction.GetAction())
                {
                    case Goto gotoAction:
                        var dest = ResolveGoto(gotoAction.GetTarget());
                        if (dest is not null) { _doc.SetOpenAction(dest); return; }
                        break;
                    case URI uri when !string.IsNullOrWhiteSpace(uri.UriValue):
                        _doc.SetOpenAction(PdfDocument.UriAction(uri.UriValue!));
                        return;
                    // Sound/Movie 不支持（Java 决策 18）
                }
            }
        }
    }

    private static void WriteInfo(PdfDocument doc, OFDReader reader)
    {
        var info = new PdfDictionary().Set("Producer", new PdfString(Producer));
        var meta = reader.GetOfd().GetFirstDocBody()?.DocInfo;
        if (meta is not null)
        {
            SetText(info, "Title", meta.Title);
            SetText(info, "Author", meta.Author);
            SetText(info, "Subject", meta.Subject);
            var keywords = meta.GetKeywords()?.GetKeywords();
            if (keywords is { Count: > 0 })
                info.Set("Keywords", PdfString.FromText(string.Join(", ", keywords)));
            string? creator = meta.Creator;
            if (!string.IsNullOrWhiteSpace(meta.CreatorVersion))
                creator = string.IsNullOrWhiteSpace(creator)
                    ? meta.CreatorVersion
                    : creator + " " + meta.CreatorVersion;
            SetText(info, "Creator", creator);
            SetDate(info, "CreationDate", meta.CreationDate);
            SetDate(info, "ModDate", meta.ModDate);
        }
        // Java 侧无论有无 DocInfo 都写 /Producer，因此 Info 字典总是存在。
        doc.SetInfo(info);
    }

    private static void SetText(PdfDictionary dict, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)) dict.Set(key, PdfString.FromText(value));
    }

    private static void SetDate(PdfDictionary dict, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) return;
        // PDF 日期：D:YYYYMMDDHHmmSS；无时区后缀时阅读器按本地时间解释（与 PDFBox 写入一致）。
        dict.Set(key, new PdfString("D:" + dt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)));
    }

    private static string MimeType(string? format) => format?.Trim().ToUpperInvariant() switch
    {
        "PNG" => "image/png",
        "JPG" or "JPEG" => "image/jpeg",
        "GIF" => "image/gif",
        "BMP" => "image/bmp",
        "TXT" => "text/plain",
        "XML" or "HTML" or "HTM" => "text/xml",
        "PDF" => "application/pdf",
        "ZIP" => "application/zip",
        "JSON" => "application/json",
        _ => "application/octet-stream"
    };
}
