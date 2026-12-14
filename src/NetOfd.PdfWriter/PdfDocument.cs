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

    public IReadOnlyList<PdfPage> Pages => _pages;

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

    /// <summary>序列化整个文档。</summary>
    public byte[] Save()
    {
        // 先创建页面树和 Catalog（此时每个 Page 的内容流、资源字典已就绪）
        EnsureCatalog();
        var output = new MemoryStream();
        void WriteText(string text)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(text);
            output.Write(bytes, 0, bytes.Length);
        }

        WriteText("%PDF-1.7\n%");
        output.WriteByte(0xE2); output.WriteByte(0xE3); output.WriteByte(0xCF); output.WriteByte(0xD3);
        output.WriteByte((byte)'\n'); // 二进制标记行

        var offsets = new List<long>(_objects.Count + 1) { 0 }; // 对象号从 1 开始
        foreach (var obj in _objects)
        {
            offsets.Add(output.Position);
            WriteText($"{obj.ObjectNumber} 0 obj\n");
            if (obj is PdfStream stream)
            {
                byte[] data = CompressIfNeeded(stream);
                stream.Dictionary.Set("Length", data.Length);
                var sb = new StringBuilder();
                stream.WriteTo(sb);
                WriteText(sb.ToString());
                WriteText("\nstream\n");
                output.Write(data, 0, data.Length);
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

        long xrefOffset = output.Position;
        var xref = new StringBuilder();
        xref.Append($"xref\n0 {_objects.Count + 1}\n");
        xref.Append("0000000000 65535 f \n");
        for (int i = 1; i <= _objects.Count; i++)
            xref.Append($"{offsets[i]:D10} 00000 n \n");
        xref.Append("trailer\n");
        var trailer = new PdfDictionary()
            .Set("Size", _objects.Count + 1)
            .Set("Root", _catalogRef!);
        trailer.WriteTo(xref);
        xref.Append($"\nstartxref\n{xrefOffset}\n%%EOF\n");
        WriteText(xref.ToString());
        return output.ToArray();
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
        _catalogRef = Add(catalog);
    }
}

/// <summary>PDF 页面：持有内容流与资源字典。</summary>
public sealed class PdfPage
{
    private readonly PdfDocument _doc;
    private readonly PdfDictionary _resources = new();
    private readonly List<PdfReference> _contentStreams = new();
    private readonly double _widthPt, _heightPt;

    internal PdfReference Reference { get; }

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
        _doc.Replace(Reference, dict);
    }
}
