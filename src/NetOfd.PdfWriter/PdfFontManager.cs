using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// PDF 字体资源：一个逻辑字体（源 TTF + 已用 GID 集合）→ 一组 PDF 间接对象。
/// </summary>
public sealed class PdfFontResource
{
    public required string ResourceName { get; init; }
    public required string BaseFontName { get; init; }
    public required TrueTypeReader Reader { get; init; }
    public HashSet<int> UsedGlyphs { get; } = new();
    /// <summary>GID → Unicode 码位，用于 ToUnicode CMap（同一 GID 保留首次登记的码位）。</summary>
    public Dictionary<int, int> ToUnicodeMap { get; } = new();
    public PdfReference? FontRef { get; set; }
}

/// <summary>
/// Type0 字体工厂：按 Identity-H 编码，CID == GID，配套 ToUnicode 保证文字可提取。
/// <para>
/// 字体对象跨页复用（同一源字体只嵌入一次）。所有字体对象在 <see cref="FinalizeAll"/> 时
/// 才真正写入文档——此时已收集全部页面的字形，可一次性做正确的子集化。
/// </para>
/// </summary>
public sealed class PdfFontManager
{
    private readonly PdfDocument _doc;
    private readonly Dictionary<string, PdfFontResource> _fonts = new(StringComparer.OrdinalIgnoreCase);
    private int _nextIndex = 1;

    public PdfFontManager(PdfDocument doc) => _doc = doc;

    /// <summary>注册字体并返回资源名（相同 key 复用）。</summary>
    public PdfFontResource Register(string key, TrueTypeReader reader)
    {
        if (_fonts.TryGetValue(key, out var existing)) return existing;
        var resource = new PdfFontResource
        {
            ResourceName = "F" + _nextIndex++,
            BaseFontName = "AAAAAA+" + Sanitize(reader.PostScriptName),
            Reader = reader
        };
        _fonts[key] = resource;
        return resource;
    }

    /// <summary>登记字形到 Unicode 的映射（用于 ToUnicode），同时标记字形已用。</summary>
    public void UseGlyph(PdfFontResource font, int gid, int codePoint)
    {
        font.UsedGlyphs.Add(gid);
        font.ToUnicodeMap.TryAdd(gid, codePoint);
    }

    /// <summary>为每页的字体资源字典登记所有字体（即使某页未用到，也无副作用）。</summary>
    public void RegisterToPage(PdfPage page)
    {
        foreach (var font in _fonts.Values)
        {
            if (font.FontRef is null) continue; // FinalizeAll 之前尚未创建
            page.AddResource("Font", font.ResourceName, font.FontRef);
        }
    }

