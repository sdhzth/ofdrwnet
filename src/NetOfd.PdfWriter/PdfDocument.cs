using System.IO.Compression;
using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// 间接引用（指向文档内的 PDF 对象）。对象号由 <see cref="PdfDocument.Add"/> 分配。
/// </summary>
public sealed class PdfReference : PdfObject
{
    public new int ObjectNumber { get; }
    public PdfReference(int objectNumber) => ObjectNumber = objectNumber;
    internal override void WriteTo(StringBuilder sb) => sb.Append(ObjectNumber).Append(" 0 R");
}

/// <summary>
/// 自研 PDF 文档容器：分配对象号、维护间接引用、序列化为 PDF 1.7 字节流。
/// <para>零第三方依赖。xref 表按 PDF 规范生成，流统一用 FlateDecode（.NET 内置 ZLibStream）。</para>
/// </summary>
public sealed class PdfDocument
{
    private readonly List<PdfObject> _objects = new();
    private readonly List<PdfPage> _pages = new();

    /// <summary>Catalog 对象（在 Save 时确保创建）。</summary>
    private PdfReference? _catalogRef;

    /// <summary>页面树根对象。</summary>
    private PdfReference? _pagesRef;

    /// <summary>文档信息对象（trailer /Info）。</summary>
    private PdfReference? _infoRef;

    /// <summary>书签树根（Catalog /Outlines）。</summary>
    private PdfReference? _outlineRootRef;

    /// <summary>嵌入文件名树条目（Catalog /Names /EmbeddedFiles /Names）。</summary>
    private readonly PdfArray _embeddedNames = new();

    /// <summary>文档级打开动作（Catalog /OpenAction）。</summary>
    private PdfObject? _openAction;

    public IReadOnlyList<PdfPage> Pages => _pages;

    /// <summary>取已导出页的间接引用，供书签 /Dest、链接目标等结构对象使用。</summary>
    public PdfReference PageReference(int index)
    {
        if (index < 0 || index >= _pages.Count) throw new ArgumentOutOfRangeException(nameof(index));
        return _pages[index].Reference;
    }

    /// <summary>FlateDecode 流的压缩级别。Fastest 压得松（体积 +10~38%），Optimal 对齐 PDFBox 默认。</summary>
    public CompressionLevel FlateCompression { get; set; } = CompressionLevel.Optimal;

    /// <summary>加入一个对象，返回其间接引用。</summary>
    public PdfReference Add(PdfObject obj)
    {
        if (obj is PdfReference) throw new ArgumentException("不能直接加入引用对象", nameof(obj));
        obj.ObjectNumber = _objects.Count + 1;
        obj.GenerationNumber = 0;
        _objects.Add(obj);
        return new PdfReference(obj.ObjectNumber);
    }

    /// <summary>替换一个对象（用于延迟生成的字体流等）。</summary>
    public void Replace(PdfReference reference, PdfObject replacement)
    {
        int index = reference.ObjectNumber - 1;
        if (index < 0 || index >= _objects.Count) throw new ArgumentOutOfRangeException(nameof(reference));
        replacement.ObjectNumber = reference.ObjectNumber;
        replacement.GenerationNumber = 0;
        _objects[index] = replacement;
    }

    /// <summary>创建空页并返回。</summary>
    public PdfPage AddPage(double widthPt, double heightPt)
    {
        var page = new PdfPage(this, widthPt, heightPt);
        _pages.Add(page);
        return page;
    }

    /// <summary>
    /// 写入文档信息字典（trailer /Info）。键为 PDF 标准名（Title/Author/Subject/Keywords/Creator/
    /// Producer/CreationDate/ModDate），值由调用方构造；中文文本用 <see cref="PdfString.FromText"/>。
    /// </summary>
    public void SetInfo(PdfDictionary info)
    {
        if (_infoRef is null) _infoRef = Add(info);
        else Replace(_infoRef, info);
    }

