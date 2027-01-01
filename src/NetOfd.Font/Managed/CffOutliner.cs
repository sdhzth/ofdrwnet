using System.Buffers.Binary;

namespace NetOfd.Font.Managed;

/// <summary>
/// CFF/OTF Type2 CharString 轮廓解析器（纯托管，不依赖 SkiaSharp / FontBox）。
/// 支持 CFF v1.0 的 Name/Top/CharStrings INDEX、charset、FDArray/FDSelect（CIDFont）
/// 以及标准 Type2 轮廓指令：rmoveto/hmoveto/vmoveto/hlineto/vlineto/hvcurveto/
/// vhcurveto/rrcurveto/rrcurveto/closepath/endchar/seac/hintmask/cntrmask。
/// hint 指令被忽略（OFD 按 outline 渲染即可）。不做 subr 递归深度保护之外的 hinting。
/// </summary>
public sealed class CffOutliner : IGlyphSource
{
    private readonly SfntFont _font;
    private readonly CmapTable _cmap;
    private readonly byte[] _d;
    private readonly int _base;
    private readonly List<byte[]> _strings = new();
    private readonly int _numGlyphs;
    private readonly ushort[] _advances;
    private int _nominalWidthX, _defaultWidthX;

    // CharStrings
    private readonly List<byte[]> _charStrings = new();
    // GID -> CID -> FD index
    private readonly Dictionary<ushort, ushort> _cidByGid = new();
    private readonly List<byte[]> _fdArray = new();
    private readonly Dictionary<ushort, int> _fdSelectByGid = new();
    // 本地/全局子例程
    private readonly List<byte[]> _globalSubrs = new();
    private readonly List<List<byte[]>> _localSubrs = new();
    private readonly Cff2Table? _cff2;
    private readonly bool _isCff2;
    private readonly IReadOnlyDictionary<string, double>? _axisValues;

    public CffOutliner(SfntFont font, CmapTable? cmap = null, IReadOnlyDictionary<string, double>? axisValues = null)
    {
        _font = font;
        _cmap = cmap ?? CmapTable.Parse(font);
        _axisValues = axisValues;
        _cff2 = font.Has("CFF2") ? Cff2Table.Parse(font, axisValues) : null;
        _isCff2 = font.Has("CFF2") && _cff2 is not null;
        var t = font.Table(_isCff2 ? "CFF2" : "CFF ");
        if (t.Data is null) throw new InvalidDataException("字体不含 CFF 表");
        _d = t.Data;
        _base = t.Offset;
        _numGlyphs = font.NumGlyphs;
        _advances = ReadAdvances(font);
        if (_isCff2) ParseCff2(); else Parse();
    }

    /// <summary>CFF2：header 5B（major/minor/hdrSize/topDictLength），Top DICT 紧跟 header（非 INDEX）。</summary>
    private void ParseCff2()
    {
        int b = _base;
        int hdrSize = _d[b + 2];
        if (hdrSize < 5) throw new InvalidDataException("非法 CFF2 header");
        int topLen = SfntFont.U16(_d, b + 3);
        int topOff = b + 5;
        if (topOff + topLen > _d.Length) throw new InvalidDataException("CFF2 Top DICT 越界");
        var top = Cff2ReadDict(_d, topOff, topOff + topLen);
        _nominalWidthX = Cff2DictInt(top, 20, 0);
        _defaultWidthX = Cff2DictInt(top, 21, 0);

        int gsubrOff = Cff2DictInt(top, 22, 0);
        if (gsubrOff > 0) _globalSubrs.AddRange(ReadIndexAt(_base + gsubrOff));

        int charStringsOff = Cff2DictInt(top, 17, 0);
        if (charStringsOff <= 0) throw new InvalidDataException("CFF2 CharStrings 缺失");
        _charStrings.AddRange(ReadIndexAt(_base + charStringsOff));
        // CFF2 无 charset：GID == CID。
        for (int k = 0; k < _charStrings.Count; k++) _cidByGid[(ushort)k] = (ushort)k;

        int fdArrayOff = Cff2DictInt(top, 1200 + 36, 0);
        int fdSelectOff = Cff2DictInt(top, 1200 + 37, 0);
        if (fdArrayOff > 0)
        {
            int fp = _base + fdArrayOff;
            var fds = ReadIndex(ref fp);
            foreach (var fd in fds)
            {
                var fdDict = Cff2ReadDict(fd, 0, fd.Length);
                int privLen = 0, privOff = 0;
                if (fdDict.TryGetValue(18, out var privArgs) && privArgs.Count >= 2)
                { privLen = (int)privArgs[0]; privOff = (int)privArgs[1]; }
                var priv = privLen > 0 ? Cff2ReadDict(_d, _base + privOff, _base + privOff + privLen) : new Dictionary<int, List<double>>();
                int subrOff = Cff2DictInt(priv, 51, 0);
                _localSubrs.Add(subrOff > 0 ? ReadIndexAt(_base + privOff + subrOff) : new List<byte[]>());
            }
        }
        if (fdSelectOff > 0) ReadFdSelect(fdSelectOff);
        else for (int i = 0; i < _numGlyphs; i++) _fdSelectByGid[(ushort)i] = 0;
    }

