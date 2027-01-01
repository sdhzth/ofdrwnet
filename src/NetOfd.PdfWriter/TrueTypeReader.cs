using System.Buffers.Binary;
using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// 精简 TrueType (sfnt) 读取器：仅解析子集化所需的头表。
/// <para>设计目标：零依赖、只读、能处理 TTC 内的单个 face。</para>
/// </summary>
public sealed class TrueTypeReader
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = new(StringComparer.Ordinal);

    /// <summary>读取的字体字节（TTC 时为提取出的单个 sfnt）。</summary>
    public byte[] Data => _data;

    public int NumGlyphs { get; }
    public int IndexToLocFormat { get; }
    public int UnitsPerEm { get; }
    public int Ascender { get; }
    public int Descender { get; }
    public int ItalicAngle { get; private set; }
    public string FamilyName { get; private set; } = "Unknown";
    public string PostScriptName { get; private set; } = "NetOfdFont";

    /// <summary>
    /// 是否具备 glyf/loca 轮廓表（<see cref="TrueTypeSubsetter"/> 只能子集化 TrueType 轮廓）。
    /// </summary>
    public bool IsSubsettable => _tables.ContainsKey("glyf") && _tables.ContainsKey("loca");

    /// <summary>
    /// 是否为 OTTO（CFF 轮廓）字体：PDF 侧以 CIDFontType0 + FontFile3(CIDFontType0C) 嵌入，
    /// 轮廓以三次贝塞尔输出。裸 CFF 数据流（无 sfnt 外壳）不在支持范围（无 cmap 无法映射字符）。
    /// </summary>
    public bool IsCff => _tables.ContainsKey("CFF ") && _tables.ContainsKey("head") && _tables.ContainsKey("maxp");

    private CffInfo? _cffInfo;
    private NetOfd.Font.Managed.CffOutliner? _cffOutliner;
    private bool _cffParsed;

    /// <summary>CFF 嵌入信息（CID-keyed 判定与 GID→CID 映射）；非 CFF 字体返回 null。</summary>
    public CffInfo? CffInfo
    {
        get
        {
            if (!IsCff) return null;
            EnsureCff();
            return _cffInfo;
        }
    }

    /// <summary>CFF 表原始字节（供 FontFile3 嵌入，内含 CID-keyed charset 与 charstrings）。</summary>
    public byte[] GetCffData()
    {
        var (off, len) = GetTable("CFF ");
        var bytes = new byte[len];
        Buffer.BlockCopy(_data, off, bytes, 0, len);
        return bytes;
    }

    /// <summary>PDF 内容流中使用的 CID（TrueType/name-keyed CFF 为 GID；CID-keyed CFF 为 charset CID）。</summary>
    public int GetPdfCid(int gid)
    {
        if (!IsCff) return gid;
        var info = CffInfo;
        if (info is not { IsCidKeyed: true } || info.GidToCid is null) return gid;
        return info.GidToCid.TryGetValue(gid, out int cid) ? cid : gid;
    }

    private void EnsureCff()
    {
        if (_cffParsed) return;
        _cffParsed = true;
        try
        {
            _cffInfo = CffSupport.Parse(GetCffData());
            var sfnt = NetOfd.Font.Managed.SfntFont.Parse(_data);
            var cmap = NetOfd.Font.Managed.CmapTable.Parse(sfnt);
            _cffOutliner = new NetOfd.Font.Managed.CffOutliner(sfnt, cmap);
        }
        catch
        {
            _cffInfo = null;
            _cffOutliner = null;
        }
    }

    /// <summary>CFF 字体是否可解析（CffInfo 与 Type2 解释器均就绪）。</summary>
    public bool IsCffUsable
    {
        get
        {
            if (!IsCff) return false;
            EnsureCff();
            return _cffInfo is not null && _cffOutliner is not null;
        }
    }

    /// <summary>
    /// 读取 CFF 字形轮廓（三次贝塞尔：连续两个 off-curve 为控制点，随后 on-curve 为终点）。
    /// 与 <see cref="GetGlyphContours"/> 返回结构相同，但 off-curve 语义为三次控制点。
    /// </summary>
    public List<List<OutlinePoint>> GetCffGlyphContours(int gid)
    {
        var result = new List<List<OutlinePoint>>();
        if (gid <= 0) return result;
        EnsureCff();
        if (_cffOutliner is null) return result;
        var g = _cffOutliner.GetGlyph((ushort)gid);
        if (g.IsEmpty) return result;
        int start = 0;
        foreach (int end in g.ContourEnds)
        {
            if (end < start || end >= g.Points.Count) continue;
            var contour = new List<OutlinePoint>(end - start + 1);
            for (int i = start; i <= end; i++)
            {
                var pt = g.Points[i];
                contour.Add(new OutlinePoint((int)Math.Round((double)pt.X), (int)Math.Round((double)pt.Y), pt.OnCurve));
            }
            result.Add(contour);
            start = end + 1;
        }
        return result;
    }

    /// <summary>cmap 子表：Unicode → GID（仅取格式 4 与格式 12）。</summary>
    private readonly Dictionary<int, int> _unicodeToGid = new();

    private TrueTypeReader(byte[] data)
    {
        _data = data;
        if (data.Length < 12) throw new InvalidDataException("字体数据太短");
        uint version = ReadU32(0);
        int numTables;
        int tableDir;
        if (version == 0x74746366) // 'ttcf'
        {
            int count = ReadI32(8);
            if (count < 1) throw new InvalidDataException("TTC 无 face");
            uint firstOffset = ReadU32(12);
            tableDir = (int)firstOffset;
            if (ReadU32(tableDir) == 0x74746366) throw new InvalidDataException("不支持嵌套 TTC");
            numTables = ReadU16(tableDir + 4);
        }
        else if (version == 0x00010000 || version == 0x74727565 || version == 0x4F54544F) // TrueType / 'true' (Apple) / 'OTTO' (CFF)
        {
            tableDir = 0;
            numTables = ReadU16(4);
        }
        else throw new InvalidDataException($"不支持的 sfnt 版本 {version:X8}");

        for (int i = 0; i < numTables; i++)
        {
            int p = tableDir + 12 + i * 16;
            if (p + 16 > data.Length) break;
            string tag = Encoding.ASCII.GetString(data, p, 4);
            uint off = ReadU32(p + 8);
            uint len = ReadU32(p + 12);
            if (off + len <= data.Length) _tables[tag] = ((int)off, (int)len);
        }

        // head: indexToLocFormat@50, unitsPerEm@18
        if (!_tables.ContainsKey("head")) throw new InvalidDataException("字体缺少 head 表");
        var head = _tables["head"];
        IndexToLocFormat = ReadI16(head.Offset + 50);
        UnitsPerEm = ReadI16(head.Offset + 18);
        if (UnitsPerEm <= 0) UnitsPerEm = 1000;

        var hhea = _tables["hhea"];
        Ascender = ReadI16(hhea.Offset + 4);
        Descender = ReadI16(hhea.Offset + 6);

        var maxp = _tables["maxp"];
        NumGlyphs = ReadU16(maxp.Offset + 4);

        var post = _tables["post"];
        ItalicAngle = ReadI32Fixed(post.Offset + 4);

        ParseCmap();
        ParseNames();
    }

    /// <summary>从文件加载（支持 TTF/OTF/TTC）。</summary>
    public static TrueTypeReader Load(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "ttcf")
            bytes = ExtractTtcFace(bytes, 0);
        return Parse(bytes);
    }

    /// <summary>从字节加载（OFD 内嵌字体文件）。</summary>
    public static TrueTypeReader Parse(byte[] bytes)
    {
        if (bytes.Length >= 4 && Encoding.ASCII.GetString(bytes, 0, 4) == "ttcf")
            bytes = ExtractTtcFace(bytes, 0);
        return new TrueTypeReader(bytes);
    }

    /// <summary>把 TTC 中第 index 个 face 抽取为独立 sfnt（重建表目录）。</summary>
    public static byte[] ExtractTtcFace(byte[] ttc, int index)
    {
        if (ttc.Length < 12) throw new InvalidDataException("TTC 太短");
        int count = BinaryPrimitives.ReadInt32BigEndian(ttc.AsSpan(8, 4));
        if (index < 0 || index >= count) throw new ArgumentOutOfRangeException(nameof(index));
        uint faceOffset = BinaryPrimitives.ReadUInt32BigEndian(ttc.AsSpan(12 + index * 4, 4));
        int tableDir = (int)faceOffset;
        int numTables = BinaryPrimitives.ReadUInt16BigEndian(ttc.AsSpan(tableDir + 4, 2));

        var pieces = new List<(string tag, int off, int len)>();
        for (int i = 0; i < numTables; i++)
        {
            int p = tableDir + 12 + i * 16;
            string tag = Encoding.ASCII.GetString(ttc, p, 4);
            uint off = BinaryPrimitives.ReadUInt32BigEndian(ttc.AsSpan(p + 8, 4));
            uint len = BinaryPrimitives.ReadUInt32BigEndian(ttc.AsSpan(p + 12, 4));
            if (off + len <= ttc.Length) pieces.Add((tag, (int)off, (int)len));
        }
        int headerSize = 12 + numTables * 16;
        int total = headerSize;
        foreach (var piece in pieces) total = Align4(total + piece.len);
        var result = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(4, 2), (ushort)numTables);
        int searchRange = 1, entrySelector = 0;
        while (searchRange * 2 <= numTables) { searchRange *= 2; entrySelector++; }
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(6, 2), (ushort)(searchRange * 16));
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(8, 2), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10, 2), (ushort)(numTables * 16 - searchRange * 16));
        int cursor = headerSize;
        for (int i = 0; i < pieces.Count; i++)
        {
            var piece = pieces[i];
            int src = tableDir + 12 + i * 16;
            int dst = 12 + i * 16;
            Array.Copy(ttc, src, result, dst, 8); // tag + checkSum
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(dst + 8, 4), (uint)cursor);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(dst + 12, 4), (uint)piece.len);
            Array.Copy(ttc, piece.off, result, cursor, piece.len);
            cursor = Align4(cursor + piece.len);
        }
        return result;
    }

    private void ParseCmap()
    {
        if (!_tables.TryGetValue("cmap", out var cmap)) return;
        int version = ReadU16(cmap.Offset);
        int count = ReadU16(cmap.Offset + 2);
        for (int i = 0; i < count; i++)
        {
            int p = cmap.Offset + 4 + i * 8;
            int platform = ReadU16(p);
            int encoding = ReadU16(p + 2);
            int subOffset = (int)ReadU32(p + 4);
            if (subOffset < 0 || cmap.Offset + subOffset + 4 > _data.Length) continue;
            int format = ReadU16(cmap.Offset + subOffset);
            if (format == 4 && (platform == 3 || platform == 0))
                ParseCmap4(cmap.Offset + subOffset);
            else if (format == 12 && (platform == 3 || platform == 0))
                ParseCmap12(cmap.Offset + subOffset);
        }
    }

    private void ParseCmap4(int p)
    {
        int segCount = ReadU16(p + 6) / 2;
        int endBase = p + 14;
        int startBase = endBase + segCount * 2 + 2;
        int deltaBase = startBase + segCount * 2;
        int rangeBase = deltaBase + segCount * 2;
        for (int i = 0; i < segCount; i++)
        {
            int end = ReadU16(endBase + i * 2);
            int start = ReadU16(startBase + i * 2);
            int delta = ReadI16(deltaBase + i * 2);
            int rangeOffset = ReadU16(rangeBase + i * 2);
            if (start > end) continue;
            for (int c = start; c <= end && c <= 0xFFFF; c++)
            {
                if (rangeOffset == 0)
                {
                    int gid = (c + delta) & 0xFFFF;
                    _unicodeToGid.TryAdd(c, gid);
                }
                else
                {
                    int gp = rangeBase + i * 2 + rangeOffset + (c - start) * 2;
                    if (gp + 2 > _data.Length) continue;
                    int gid = ReadU16(gp);
                    if (gid != 0) gid = (gid + delta) & 0xFFFF;
                    _unicodeToGid.TryAdd(c, gid);
                }
            }
        }
    }

    private void ParseCmap12(int p)
    {
        int groups = ReadI32(p + 12);
        for (int i = 0; i < groups; i++)
        {
            int g = p + 16 + i * 12;
            int start = ReadI32(g);
            int end = ReadI32(g + 4);
            int startGid = ReadI32(g + 8);
            if (end - start > 0x10000) continue; // 防御超大范围
            for (int c = start; c <= end; c++)
                _unicodeToGid.TryAdd(c, startGid + (c - start));
        }
    }

    private void ParseNames()
    {
        if (!_tables.TryGetValue("name", out var name)) return;
        int count = ReadU16(name.Offset + 2);
        int stringBase = name.Offset + ReadU16(name.Offset + 4);
        for (int i = 0; i < count; i++)
        {
            int p = name.Offset + 6 + i * 12;
            int platform = ReadU16(p);
            int nameId = ReadU16(p + 6);
            int len = ReadU16(p + 8);
            int off = ReadU16(p + 10);
            if (stringBase + off + len > _data.Length) continue;
            string value;
            if (platform == 3)
                value = Encoding.BigEndianUnicode.GetString(_data, stringBase + off, len);
            else
                value = Encoding.ASCII.GetString(_data, stringBase + off, len);
            if (nameId == 1 && FamilyName == "Unknown" && !string.IsNullOrWhiteSpace(value)) FamilyName = value;
            if (nameId == 6 && !string.IsNullOrWhiteSpace(value)) PostScriptName = SanitizeName(value);
        }
    }

    private static string SanitizeName(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            if (c > 0x20 && c < 0x7F && c is not ('/' or '#' or '<' or '>' or '(' or ')' or '{' or '}' or '[' or ']' or '%'))
                sb.Append(c);
        return sb.Length == 0 ? "NetOfdFont" : sb.ToString();
    }

    public bool TryGetGlyph(int codePoint, out int gid) => _unicodeToGid.TryGetValue(codePoint, out gid);

    public bool HasTable(string tag) => _tables.ContainsKey(tag);
    public (int Offset, int Length) GetTable(string tag) => _tables.TryGetValue(tag, out var t)
        ? t : throw new KeyNotFoundException($"字体缺少 {tag} 表");

    /// <summary>取字形轮廓在 glyf 表中的 [start, end)。</summary>
    public (int Start, int End) GetGlyfRange(int gid)
    {
        if (gid < 0 || gid >= NumGlyphs) return (0, 0);
        var loca = GetTable("loca");
        int a, b;
        if (IndexToLocFormat == 0)
        {
            a = ReadU16(loca.Offset + gid * 2) * 2;
            b = ReadU16(loca.Offset + (gid + 1) * 2) * 2;
        }
        else
        {
            a = ReadI32(loca.Offset + gid * 4);
            b = ReadI32(loca.Offset + (gid + 1) * 4);
        }
        return (a, b > a ? b : a);
    }

    /// <summary>字形轮廓的一个点（字体单位，原点左下）。onCurve=false 为二次贝塞尔控制点。</summary>
    public readonly record struct OutlinePoint(int X, int Y, bool OnCurve);

    /// <summary>
    /// 读取字形轮廓（简单字形 + 递归展开复合字形）。返回若干闭合 contour；
    /// 空数组表示空格/未定义字形。用于 text-as-path（文字转 PDF 矢量路径）。
    /// </summary>
    public List<List<OutlinePoint>> GetGlyphContours(int gid)
    {
        var result = new List<List<OutlinePoint>>();
        if (gid <= 0 || gid >= NumGlyphs) return result;
        if (!_tables.ContainsKey("glyf")) return result;
        var (start, end) = GetGlyfRange(gid);
        if (end - start < 10) return result;
        var glyf = _tables["glyf"];
        int p = glyf.Offset + start;
        int numberOfContours = ReadI16(p);
        if (numberOfContours >= 0)
        {
            ReadSimpleGlyph(p, numberOfContours, result);
            return result;
        }
        // 复合字形：逐组件读取，应用其平移/缩放/2×2 变换后合并轮廓
        p += 10;
        int guard = 0;
        while (p + 4 <= glyf.Offset + end && guard++ < 64)
        {
            int flags = ReadU16(p);
            int componentGid = ReadU16(p + 2);
            p += 4;
            int arg1, arg2;
            if ((flags & 0x0001) != 0) { arg1 = ReadI16(p); arg2 = ReadI16(p + 2); p += 4; }
            else { arg1 = (sbyte)_data[p]; arg2 = (sbyte)_data[p + 1]; p += 2; }
            double a = 1, b = 0, c = 0, d = 1;
            if ((flags & 0x0008) != 0) { a = d = ReadI16(p) / 16384.0; p += 2; }
            else if ((flags & 0x0040) != 0) { a = ReadI16(p) / 16384.0; d = ReadI16(p + 2) / 16384.0; p += 4; }
            else if ((flags & 0x0080) != 0)
            { a = ReadI16(p) / 16384.0; b = ReadI16(p + 2) / 16384.0; c = ReadI16(p + 4) / 16384.0; d = ReadI16(p + 6) / 16384.0; p += 8; }

            double dx = arg1, dy = arg2;
            if ((flags & 0x0002) == 0)
            {
                // ARGS_ARE_XY_VALUES 未设置：args 为顶点编号对，按组件/父轮廓点计算偏移
                var parent = result.Count > 0 ? result[^1] : new List<OutlinePoint>();
                var child = GetGlyphContours(componentGid);
                if (child.Count > 0 && child[0].Count > arg2 && parent.Count > arg1)
                {
                    dx = parent[arg1].X - child[0][arg2].X;
                    dy = parent[arg1].Y - child[0][arg2].Y;
                }
            }
            foreach (var contour in GetGlyphContours(componentGid))
            {
                var transformed = new List<OutlinePoint>(contour.Count);
                foreach (var pt in contour)
                    transformed.Add(new OutlinePoint(
                        (int)Math.Round(a * pt.X + c * pt.Y + dx),
                        (int)Math.Round(b * pt.X + d * pt.Y + dy), pt.OnCurve));
                result.Add(transformed);
            }
            if ((flags & 0x0020) == 0) break; // MORE_COMPONENTS
        }
        return result;
    }

    private void ReadSimpleGlyph(int glyphStart, int numberOfContours, List<List<OutlinePoint>> result)
    {
        int p = glyphStart + 10;
        var ends = new int[numberOfContours];
        for (int i = 0; i < numberOfContours; i++) { ends[i] = ReadU16(p); p += 2; }
        int totalPoints = numberOfContours > 0 ? ends[^1] + 1 : 0;
        int instructionLength = ReadU16(p); p += 2 + instructionLength;
        var xs = new int[totalPoints];
        var ys = new int[totalPoints];
        var flags = new byte[totalPoints];
        for (int i = 0; i < totalPoints;)
        {
            byte f = _data[p++];
            flags[i++] = f;
            if ((f & 0x08) != 0) { int r = _data[p++]; while (r-- > 0 && i < totalPoints) flags[i++] = f; }
        }
        int x = 0;
        for (int i = 0; i < totalPoints; i++)
        {
            int delta = (flags[i] & 0x02) != 0
                ? ((flags[i] & 0x10) != 0 ? _data[p++] : -(int)_data[p++])
                : (flags[i] & 0x10) != 0 ? 0 : ReadI16(ref p);
            x += delta;
            xs[i] = x;
        }
        int y = 0;
        for (int i = 0; i < totalPoints; i++)
        {
            int delta = (flags[i] & 0x04) != 0
                ? ((flags[i] & 0x20) != 0 ? _data[p++] : -(int)_data[p++])
                : (flags[i] & 0x20) != 0 ? 0 : ReadI16(ref p);
            y += delta;
            ys[i] = y;
        }
        int from = 0;
        foreach (int end in ends)
        {
            var contour = new List<OutlinePoint>(end - from + 1);
            for (int i = from; i <= end; i++)
                contour.Add(new OutlinePoint(xs[i], ys[i], (flags[i] & 0x01) != 0));
            result.Add(contour);
            from = end + 1;
        }
    }

    private int ReadI16(ref int p) { int v = ReadI16(p); p += 2; return v; }

    /// <summary>取字形的 advance width（原始 hmtx 字体单位，需除以 UnitsPerEm 换算）。</summary>
    public int GetAdvanceWidth(int gid)
    {
        var hhea = GetTable("hhea");
        int numberOfMetrics = ReadU16(hhea.Offset + 34);
        var hmtx = GetTable("hmtx");
        if (gid < numberOfMetrics) return ReadU16(hmtx.Offset + gid * 4);
        if (numberOfMetrics > 0) return ReadU16(hmtx.Offset + (numberOfMetrics - 1) * 4);
        return UnitsPerEm / 2;
    }

    /// <summary>
    /// 取字形的 advance width（1/1000 em 口径，PDF /W 与 TJ 字距均用此单位）。
    /// <para>hmtx 存的是原始字体单位（宋体 upem=256、多数现代字体 2048），
    /// 直接写入 PDF 会让字宽差 4~2 倍——提取器按 /W 计算字符边界全部错位。</para>
    /// </summary>
    public double GetAdvanceWidth1000(int gid) => GetAdvanceWidth(gid) * 1000.0 / UnitsPerEm;

    /// <summary>取字形的左偏侧 (lsb)。</summary>
    public int GetLeftSideBearing(int gid)
    {
        var hhea = GetTable("hhea");
        int numberOfMetrics = ReadU16(hhea.Offset + 34);
        var hmtx = GetTable("hmtx");
        if (numberOfMetrics > 0 && gid >= numberOfMetrics)
            return ReadI16(hmtx.Offset + numberOfMetrics * 4 + (gid - numberOfMetrics) * 2);
        return ReadI16(hmtx.Offset + gid * 4 + 2);
    }

    /// <summary>计算字体围框（head.xMin/yMin/xMax/yMax，单位 1/1000 em）。</summary>
    public (int xMin, int yMin, int xMax, int yMax) GetFontBBox()
    {
        var head = GetTable("head");
        return (ReadI16(head.Offset + 36), ReadI16(head.Offset + 38),
                ReadI16(head.Offset + 40), ReadI16(head.Offset + 42));
    }

    /// <summary>字体是否含 cmap 表（用于判断能否按字符取字形）。</summary>
    public bool HasUnicodeCmap => _unicodeToGid.Count > 0;

    private int ReadU16(int p) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(p, 2));
    private int ReadI16(int p) => BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(p, 2));
    private uint ReadU32(int p) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(p, 4));
    private int ReadI32(int p) => BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(p, 4));
    private int ReadI32Fixed(int p) => ReadI32(p) >> 16;

    private static int Align4(int v) => (v + 3) & ~3;
}