    /// <summary>
    /// 写入书签树（Catalog /Outlines）。无书签时调用无副作用，Catalog 不产生空 /Outlines。
    /// </summary>
    public void SetOutlines(IReadOnlyList<PdfOutlineItem> roots)
    {
        if (roots is null || roots.Count == 0) return;
        var rootRef = _outlineRootRef ??= Add(new PdfDictionary().Set("Type", "Outlines"));

        // 先为每个节点分配对象号并记录字典，再统一串联 First/Last/Prev/Next，
        // 避免 XObject / 字典顺序影响兄弟链的正确性。
        var dicts = new Dictionary<int, PdfDictionary>();
        var groups = new Dictionary<int, List<PdfReference>>();

        int AddNode(PdfOutlineItem item, int parentNumber)
        {
            var reference = Add(new PdfDictionary());
            var dict = new PdfDictionary()
                .Set("Title", PdfString.FromText(item.Title))
                .Set("Parent", new PdfReference(parentNumber));
            if (item.Destination is not null) dict.Set("Dest", item.Destination);
            dicts[reference.ObjectNumber] = dict;

            if (!groups.TryGetValue(parentNumber, out var group))
                groups[parentNumber] = group = new List<PdfReference>();
            group.Add(reference);

            int descendants = 0;
            foreach (var child in item.Children)
                descendants += AddNode(child, reference.ObjectNumber);
            if (descendants > 0)
                dict.Set("Count", item.Expanded ? descendants : -descendants);
            return 1 + descendants;
        }

        int total = 0;
        foreach (var root in roots) total += AddNode(root, rootRef.ObjectNumber);

        foreach (var (parentNumber, group) in groups)
        {
            if (parentNumber == rootRef.ObjectNumber)
            {
                Replace(rootRef, new PdfDictionary()
                    .Set("Type", "Outlines")
                    .Set("First", group[0])
                    .Set("Last", group[^1])
                    .Set("Count", total));
            }
            else if (dicts.TryGetValue(parentNumber, out var parentDict))
            {
                parentDict.Set("First", group[0]).Set("Last", group[^1]);
            }

            for (int i = 0; i < group.Count; i++)
            {
                var dict = dicts[group[i].ObjectNumber];
                if (i > 0) dict.Set("Prev", group[i - 1]);
                if (i < group.Count - 1) dict.Set("Next", group[i + 1]);
            }
        }

        foreach (var (number, dict) in dicts)
            Replace(new PdfReference(number), dict);
    }

    /// <summary>
    /// 嵌入附件（Catalog /Names /EmbeddedFiles）。附件字节以原始流写入（不经 Flate 压缩），
    /// 与 PDFBox PDEmbeddedFile 的默认行为一致。
    /// </summary>
    public PdfReference AddEmbeddedFile(string name, byte[] data, string? mimeType = null)
    {
        var stream = new PdfStream(data ?? Array.Empty<byte>());
        stream.Dictionary.Set("Type", "EmbeddedFile")
            .Set("Params", new PdfDictionary().Set("Size", data?.Length ?? 0));
        if (!string.IsNullOrWhiteSpace(mimeType))
            stream.Dictionary.Set("Subtype", new PdfName(mimeType!));
        var streamRef = Add(stream);

        var spec = new PdfDictionary()
            .Set("Type", "Filespec")
            .Set("F", new PdfString(name ?? string.Empty))
            .Set("UF", PdfString.FromText(name ?? string.Empty))
            .Set("EF", new PdfDictionary().Set("F", streamRef).Set("UF", streamRef));
        var specRef = Add(spec);

        _embeddedNames.Add(new PdfString(name ?? string.Empty)).Add(specRef);
        return specRef;
    }

    /// <summary>
    /// 设置文档级打开动作（Catalog /OpenAction）：目标数组（页引用 + Dest）或 URI 动作字典。
    /// 仅写入一次，重复调用覆盖。
    /// </summary>
    public void SetOpenAction(PdfObject action) => _openAction = action;

    /// <summary>
    /// 写入页面交互链接注释（/Annots → /Subtype /Link → /A）。
    /// <paramref name="rect"/> 为 PDF 页面坐标 [llx, lly, urx, ury]，单位 pt。
    /// <paramref name="action"/> 为 /A 的值（GoTo 动作字典或 URI 动作字典）。
    /// </summary>
    public void AddLinkAnnotation(int pageIndex, double[] rect, PdfDictionary action)
    {
        if (pageIndex < 0 || pageIndex >= _pages.Count) throw new ArgumentOutOfRangeException(nameof(pageIndex));
        if (rect is null || rect.Length != 4) throw new ArgumentException("链接注释矩形必须为 4 个数值", nameof(rect));
        var annot = new PdfDictionary()
            .Set("Type", "Annot")
            .Set("Subtype", "Link")
            .Set("Rect", new PdfArray(rect.Select(r => (PdfObject)new PdfNumber(r)).ToArray()))
            .Set("Border", new PdfArray(new PdfNumber(0), new PdfNumber(0), new PdfNumber(0)))
            .Set("A", action);
        var reference = Add(annot);
        _pages[pageIndex].AddAnnotation(reference);
    }