    /// <summary>
    /// 生成所有字体的 PDF 对象。必须在全部页面内容流生成后、文档 Save 之前调用。
    /// </summary>
    public void FinalizeAll()
    {
        foreach (var font in _fonts.Values)
        {
            var fontFile = BuildFontFile2(font);
            var fontFileRef = _doc.Add(fontFile);

            var bbox = font.Reader.GetFontBBox();
            var descriptor = new PdfDictionary()
                .Set("Type", "FontDescriptor")
                .Set("FontName", font.BaseFontName)
                .Set("Flags", 4) // Symbolic
                .Set("FontBBox", new PdfArray(new PdfObject[]
                {
                    new PdfNumber(bbox.xMin), new PdfNumber(bbox.yMin),
                    new PdfNumber(bbox.xMax), new PdfNumber(bbox.yMax)
                }))
                .Set("ItalicAngle", font.Reader.ItalicAngle)
                .Set("Ascent", font.Reader.Ascender)
                .Set("Descent", font.Reader.Descender)
                .Set("CapHeight", font.Reader.Ascender)
                .Set("StemV", 80)
                .Set("FontFile2", fontFileRef);
            var descriptorRef = _doc.Add(descriptor);

            // CIDFontType2（Identity 编码：CID == GID）
            var cidFont = new PdfDictionary()
                .Set("Type", "Font")
                .Set("Subtype", "CIDFontType2")
                .Set("BaseFont", font.BaseFontName)
                .Set("CIDSystemInfo", new PdfDictionary()
                    // PDF 规范要求 Registry/Ordering 是字符串而非名字对象；
                    // 写成 /Adobe 会让 pdfminer/pdfplumber 崩溃（PSLiteral.decode）→ 提取 0 字符
                    .Set("Registry", (PdfObject)new PdfString("Adobe"))
                    .Set("Ordering", (PdfObject)new PdfString("Identity"))
                    .Set("Supplement", 0))
                .Set("FontDescriptor", descriptorRef)
                .Set("DW", 1000);
            // /W 数组：连续同宽 CID 合并为区间 `c1 c2 w`，其余为 `c [w]`。
            // PDF 规范要求 CID 与宽度数组平铺，不能写成 [[cid [w]] ...]（PdfPig 会报 ArrayToken 解析失败）。
            // 逐 CID 写法会让 pdfminer/pdfplumber 的宽度解析退化到近 O(n²)（数万 CID 时解析达分钟级）。
            // 宽度必须是 1/1000 em：hmtx 是原始字体单位（宋体 upem=256 → 全宽应写 1000 而非 256）。
            var widths = new PdfArray();
            var ordered = font.UsedGlyphs.OrderBy(g => g).ToList();
            double Advance1000(int g) => font.Reader.GetAdvanceWidth1000(g);
            int i = 0;
            while (i < ordered.Count)
            {
                int start = ordered[i];
                double w0 = Advance1000(start);
                int j = i + 1;
                while (j < ordered.Count && ordered[j] == ordered[j - 1] + 1 &&
                       Math.Abs(Advance1000(ordered[j]) - w0) < 0.5)
                    j++;
                if (j - i >= 2)
                {
                    widths.Add(new PdfNumber(start));
                    widths.Add(new PdfNumber(ordered[j - 1]));
                    widths.Add(new PdfNumber(Math.Round(w0, 1)));
                }
                else
                {
                    widths.Add(new PdfNumber(start));
                    widths.Add(new PdfArray(new PdfObject[] { new PdfNumber(Math.Round(w0, 1)) }));
                }
                i = j;
            }
            if (ordered.Count > 0) cidFont.Set("W", widths);
            // CIDToGIDMap /Identity 可省略（默认值），显式写出更稳健
            cidFont.Set("CIDToGIDMap", "Identity");
            var cidFontRef = _doc.Add(cidFont);

            // ToUnicode CMap
            PdfReference? toUnicodeRef = null;
            if (font.ToUnicodeMap.Count > 0)
                toUnicodeRef = _doc.Add(new PdfStream(Encoding.ASCII.GetBytes(BuildToUnicode(font))));

            var type0 = new PdfDictionary()
                .Set("Type", "Font")
                .Set("Subtype", "Type0")
                .Set("BaseFont", font.BaseFontName)
                .Set("Encoding", "Identity-H")
                .Set("DescendantFonts", new PdfArray(new PdfObject[] { cidFontRef }));
            if (toUnicodeRef is not null) type0.Set("ToUnicode", toUnicodeRef);
            font.FontRef = _doc.Add(type0);
        }
    }

    private static PdfStream BuildFontFile2(PdfFontResource font)
    {
        byte[] subset = TrueTypeSubsetter.Subset(font.Reader, font.UsedGlyphs);
        var stream = new PdfStream(subset).UseFlate();
        stream.Dictionary.Set("Length1", subset.Length);
        return stream;
    }

    /// <summary>构造 ToUnicode CMap（bfchar 映射 CID → Unicode，含双字节 CID）。</summary>
    private static string BuildToUnicode(PdfFontResource font)
    {
        var sb = new StringBuilder();
        sb.AppendLine("/CIDInit /ProcSet findresource begin");
        sb.AppendLine("12 dict begin");
        sb.AppendLine("begincmap");
        sb.AppendLine("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def");
        sb.AppendLine("/CMapName /Adobe-Identity-UCS def");
        sb.AppendLine("/CMapType 2 def");
        sb.AppendLine("1 begincodespacerange");
        sb.AppendLine("<0000> <FFFF>");
        sb.AppendLine("endcodespacerange");
        var entries = font.ToUnicodeMap.OrderBy(kv => kv.Key).ToList();
        for (int i = 0; i < entries.Count; i += 100)
        {
            int count = Math.Min(100, entries.Count - i);
            sb.AppendLine($"{count} beginbfchar");
            for (int j = 0; j < count; j++)
            {
                var (gid, cp) = entries[i + j];
                sb.AppendLine($"<{gid:X4}> <{cp:X4}>");
            }
            sb.AppendLine("endbfchar");
        }
        sb.AppendLine("endcmap");
        sb.AppendLine("CMapName currentdict /CMap defineresource pop");
        sb.AppendLine("end");
        sb.AppendLine("end");
        return sb.ToString();
    }

    private static string Sanitize(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            if (c > 0x20 && c < 0x7F) sb.Append(c);
        return sb.Length == 0 ? "NetOfdFont" : sb.ToString().Replace("+", "");
    }
}