    private static Dictionary<int, List<double>> Cff2ReadDict(byte[] data, int start, int end)
    {
        var r = new Dictionary<int, List<double>>();
        var stack = new List<double>();
        int i = start;
        while (i < end)
        {
            byte b = data[i++];
            if (b == 28) { if (i + 2 <= end) { stack.Add(SfntFont.I16(data, i)); i += 2; } }
            else if (b == 29) { if (i + 4 <= end) { stack.Add(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i))); i += 4; } }
            else if (b == 30) stack.Add(ReadReal(data, ref i));
            else if (b <= 21 || b == 24) // op 24 = VarStore（CFF2 扩展，单字节）
            {
                if (b == 12 && i < end) { var tmp = new List<double>(stack); r[1200 + data[i++]] = tmp; stack.Clear(); }
                else { var tmp = new List<double>(stack); r[b] = tmp; stack.Clear(); }
            }
            else if (b < 247) stack.Add(b - 139);
            else if (b < 251) { if (i < end) stack.Add((b - 247) * 256 + data[i++] + 108); }
            else if (b < 255) { if (i < end) stack.Add(-(b - 251) * 256 - data[i++] - 108); }
        }
        return r;
    }
    private static int Cff2DictInt(Dictionary<int, List<double>> dict, int op, int def)
        => dict.TryGetValue(op, out var l) && l.Count > 0 ? (int)l[0] : def;

    private static ushort[] ReadAdvances(SfntFont font)
    {
        var r = new ushort[font.NumGlyphs];
        if (!font.Has("hmtx")) return r;
        var (d, off, _) = font.Table("hmtx");
        int nh = font.Has("hhea") ? SfntFont.U16(d, font.Table("hhea").Offset + 34) : font.NumGlyphs;
        if (nh <= 0) nh = font.NumGlyphs;
        for (int i = 0; i < font.NumGlyphs; i++)
        {
            int p = off + (i < nh ? i * 4 : (nh - 1) * 4);
            if (p + 2 <= d.Length) r[i] = SfntFont.U16(d, p);
        }
        return r;
    }

    private void Parse()
    {
        int p = _base + 2; // major, minor
        int hdrSize = _d[p++];
        int offSize = _d[p++];
        if (hdrSize < 4 || offSize < 1 || offSize > 4) throw new InvalidDataException("非法 CFF header");
        p = _base + hdrSize;

        var names = ReadIndex(ref p); // Name INDEX：仅用于跳过，不属于 String INDEX

        var tops = ReadIndex(ref p);
        if (tops.Count == 0) throw new InvalidDataException("CFF Top DICT 缺失");
        var top = ReadDict(tops[0]);
        _nominalWidthX = DictInt(top, 20, 0);
        _defaultWidthX = DictInt(top, 21, 0);

        // CFF 规范：Name INDEX → Top DICT INDEX → String INDEX → Global Subr INDEX。
        // 此前漏读 String INDEX，导致后续按 Top 22 偏移找 Global Subrs 时定位错乱；
        // 思源 OTF 的 Top DICT 无 op22，但 Global Subr INDEX 位于默认位置（1053 个），
        // 西文字形 charstring 中的 callsubr(op10) 因此取不到 subr、轮廓点全丢。
        foreach (var s in ReadIndex(ref p)) _strings.Add(s);
        int gsubrOff = DictInt(top, 22, 0);
        if (gsubrOff > 0)
            _globalSubrs.AddRange(ReadIndexAt(_base + gsubrOff));
        else
            _globalSubrs.AddRange(ReadIndex(ref p)); // 默认位置

        int charStringsOff = DictInt(top, 17, 0);
        if (charStringsOff <= 0) throw new InvalidDataException("CFF CharStrings 缺失");
        _charStrings.AddRange(ReadIndexAt(_base + charStringsOff));

        // charset：0=ISOAdobe,1=Expert,2=ExpertSubset，否则偏移
        int charsetOff = DictInt(top, 15, 0);
        ReadCharset(charsetOff, _charStrings.Count);

        // CIDFont：ROS(12) / CIDCount(37) / FDArray(36) / FDSelect(38)
        bool isCid = top.ContainsKey(1200 + 30) && top[1200 + 30].Count >= 3;
        if (isCid)
        {
            // CID-keyed CFF 的 FDArray/FDSelect 为 12 前缀扩展操作符（12 36 / 12 37）。
            int fdArrayOff = DictInt(top, 1200 + 36, 0);
            int fdSelectOff = DictInt(top, 1200 + 37, 0);
            var fds = ReadIndexAt(_base + fdArrayOff);
            foreach (var fd in fds)
            {
                var fdDict = ReadDict(fd);
                // FD DICT 的 Private 为 [size, offset] 两个操作数（op 18）。
                int privLen = 0, privOff = 0;
                if (fdDict.TryGetValue(18, out var privArgs) && privArgs.Count >= 2)
                {
                    privLen = (int)privArgs[0];
                    privOff = (int)privArgs[1];
                }
                var priv = privLen > 0 ? ReadDict(Slice(_d, _base + privOff, privLen)) : new Dictionary<int, List<double>>();
                // CFF Private DICT：Local Subrs = op19（Top DICT 的 Global Subrs 才是 op22）
                int subrOff = DictInt(priv, 19, 0);
                _localSubrs.Add(subrOff > 0 ? ReadIndexAt(_base + privOff + subrOff) : new List<byte[]>());
            }
            ReadFdSelect(fdSelectOff);
        }
        else
        {
            int privateLen = 0, privateOff = 0;
            if (top.TryGetValue(18, out var topPriv) && topPriv.Count >= 2)
            {
                privateLen = (int)topPriv[0];
                privateOff = (int)topPriv[1];
            }
            int subrOff = privateLen > 0 ? DictInt(ReadDict(Slice(_d, _base + privateOff, privateLen)), 19, 0) : 0; // Private Subrs=op19
            _localSubrs.Add(subrOff > 0 ? ReadIndexAt(_base + privateOff + subrOff) : new List<byte[]>());
        }
    }

    private void ReadCharset(int off, int nGlyphs)
    {
        if (off == 0) { for (int k = 0; k < nGlyphs; k++) _cidByGid[(ushort)k] = (ushort)k; return; }
        if (off == 1 || off == 2) { for (int k = 0; k < nGlyphs; k++) _cidByGid[(ushort)k] = (ushort)k; return; }
        int p = _base + off;
        int fmt = _d[p++];
        int i = 1; // gid 0 不在 charset 中
        while (i < nGlyphs)
        {
            if (fmt == 0)
            {
                ushort sid = SfntFont.U16(_d, p); p += 2;
                _cidByGid[(ushort)i++] = sid;
            }
            else if (fmt == 1 || fmt == 2)
            {
                ushort first = SfntFont.U16(_d, p); p += 2;
                int nLeft = fmt == 1 ? _d[p++] : SfntFont.U16(_d, p); if (fmt == 2) p += 2;
                for (int k = 0; k <= nLeft && i < nGlyphs; k++) _cidByGid[(ushort)i++] = (ushort)(first + k);
            }
            else throw new InvalidDataException($"不支持的 CFF charset format {fmt}");
        }
    }

    private void ReadFdSelect(int off)
    {
        if (off <= 0) { for (int i = 0; i < _numGlyphs; i++) _fdSelectByGid[(ushort)i] = 0; return; }
        int p = _base + off;
        int fmt = _d[p++];
        if (fmt == 0)
        {
            for (int gid = 0; gid < _numGlyphs; gid++) _fdSelectByGid[(ushort)gid] = _d[p++];
            return;
        }
        if (fmt == 3)
        {
            // 格式 3：format(1) + nRanges(2) + ranges{ first(2), fd(1) } + sentinel(2)。
            if (p + 2 > _d.Length) return;
            int ranges = SfntFont.U16(_d, p); p += 2;
            int start = p;
            for (int r = 0; r < ranges && p + 3 <= _d.Length; r++)
            {
                ushort first = SfntFont.U16(_d, p);
                byte fd = _d[p + 2];
                p += 3;
                int last = p + 3 <= _d.Length ? SfntFont.U16(_d, p) : _numGlyphs;
                if (first >= _numGlyphs) break;
                for (int gid = first; gid < last && gid < _numGlyphs; gid++)
                    _fdSelectByGid[(ushort)gid] = fd;
            }
            // 首段之前未覆盖的 gid 归到 FD 0
            for (int gid = 0; gid < _numGlyphs; gid++)
                if (!_fdSelectByGid.ContainsKey((ushort)gid)) _fdSelectByGid[(ushort)gid] = 0;
            return;
        }
        throw new InvalidDataException($"不支持的 FDSelect format {fmt}");
    }

    /// <summary>取字形轮廓（字体设计单位，y 向上）。</summary>
    public ManagedGlyph GetGlyph(ushort gid)
    {
        if (gid >= _charStrings.Count) return new ManagedGlyph(Array.Empty<GlyphPoint>(), Array.Empty<int>(), 0);
        var cs = _charStrings[gid];
        // PDF 子集字体原位抹除留下的全 0x00/0x01 占位程序须规范化为 endchar，
        // 否则 0x00 会持续压栈、0x01(hstem) 会推高 hintCount 并干扰 hintmask 宽度。
        if (IsScrubbedCharstring(cs)) cs = EndCharProgram;
        int fdIndex = _fdSelectByGid.TryGetValue(gid, out var f) ? f : 0;
        var locals = _localSubrs.Count > fdIndex ? _localSubrs[fdIndex] : (_localSubrs.Count > 0 ? _localSubrs[0] : new List<byte[]>());
        var ctx = new Type2Context(this, locals, _globalSubrs, _isCff2 ? _cff2 : null,
            fdIndex < _cff2?.FdVsIndices.Count ? _cff2!.FdVsIndices[fdIndex] : 0);
        ctx.Execute(cs, 0);
        return new ManagedGlyph(ctx.Points, ctx.ContourEnds, _advances[gid]);
    }

    private static readonly byte[] EndCharProgram = { 14 };

    /// <summary>判断是否为原位抹除留下的全 0x00 / 0x01 占位字形程序。</summary>
    private static bool IsScrubbedCharstring(byte[] cs)
    {
        if (cs.Length == 0) return false;
        byte fill = cs[0];
        if (fill != 0x00 && fill != 0x01) return false;
        for (int i = 1; i < cs.Length; i++)
            if (cs[i] != fill) return false;
        return true;
    }

    // ---- CFF 基础结构 ----

    private static byte[] Slice(byte[] d, int off, int len)
    {
        if (off < 0 || len < 0 || off + len > d.Length) return Array.Empty<byte>();
        var r = new byte[len];
        Buffer.BlockCopy(d, off, r, 0, len);
        return r;
    }

    private List<byte[]> ReadIndex(ref int p)
    {
        int count = SfntFont.U16(_d, p); p += 2;
        if (count == 0) return new List<byte[]>();
        int os = _d[p++];
        var offsets = new int[count + 1];
        for (int i = 0; i <= count; i++)
        {
            uint v = 0;
            for (int k = 0; k < os; k++) v = (v << 8) | _d[p++];
            offsets[i] = (int)v;
        }
        // CFF INDEX 偏移为 1-based（相对 offset 数组结束位置）。
        int start = p + offsets[0] - 1;
        var r = new List<byte[]>(count);
        for (int i = 0; i < count; i++)
            r.Add(Slice(_d, start + offsets[i] - 1, offsets[i + 1] - offsets[i]));
        p = start + offsets[count] - 1;
        return r;
    }

    private List<byte[]> ReadIndexAt(int absOff)
    {
        if (absOff <= 0 || absOff >= _d.Length) return new List<byte[]>();
        int p = absOff;
        return ReadIndex(ref p);
    }

    private static Dictionary<int, List<double>> ReadDict(byte[] data)
    {
        var r = new Dictionary<int, List<double>>();
        var stack = new List<double>();
        int i = 0;
        while (i < data.Length)
        {
            byte b = data[i++];
            if (b == 28)
            {
                if (i + 2 <= data.Length) { stack.Add(SfntFont.I16(data, i)); i += 2; }
            }
            else if (b == 29)
            {
                if (i + 4 <= data.Length) { stack.Add(BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i))); i += 4; }
            }
            else if (b == 30) stack.Add(ReadReal(data, ref i));
            else if (b < 22)
            {
                if (b == 12 && i < data.Length) { Add(r, 1200 + data[i++], stack); }
                else Add(r, b, stack);
            }
            else if (b < 247) stack.Add(b - 139);                       // 32..246: -107..107
            else if (b < 251) { if (i < data.Length) stack.Add((b - 247) * 256 + data[i++] + 108); }
            else if (b < 255) { if (i < data.Length) stack.Add(-(b - 251) * 256 - data[i++] - 108); }
            // 255: reserved
        }
        return r;
    }

    private static void Add(Dictionary<int, List<double>> r, int op, List<double> stack)
    {
        if (stack.Count > 0) { r[op] = new List<double>(stack); stack.Clear(); }
    }

    private static double ReadReal(byte[] d, ref int i)
    {
        var sb = new System.Text.StringBuilder();
        while (i < d.Length)
        {
            byte b = d[i++];
            foreach (int n in new[] { b >> 4, b & 15 })
            {
                if (n == 15) { _ = sb.ToString(); return ParseReal(sb.ToString()); }
                if (n == 10) sb.Append('.');
                else if (n == 11) sb.Append('E');
                else if (n == 12) sb.Append("E-");
                else if (n < 10) sb.Append((char)('0' + n));
                // 13/14 reserved：忽略
            }
        }
        return ParseReal(sb.ToString());
    }
    private static double ParseReal(string s)
        => double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static int DictInt(Dictionary<int, List<double>> dict, int op, int def)
        => dict.TryGetValue(op, out var l) && l.Count > 0 ? (int)l[0] : def;

    // ---- Type2 CharString 解释器 ----
    private sealed class Type2Context
    {
        private readonly CffOutliner _f;
        private readonly List<byte[]> _locals;
        private readonly List<byte[]> _globals;
        private readonly List<double> _stack = new();
        private readonly List<GlyphPoint> _pts = new();
        private readonly List<int> _ends = new();
        private double _x, _y, _x0, _y0;
        private int _openContourStart = -1;
        private readonly List<(double X, double Y)> _nodes = new(); // 曲线中间点（作为 off-curve 点）
        private readonly Cff2Table? _cff2;
        private int _vsindex;
        private int _hintCount;      // 累计 stem 对数（CFF 规范：hintmask 字节数 = ceil(hintCount/8)）
        private int _hintMaskBytes;   // 首个 hintmask 计算后缓存，后续 mask 固定同宽
        private bool _gotWidth;      // Type2：首条含 width 的操作符已剥离 width（fontTools popallWidth 等价）

        public IReadOnlyList<GlyphPoint> Points => _pts;
        public IReadOnlyList<int> ContourEnds => _ends;

        public Type2Context(CffOutliner f, List<byte[]> locals, List<byte[]> globals, Cff2Table? cff2 = null, int vsindex = 0)
        { _f = f; _locals = locals; _globals = globals; _cff2 = cff2; _vsindex = vsindex; }

        /// <summary>CFF2 blend(op16)：栈为 ... n numBlends args(n*numBlends)，逐组加 VarStore delta。</summary>
        private void Blend()
        {
            if (_cff2 is null) return;
            int numBlends = (int)Pop();
            int n = (int)Pop();
            if (numBlends <= 0 || n <= 0 || _stack.Count < n * numBlends) return;
            var blended = new double[_stack.Count];
            var args = new double[n];
            for (int k = 0; k < blended.Length; k++) blended[k] = _stack[k];
            for (int g = 0; g < numBlends; g++)
            {
                for (int j = 0; j < n; j++) args[j] = blended[g * n + j];
                var result = _cff2.Blend(_vsindex, args);
                for (int j = 0; j < n; j++) blended[g * n + j] = result[j];
            }
            _stack.Clear();
            foreach (var v in blended) _stack.Add(v);
        }

        /// <summary>
        /// Type2 width 处理（等价 fontTools popallWidth）：charstring 开头若出现的第一个
        /// 宽度相关操作符（hstem/vstem/…/hintmask/rmoveto/hmoveto/vmoveto/endchar）的操作数
        /// 奇偶性与期望不符，则栈底第一个数即 width，须剥离，否则它会污染后续所有 op 的操作数
        /// （hlineto/vvcurveto/hvcurveto 等按整栈取参的指令会整体错位 → 轮廓畸变）。
        /// evenOdd: 该操作符「无 width 时」操作数个数应为偶数则传 0，奇数传 1。
        /// </summary>
        private void StripWidth(int evenOdd)
        {
            if (_gotWidth) return;
            if (((_stack.Count & 1) != evenOdd) && _stack.Count > 0)
                _stack.RemoveAt(0);
            _gotWidth = true;
        }

        public void Execute(byte[] cs, int depth)
        {
            if (depth > 8) return;
            int i = 0;
            while (i < cs.Length)
            {
                byte b = cs[i++];
                if (b <= 31)
                {
                    switch (b)
                    {
                        case 28: // 16-bit 有符号整数（CFF Type2 数字编码，非运算符）
                            if (i + 2 <= cs.Length) { _stack.Add(SfntFont.I16(cs, i)); i += 2; }
                            break;
                        case 1: // hstem
                        case 3: // vstem
                        case 18: // hstemhm
                        case 23: // vstemhm
                            StripWidth(0);
                            _hintCount += _stack.Count / 2;
                            _stack.Clear(); break;
                        case 4: // vmoveto：单个 dy
                            CloseOpen();
                            StripWidth(1);
                            _y += Pop(); AddPoint(_x, _y, true); _x0 = _x; _y0 = _y; break;
                        case 5: // rlineto：dx dy 成对，必须按压栈顺序取
                            {
                                var a = PopInOrder(_stack.Count - _stack.Count % 2);
                                for (int k = 0; k < a.Length; k += 2)
                                { _x += a[k]; _y += a[k + 1]; AddPoint(_x, _y, true); }
                                break;
                            }
                        case 6: // hlineto：dx dy 交替（首段水平）
                            {
                                var a = PopInOrder(_stack.Count);
                                bool horiz = true;
                                for (int k = 0; k < a.Length; k++)
                                {
                                    if (horiz) _x += a[k]; else _y += a[k];
                                    horiz = !horiz; AddPoint(_x, _y, true);
                                }
                                break;
                            }
                        case 7: // vlineto：dy dx 交替（首段垂直）
                            {
                                var a = PopInOrder(_stack.Count);
                                bool vert = true;
                                for (int k = 0; k < a.Length; k++)
                                {
                                    if (vert) _y += a[k]; else _x += a[k];
                                    vert = !vert; AddPoint(_x, _y, true);
                                }
                                break;
                            }
                        case 8: // rrcurveto：dx1 dy1 dx2 dy2 dx3 dy3 六元组，按原始顺序取
                            {
                                var a = PopInOrder(_stack.Count - _stack.Count % 6);
                                for (int k = 0; k + 5 < a.Length; k += 6)
                                    Curve(a[k], a[k + 1], a[k + 2], a[k + 3], a[k + 4], a[k + 5]);
                                break;
                            }
                        case 10: // callsubr（CFF 规范要求加 subr bias）
                            {
                                // CFF 规范：只弹出 subr 索引，其余操作数原样传给子例程。
                                // 此前无条件 RemoveAt(0) 误删真实操作数，导致 FD9（大量中文）轮廓丢失。
                                // bias 必须按「当前 FD 的 local subr 个数」计算，不是 FD 数量。
                                // 此前错用 _locals.Count(=15) 得 107，导致 FD9(10044 subrs, bias=1131)
                                // 的中文 callsubr 索引全部错位 → 轮廓丢失。
                                int idx = (int)Pop() + SubrBias(_locals.Count);
                                if (idx >= 0 && idx < _locals.Count && _locals[idx] is { } sub) Execute(sub, depth + 1);
                                break;
                            }
                        case 11: // return
                            return;
                        case 14: // endchar / seac：操作数顺序 adx ady bchar achar
                            StripWidth(0);
                            if (_stack.Count >= 4)
                            {
                                var a = PopInOrder(4);
                                double adx = a[0], ady = a[1];
                                int achar = (int)a[3]; /* a[2] = bchar，忽略 */
                                ushort gid = _f._cmap.GlyphIndex((uint)achar);
                                var comp = _f.GetGlyph(gid);
                                foreach (var pt in comp.Points)
                                    AddPoint(pt.X + adx, pt.Y + ady, pt.OnCurve);
                                foreach (var e in comp.ContourEnds) _ends.Add(e + _pts.Count - comp.Points.Count);
                            }
                            CloseOpen(); return;
                        case 21: // rmoveto：dx dy
                            CloseOpen();
                            StripWidth(0);
                            {
                                var a = PopInOrder(2);
                                if (a.Length == 2) { _x += a[0]; _y += a[1]; }
                            }
                            AddPoint(_x, _y, true); _x0 = _x; _y0 = _y; break;
                        case 22: // hmoveto：dx
                            CloseOpen();
                            StripWidth(1);
                            _x += Pop(); AddPoint(_x, _y, true); _x0 = _x; _y0 = _y; break;
                        case 24: // rcurveline：{dxa dya dxb dyb dxc dyc}+ dxd dyd（末尾两个是直线）
                            {
                                var a = PopInOrder(_stack.Count);
                                int n = a.Length;
                                int curveLen = n - 2;
                                if (curveLen > 0 && curveLen % 6 == 0)
                                    for (int k = 0; k < curveLen; k += 6)
                                        Curve(a[k], a[k + 1], a[k + 2], a[k + 3], a[k + 4], a[k + 5]);
                                if (n >= 2)
                                { _x += a[n - 2]; _y += a[n - 1]; AddPoint(_x, _y, true); }
                                break;
                            }
                        case 25: // rlinecurve：{dxa dya}+ dxb dyb dxc dyc dxd dyd（末尾六个是曲线）
                            {
                                var a = PopInOrder(_stack.Count);
                                int n = a.Length;
                                int curveIdx = n - 6;
                                if (curveIdx < 0) break;
                                for (int k = 0; k + 1 < curveIdx; k += 2)
                                { _x += a[k]; _y += a[k + 1]; AddPoint(_x, _y, true); }
                                Curve(a[curveIdx], a[curveIdx + 1], a[curveIdx + 2],
                                      a[curveIdx + 3], a[curveIdx + 4], a[curveIdx + 5]);
                                break;
                            }
                        case 26: // vvcurveto：首参奇数时为 dx1；每组 dy1 dx2 dy2 dy3
                            {
                                var a = PopInOrder(_stack.Count);
                                int p = 0;
                                if (a.Length % 2 == 1) { _x += a[0]; p = 1; }
                                for (; p + 3 < a.Length; p += 4)
                                {
                                    // fontTools: rCurveTo((dx1,dy1),(dx2,dy2),(0,dy3))
                                    // 末段水平位移隐含为 0，dy3 来自第 4 个参数。
                                    double dy1 = a[p], dx2 = a[p + 1], dy2 = a[p + 2], dy3 = a[p + 3];
                                    Curve(0, dy1, dx2, dy2, 0, dy3);
                                }
                                break;
                            }
                        case 27: // hhcurveto：首参奇数时为 dy1；每组 dx1 dx2 dy2 dx3
                            {
                                var a = PopInOrder(_stack.Count);
                                int p = 0;
                                if (a.Length % 2 == 1) { _y += a[0]; p = 1; }
                                for (; p + 3 < a.Length; p += 4)
                                {
                                    // fontTools: rCurveTo((dx1,dy1),(dx2,dy2),(dx3,0))
                                    // 末段垂直位移隐含为 0，dx3 来自第 4 个参数。
                                    double dx1 = a[p], dx2 = a[p + 1], dy2 = a[p + 2], dx3 = a[p + 3];
                                    Curve(dx1, 0, dx2, dy2, dx3, 0);
                                }
                                break;
                            }
                        case 30: // vhcurveto: 首段垂直，交替
                        case 31: // hvcurveto: 首段水平，交替
                            AlternateCurve(startsVertical: b == 30);
                            break;
                        case 19: // hintmask
                        case 20: // cntrmask
                            {
                                StripWidth(0);
                                if (_hintMaskBytes == 0)
                                {
                                    // fontTools 交叉验证：mask 宽度 = ceil((stem 对数 + mask 前栈上剩余操作数对数)/8)。
                                    // 例：'额' 8 对 stem + 7 对剩余 = 15 → 2 字节（按 8/8=1 会少读 1 字节导致丢字）。
                                    int pairs = _hintCount + _stack.Count / 2;
                                    _hintMaskBytes = (pairs + 7) / 8;
                                    _stack.Clear();
                                }
                                else if (_stack.Count > 0) _stack.Clear();
                                i += _hintMaskBytes; break;
                            }
                        case 12: // 两字节扩展操作符：flex 系列（hflex/flex/hflex1/flex1）与已废弃 dotsection
                            if (i < cs.Length)
                            {
                                byte b2 = cs[i++];
                                switch (b2)
                                {
                                    case 34: Hflex(); break;
                                    case 35: Flex(); break;
                                    case 36: Hflex1(); break;
                                    case 37: Flex1(); break;
                                    default: _stack.Clear(); break; // dotsection(0) 及算术/存储类操作符（轮廓用不到）
                                }
                            }
                            break;
                        case 16: // CFF2: blend（CFF 中 16 未使用）
                            if (_cff2 is not null) Blend(); else _stack.Clear();
                            break;
                        case 29: // callgsubr：CFF Type2 中 op29 是调用全局子例程，不是 32-bit 整数
                            {
                                int idx = (int)Pop() + SubrBias(_globals.Count);
                                if (idx >= 0 && idx < _globals.Count && _globals[idx] is { } sub) Execute(sub, depth + 1);
                                break;
                            }
                        case 15: // CFF2: vsindex（CFF 中 op15 未使用）
                            if (_cff2 is not null && _stack.Count > 0) _vsindex = (int)Pop();
                            else _stack.Clear();
                            break;
                        case 2: // 保留运算符（CFF Type2 无 hstem dup）
                            _stack.Clear(); break;
                        default: _stack.Clear(); break;
                    }
                }
                else if (b < 247) _stack.Add(b - 139);
                else if (b < 251) { if (i < cs.Length) { _stack.Add((b - 247) * 256 + cs[i] + 108); i++; } }
                else if (b < 255) { if (i < cs.Length) { _stack.Add(-(b - 251) * 256 - cs[i] - 108); i++; } }
                else if (i + 4 <= cs.Length) // 255: 16.16 fixed（CFF Type2 数字编码，非运算符）
                {
                    _stack.Add(BinaryPrimitives.ReadInt32BigEndian(cs.AsSpan(i)) / 65536.0); i += 4;
                }
                else _stack.Add(_f._nominalWidthX);
            }
            if (depth == 0) CloseOpen();
        }

        /// <summary>hflex(12 34)：dx1 dx2 dy2 dx3 dx4 dx5 dx6，两段曲线，dy1/dy3/dy4/dy6=0、dy5=-dy2。</summary>
        private void Hflex()
        {
            var a = PopInOrder(7);
            if (a.Length < 7) return;
            Curve(a[0], 0, a[1], a[2], a[3], 0);
            Curve(a[4], 0, a[5], -a[2], a[6], 0);
        }

        /// <summary>flex(12 35)：12 个增量 + 1 个忽略的 flex depth。</summary>
        private void Flex()
        {
            var a = PopInOrder(13);
            if (a.Length < 13) return;
            Curve(a[0], a[1], a[2], a[3], a[4], a[5]);
            Curve(a[6], a[7], a[8], a[9], a[10], a[11]);
        }

        /// <summary>hflex1(12 36)：dx1 dy1 dx2 dy2 dx3 dx4 dx5 dy5 dx6；dy3=dy4=0，dy6=-(dy1+dy2+dy5)。</summary>
        private void Hflex1()
        {
            var a = PopInOrder(9);
            if (a.Length < 9) return;
            double dx1 = a[0], dy1 = a[1], dx2 = a[2], dy2 = a[3], dx3 = a[4],
                   dx4 = a[5], dx5 = a[6], dy5 = a[7], dx6 = a[8];
            Curve(dx1, dy1, dx2, dy2, dx3, 0);
            Curve(dx4, 0, dx5, dy5, dx6, -(dy1 + dy2 + dy5));
        }

        /// <summary>flex1(12 37)：10 个增量 + 末段补全量 d6（按总位移绝对值较大轴定向）。</summary>
        private void Flex1()
        {
            var a = PopInOrder(11);
            if (a.Length < 11) return;
            double dx = 0, dy = 0;
            for (int k = 0; k < 10; k += 2) { dx += a[k]; dy += a[k + 1]; }
            double dx6, dy6;
            if (Math.Abs(dx) > Math.Abs(dy)) { dx6 = a[10]; dy6 = -dy; }
            else { dx6 = -dx; dy6 = a[10]; }
            Curve(a[0], a[1], a[2], a[3], a[4], a[5]);
            Curve(a[6], a[7], a[8], a[9], dx6, dy6);
        }

        /// <summary>
        /// vhcurveto/hvcurveto：每组 4 个参数，首段方向由指令决定，后续交替。
        /// 操作数按字节流顺序压栈，须用 PopInOrder 取原始顺序（此前 Pop 反序导致轮廓漂移）。
        /// </summary>
        private void AlternateCurve(bool startsVertical)
        {
            var a = PopInOrder(_stack.Count);
            bool vertical = startsVertical;
            int k = 0;
            while (k + 3 < a.Length)
            {
                double p1 = a[k], p2 = a[k + 1], p3 = a[k + 2], p4 = a[k + 3];
                k += 4;
                // CFF Type2 规范：vh/hvcurveto 操作数个数可为 4n+1。
                // fontTools hcurveto/vcurveto 把最后多出的 1 个参数作为末段曲线的
                // dxc/dyc（原本隐含为 0 的那个分量）。此前用 Count - Count%4 丢弃
                // 该参数，导致 '5' 等数字的末段终点偏移、轮廓畸变。
                bool hasExtra = (a.Length - k == 1);
                double extra = hasExtra ? a[k] : 0;
                double dx1, dy1, dx2, dy2, dx3, dy3;
                if (vertical)
                {
                    dx1 = 0; dy1 = p1; dx2 = p2; dy2 = p3;
                    dx3 = p4; dy3 = hasExtra ? extra : 0;
                }
                else
                {
                    dx1 = p1; dy1 = 0; dx2 = p2; dy2 = p3;
                    dx3 = hasExtra ? extra : 0; dy3 = p4;
                }
                Curve(dx1, dy1, dx2, dy2, dx3, dy3);
                if (hasExtra) break; // 末尾单参数已消费
                vertical = !vertical;
            }
        }

        private void Curve(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3)
        {
            double x1 = _x + dx1, y1 = _y + dy1;
            double x2 = x1 + dx2, y2 = y1 + dy2;
            // CFF rrcurveto 的 dx1/dy1、dx2/dy2、dx3/dy3 均为相对上一点的增量；
            // 终点必须从第二控制点继续累加，不能只加 dx3（否则每曲线漂移 dx1+dx2）。
            _x = x2 + dx3; _y = y2 + dy3;
            AddPoint(x1, y1, false);
            AddPoint(x2, y2, false);
            AddPoint(_x, _y, true);
        }

        private void AddPoint(double x, double y, bool on)
        {
            if (_openContourStart < 0) _openContourStart = _pts.Count;
            _pts.Add(new GlyphPoint((int)Math.Round(x), (int)Math.Round(y), on));
        }

        private void CloseOpen()
        {
            if (_openContourStart >= 0 && _pts.Count > _openContourStart)
                _ends.Add(_pts.Count - 1);
            _openContourStart = -1;
        }

        private double Pop()
        {
            if (_stack.Count == 0) return 0;
            double v = _stack[^1]; _stack.RemoveAt(_stack.Count - 1); return v;
        }

        /// <summary>
        /// Type2 操作数按字节流顺序压栈（LIFO），Pop() 先取到的是最后一个。
        /// 本方法一次性弹出末尾 n 个操作数，并【按原始压栈顺序】返回，
        /// 使 CFF 规范中 dx1 dy1 dx2 dy2 dx3 dy3 这类参数序列可直接按下标使用。
        /// </summary>
        private double[] PopInOrder(int n)
        {
            if (n <= 0 || _stack.Count < n) return Array.Empty<double>();
            var result = new double[n];
            int start = _stack.Count - n;
            for (int i = 0; i < n; i++) result[i] = _stack[start + i];
            _stack.RemoveRange(start, n);
            return result;
        }
    }

    /// <summary>
    /// CFF Type2 SubrBias：count &lt; 1240 → 107，&lt; 33900 → 1131，否则 32768。
    /// 置于 CffOutliner 顶层 internal，便于测试直接校验三档阈值（无需反射私有嵌套类）。
    /// 历史上曾写成首档 0，导致 &lt;1240 个 subr 的字体里 callsubr 索引全部越界、西文字形轮廓丢失。
    /// </summary>
    internal static int SubrBias(int count)
        => count < 1240 ? 107 : count < 33900 ? 1131 : 32768;
}