    /// <summary>GoTo 动作字典（/S /GoTo + /D 目标数组）。</summary>
    public static PdfDictionary GoToAction(PdfArray destination) =>
        new PdfDictionary().Set("S", "GoTo").Set("D", destination);

    /// <summary>URI 动作字典（/S /URI + /URI）。</summary>
    public static PdfDictionary UriAction(string uri) =>
        new PdfDictionary().Set("S", "URI").Set("URI", new PdfString(uri ?? string.Empty));

    /// <summary>Launch 动作字典（/S /Launch + /F 文件说明），用于 GotoA 附件跳转。</summary>
    public static PdfDictionary LaunchAction(PdfReference fileSpec) =>
        new PdfDictionary().Set("S", "Launch").Set("F", fileSpec);

    /// <summary>序列化整个文档到字节数组。</summary>
    public byte[] Save()
    {
        using var output = new MemoryStream();
        SaveTo(output);
        return output.ToArray();
    }

    /// <summary>
    /// P1-P9：流式序列化整个文档到 <paramref name="output"/>。
    /// <para>
    /// 与 <see cref="Save"/> 字节完全一致；区别是对象直接写入目标流，不再先构造整文档
    /// <c>MemoryStream</c> 再 <c>ToArray()</c> + 二次 Write，导出大文档时内存峰值从约 2× 文档降到约 1×。
    /// xref 偏移量表仍在内存累积（每对象 8 字节，可忽略）。
    /// </para>
    /// </summary>
    public void SaveTo(Stream output)
    {
        if (output is null) throw new ArgumentNullException(nameof(output));
        // 先创建页面树和 Catalog（此时每个 Page 的内容流、资源字典已就绪）
        EnsureCatalog();
        // 自己维护写入计数，不依赖 output.Position —— 支持网络/管道等不可 Seek 的只写流。
        long written = 0;
        void WriteText(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            output.Write(bytes, 0, bytes.Length);
            written += bytes.Length;
        }
        void WriteBytes(byte[] bytes, int offset, int count)
        {
            output.Write(bytes, offset, count);
            written += count;
        }
        void WriteByteValue(byte b)
        {
            output.WriteByte(b);
            written++;
        }

        WriteText("%PDF-1.7\n%");
        WriteByteValue(0xE2); WriteByteValue(0xE3); WriteByteValue(0xCF); WriteByteValue(0xD3);
        WriteByteValue((byte)'\n'); // 二进制标记行

        var offsets = new List<long>(_objects.Count + 1) { 0 }; // 对象号从 1 开始
        foreach (var obj in _objects)
        {
            offsets.Add(written);
            WriteText($"{obj.ObjectNumber} 0 obj\n");
            if (obj is PdfStream stream)
            {
                byte[] data = CompressIfNeeded(stream);
                stream.Dictionary.Set("Length", data.Length);
                var sb = new StringBuilder();
                stream.WriteTo(sb);
                WriteText(sb.ToString());
                WriteText("\nstream\n");
                WriteBytes(data, 0, data.Length);
                WriteText("\nendstream\n");
            }
            else
            {
                var sb = new StringBuilder();
                obj.WriteTo(sb);
                WriteText(sb.ToString());
                WriteText("\n");
            }
            WriteText("endobj\n");
        }

        long xrefOffset = written;
        var xref = new StringBuilder();
        xref.Append($"xref\n0 {_objects.Count + 1}\n");
        xref.Append("0000000000 65535 f \n");
        for (int i = 1; i <= _objects.Count; i++)
            xref.Append($"{offsets[i]:D10} 00000 n \n");
        xref.Append("trailer\n");
        var trailer = new PdfDictionary()
            .Set("Size", _objects.Count + 1)
            .Set("Root", _catalogRef!);
        if (_infoRef is not null) trailer.Set("Info", _infoRef);
        trailer.WriteTo(xref);
        xref.Append($"\nstartxref\n{xrefOffset}\n%%EOF\n");
        WriteText(xref.ToString());
    }

