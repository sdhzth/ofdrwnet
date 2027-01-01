using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// PDF 字体资源：一个逻辑字体（源 TTF + 已用 GID 集合）→ 一组 PDF 间接对象。
/// </summary>
public sealed class PdfFontResource
{
    public required string ResourceName { get; init; }
    /// <summary>字体注册 key（"embed:" 前缀表示来自 OFD 内嵌字体字节，CGTransform GID 可直接使用）。</summary>
    public string Key { get; init; } = "";
    public required string BaseFontName { get; init; }
    public required TrueTypeReader Reader { get; init; }
    public HashSet<int> UsedGlyphs { get; } = new();
    /// <summary>
    /// PDF CID → Unicode 码位，用于 ToUnicode CMap（同一 CID 保留首次登记的码位）。
    /// CID 由 <see cref="TrueTypeReader.GetPdfCid"/> 映射：TrueType/name-keyed CFF 时 CID == GID，
    /// CID-keyed CFF 时为 CFF charset 中的 CID。
    /// </summary>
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
            Key = key,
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
        font.ToUnicodeMap.TryAdd(font.Reader.GetPdfCid(gid), codePoint);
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
            bool cff = font.Reader.IsCffUsable;
            byte[] fontProgram;
            string fontFileKey;
            string cidSubtype;
            if (cff)
            {
                // OTTO/CFF：FontFile3 + CFF 数据流（CID-keyed CFF 用 CIDFontType0C；
                // name-keyed CFF 同样以 CIDFontType0C 嵌入、CID == GID，由阅读器直接按 GID 索引）。
                fontProgram = font.Reader.GetCffData();
                fontFileKey = "FontFile3";
                cidSubtype = "CIDFontType0";
            }
            else
            {
                fontProgram = TrueTypeSubsetter.Subset(font.Reader, font.UsedGlyphs);
                fontFileKey = "FontFile2";
                cidSubtype = "CIDFontType2";
            }
            var fontStream = new PdfStream(fontProgram).UseFlate();
            if (cff) fontStream.Dictionary.Set("Subtype", "CIDFontType0C");
            else fontStream.Dictionary.Set("Length1", fontProgram.Length);
            var fontFileRef = _doc.Add(fontStream);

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
                .Set(fontFileKey, fontFileRef);
            var descriptorRef = _doc.Add(descriptor);

            var cidFont = new PdfDictionary()
                .Set("Type", "Font")
                .Set("Subtype", cidSubtype)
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
            // 宽度按 GID 从 hmtx 读取（1/1000 em），CID 由 GetPdfCid 映射（CID-keyed CFF ≠ GID）。
            var widths = new PdfArray();
            var ordered = font.UsedGlyphs
                .Select(g => (cid: font.Reader.GetPdfCid(g), gid: g))
                .OrderBy(x => x.cid)
                .ToList();
            double Advance1000(int g) => font.Reader.GetAdvanceWidth1000(g);
            int i = 0;
            while (i < ordered.Count)
            {
                int start = ordered[i].cid;
                double w0 = Advance1000(ordered[i].gid);
                int j = i + 1;
                while (j < ordered.Count && ordered[j].cid == ordered[j - 1].cid + 1 &&
                       Math.Abs(Advance1000(ordered[j].gid) - w0) < 0.5)
                    j++;
                if (j - i >= 2)
                {
                    widths.Add(new PdfNumber(start));
                    widths.Add(new PdfNumber(ordered[j - 1].cid));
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
            // CIDToGIDMap 仅 TrueType（CIDFontType2）适用；CIDFontType0 不得写出
            if (!cff) cidFont.Set("CIDToGIDMap", "Identity");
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
