using System.Globalization;
using NetOfd.Core.Action;
using NetOfd.Core.Action.ActionType.ActionGoto;
using NetOfd.Core.BasicStructure.Outlines;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.PdfWriter;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 原生 PDF 文档级结构写入：对齐 Java ofdrw 2.5.4 <c>PdfStructureWriter.writeAll()</c> 的
/// 三个可自包含部分——文档信息（/Info）、书签大纲（/Outlines）、嵌入附件（/Names /EmbeddedFiles）。
/// <para>
/// 交互注释（OFD Actions → PDF /Link）与结构树标记（/StructTreeRoot）依赖更完整的动作/外观映射，
/// 本轮不做；页面内容（含注释外观）已由 <see cref="OwnPdfRenderer"/> 重绘。
/// </para>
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

        WriteInfo(doc, reader);
        WriteOutlines(doc, reader, exported);
        WriteAttachments(doc, reader);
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

    private static void WriteOutlines(PdfDocument doc, OFDReader reader, IReadOnlyList<int> exported)
    {
        var elements = reader.GetDocument()?.Outlines?.GetOutlineElems();
        if (elements is null || elements.Count == 0) return;

        var pageById = new Dictionary<string, int>(StringComparer.Ordinal);
        var heights = new double[exported.Count];
        for (int i = 0; i < exported.Count; i++)
        {
            var id = reader.GetPageObjectId(exported[i] + 1)?.Value.ToString();
            if (id is not null) pageById[id] = i;
            heights[i] = PageSizeUtil.GetPageSize(reader, exported[i]).Height;
        }

        // 第一遍收集“标题 → 目标”，供 Goto/Bookmark 的前向引用使用（对齐 Java OutlineMapper）。
        var bookmarkTargets = new Dictionary<string, PdfArray>(StringComparer.Ordinal);
        void CollectTargets(IEnumerable<CT_OutlineElem> list)
        {
            foreach (var elem in list)
            {
                var dest = ResolveDest(doc, elem, pageById, heights, bookmarkTargets);
                if (!string.IsNullOrWhiteSpace(elem.Title) && dest is not null)
                    bookmarkTargets[elem.Title!] = dest;
                CollectTargets(elem.GetOutlineElems());
            }
        }
        CollectTargets(elements);

        var roots = new List<PdfOutlineItem>(elements.Count);
        foreach (var elem in elements)
            roots.Add(BuildItem(doc, elem, pageById, heights, bookmarkTargets));
        doc.SetOutlines(roots);
    }

    private static PdfOutlineItem BuildItem(
        PdfDocument doc, CT_OutlineElem elem, Dictionary<string, int> pageById, double[] heights,
        Dictionary<string, PdfArray> bookmarkTargets)
    {
        var item = new PdfOutlineItem(elem.Title ?? string.Empty)
        {
            Expanded = elem.Expanded,
            Destination = ResolveDest(doc, elem, pageById, heights, bookmarkTargets)
        };
        foreach (var child in elem.GetOutlineElems())
            item.AddChild(BuildItem(doc, child, pageById, heights, bookmarkTargets));
        return item;
    }

    private static PdfArray? ResolveDest(
        PdfDocument doc, CT_OutlineElem elem, Dictionary<string, int> pageById, double[] heights,
        Dictionary<string, PdfArray> bookmarkTargets)
    {
        var action = elem.Actions?.GetActions()
            .Select(a => a.GetAction())
            .OfType<Goto>()
            .FirstOrDefault();
        if (action is null) return null;

        switch (action.GetTarget())
        {
            case CT_Dest dest:
                return BuildDest(doc, dest, pageById, heights);
            case Bookmark bookmark when bookmark.BookmarkName is { } name:
                return bookmarkTargets.TryGetValue(name, out var target) ? target : null;
            default:
                return null;
        }
    }

    private static PdfArray? BuildDest(PdfDocument doc, CT_Dest dest, Dictionary<string, int> pageById, double[] heights)
    {
        var pageId = dest.PageID?.Value.ToString();
        if (pageId is null || !pageById.TryGetValue(pageId, out int index) || index < 0 || index >= heights.Count())
            return null; // 目标页未导出（页子集导出）时跳过书签目标，与 Java 一致

        PdfObject? X(string name)
        {
            var v = Attribute(dest, name);
            return v is null ? PdfNull.Instance : new PdfNumber(v.Value * MmToPt);
        }

        // OFD 的 Top 从页面顶端向下量，PDF /XYZ /FitH /FitR 的 Y 从底端向上量。
        PdfObject? Y(string name)
        {
            var v = Attribute(dest, name);
            return v is null ? PdfNull.Instance : new PdfNumber((heights[index] - v.Value) * MmToPt);
        }

        var page = doc.PageReference(index);
        return dest.Type switch
        {
            DestType.Fit => new PdfArray().Add(page).Add("Fit"),
            DestType.FitH => new PdfArray().Add(page).Add("FitH").Add(Y("Top")!),
            DestType.FitV => new PdfArray().Add(page).Add("FitV").Add(X("Left")!),
            DestType.FitR => new PdfArray().Add(page).Add("FitR")
                .Add(X("Left")!).Add(Y("Bottom")!).Add(X("Right")!).Add(Y("Top")!),
            _ => new PdfArray().Add(page).Add("XYZ").Add(X("Left")!).Add(Y("Top")!)
                .Add(Attribute(dest, "Zoom") is { } z ? new PdfNumber(z) : PdfNull.Instance)
        };
    }

    private static double? Attribute(CT_Dest dest, string name)
    {
        var value = dest.Element.Attribute(name)?.Value;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number : null;
    }

    private static void WriteAttachments(PdfDocument doc, OFDReader reader)
    {
        foreach (var attachment in reader.GetAttachmentList())
        {
            if (string.IsNullOrWhiteSpace(attachment.Name)) continue;
            var bytes = reader.GetAttachmentFile(attachment.Name);
            if (bytes is null) continue;
            doc.AddEmbeddedFile(attachment.Name, bytes, MimeType(attachment.Format));
        }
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