    private byte[] CompressIfNeeded(PdfStream stream)
    {
        var raw = stream.GetRawData();
        // 只有 FlateDecode 需要压缩；DCTDecode(JPEG) 等原始流保持原样
        if (!stream.Dictionary.TryGet("Filter", out var filter) || filter is not PdfName name) return raw;
        if (name.Value != "FlateDecode") return raw;
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, FlateCompression, leaveOpen: true))
            z.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    private void EnsureCatalog()
    {
        if (_catalogRef is not null) return;
        // 创建页树
        var pagesDict = new PdfDictionary()
            .Set("Type", "Pages")
            .Set("Count", _pages.Count);
        var kids = new PdfArray();
        foreach (var page in _pages) kids.Add(page.Reference);
        pagesDict.Set("Kids", kids);
        _pagesRef = Add(pagesDict);

        foreach (var page in _pages) page.FinalizePage(_pagesRef);

        var catalog = new PdfDictionary()
            .Set("Type", "Catalog")
            .Set("Pages", _pagesRef);
        if (_outlineRootRef is not null)
            catalog.Set("Outlines", _outlineRootRef).Set("PageMode", new PdfName("UseOutlines"));
        if (_embeddedNames.Count > 0)
            catalog.Set("Names", new PdfDictionary().Set("EmbeddedFiles",
                new PdfDictionary().Set("Names", _embeddedNames)));
        if (_openAction is not null) catalog.Set("OpenAction", _openAction);
        _catalogRef = Add(catalog);
    }
}

/// <summary>PDF 页面：持有内容流与资源字典。</summary>
public sealed class PdfPage
{
    private readonly PdfDocument _doc;
    private readonly PdfDictionary _resources = new();
    private readonly List<PdfReference> _contentStreams = new();
    private readonly List<PdfReference> _annotations = new();
    private readonly double _widthPt, _heightPt;

    internal PdfReference Reference { get; }

    /// <summary>页面宽度（pt）。</summary>
    public double WidthPt => _widthPt;

    /// <summary>页面高度（pt）。</summary>
    public double HeightPt => _heightPt;

    /// <summary>
    /// 页面资源字典（字体 / XObject / ExtGState / Pattern）。
    /// Form XObject 等需要与所在页共享同一资源表时可直接引用此实例。
    /// </summary>
    public PdfDictionary Resources => _resources;

    internal PdfPage(PdfDocument doc, double widthPt, double heightPt)
    {
        _doc = doc;
        _widthPt = widthPt;
        _heightPt = heightPt;
        // 先占位，FinalizePage 时替换为完整字典
        Reference = doc.Add(new PdfDictionary());
    }

    /// <summary>加入一个内容流（字节由调用方生成，自动 FlateDecode）。</summary>
    public PdfReference AddContent(byte[] content)
    {
        var stream = new PdfStream(content).UseFlate();
        var reference = _doc.Add(stream);
        _contentStreams.Add(reference);
        return reference;
    }

    /// <summary>向页面资源字典登记字体 / XObject 等。</summary>
    public void AddResource(string category, string name, PdfReference reference)
    {
        if (!_resources.TryGet(category, out var value) || value is not PdfDictionary dict)
        {
            dict = new PdfDictionary();
            _resources.Set(category, dict);
        }
        dict.Set(name, reference);
    }

    internal void AddAnnotation(PdfReference reference) => _annotations.Add(reference);

    internal void FinalizePage(PdfReference parentRef)
    {
        var contents = new PdfArray();
        foreach (var s in _contentStreams) contents.Add(s);
        var dict = new PdfDictionary()
            .Set("Type", "Page")
            .Set("Parent", parentRef)
            .Set("MediaBox", new PdfArray(new PdfNumber(0), new PdfNumber(0),
                new PdfNumber(_widthPt), new PdfNumber(_heightPt)))
            .Set("Resources", _resources);
        if (_contentStreams.Count > 0) dict.Set("Contents", contents);
        if (_annotations.Count > 0) dict.Set("Annots", new PdfArray(_annotations.ToArray()));
        _doc.Replace(Reference, dict);
    }
}
