using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管无损 WebP（VP8L）编码器（零 SkiaSharp / 零 System.Drawing / 零第三方库）。
/// <para>输出最小合法 VP8L：无 transform、无 color cache、无 meta huffman、无 LZ77，
/// 每像素按 ARGB 字面量发射。解码逐像素与输入完全一致（含 alpha）。</para>
/// </summary>
public static class ManagedWebpEncoder
{
    private const int CodeLengthCodes = 19;
    private static readonly int[] CodeLengthStorageOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };

    public static byte[] Encode(RasterBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0 || w > 16384 || h > 16384) throw new ArgumentException("位图尺寸无效或超出 VP8L 上限", nameof(bitmap));

        var bw = new BitWriter();
        bw.Write(0x2F, 8);                 // signature
        bw.Write(w - 1, 14);
        bw.Write(h - 1, 14);
        bool alphaUsed = !IsOpaque(bitmap.Pixels);
        bw.Write(alphaUsed ? 1 : 0, 1);
        bw.Write(0, 3);                    // version
        bw.Write(0, 1);                    // no transform
        bw.Write(0, 1);                    // no color cache
        bw.Write(0, 1);                    // no meta huffman → 1 组 Huffman 码

        var green = new int[256]; var red = new int[256]; var blue = new int[256]; var alpha = new int[256];
        var src = bitmap.Pixels;
        int n = w * h;
        for (int i = 0, p = 0; i < n; i++, p += 4)
        {
            green[src[p + 1]]++; red[src[p]]++; blue[src[p + 2]]++; alpha[src[p + 3]]++;
        }
        // libwebp kAlphabetSize = { 256+24, 256, 256, 256, 40 }
        var gTree = BuildTree(green, LiteralAlphabet); var rTree = BuildTree(red, 256);
        var bTree = BuildTree(blue, 256); var aTree = BuildTree(alpha, 256);
        var dTree = BuildTree(new int[1], DistanceAlphabet);
        WriteTree(bw, gTree); WriteTree(bw, rTree); WriteTree(bw, bTree); WriteTree(bw, aTree); WriteTree(bw, dTree);

        // libwebp StoreImageToBitMask 的 order[]={1,2,0,3}，
        // PixOrCopyLiteral(component)=argb>>(component*8)，ARGB 打包为 A<<24|R<<16|G<<8|B
        // → component1=G, 2=R, 0=B, 3=A，即写入顺序 G, R, B, A
        for (int i = 0, p = 0; i < n; i++, p += 4)
        {
            gTree.Emit(bw, src[p + 1]);
            rTree.Emit(bw, src[p]);
            bTree.Emit(bw, src[p + 2]);
            aTree.Emit(bw, src[p + 3]);
        }
        byte[] stream = bw.Finish();

        // RIFF chunk 必须偶数字节对齐：奇数长度补 1 字节，且计入 RIFF size
        int padded = stream.Length + (stream.Length & 1);
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        ms.Write(BitConverter.GetBytes((uint)(4 + 8 + padded)));
        ms.Write("WEBP"u8); ms.Write("VP8L"u8);
        ms.Write(BitConverter.GetBytes((uint)stream.Length));
        ms.Write(stream);
        if (padded != stream.Length) ms.WriteByte(0);
        return ms.ToArray();
    }

    private static bool IsOpaque(byte[] p)
    {
        for (int i = 3; i < p.Length; i += 4) if (p[i] != 255) return false;
        return true;
    }

    private sealed class Tree
    {
        public readonly int[] Lengths;
        private readonly (int Code, int Len)[] _table;
        private readonly int _symbolCount;
        private readonly int _onlySymbol;

        public Tree(int[] lengths, int alphabetSize)
        {
            Lengths = lengths;
            _table = new (int, int)[alphabetSize];
            _symbolCount = 0;
            _onlySymbol = -1;
            for (int i = 0; i < lengths.Length; i++)
                if (lengths[i] > 0) { _symbolCount++; _onlySymbol = i; }
            BuildCanonical();
        }

        private void BuildCanonical()
        {
            var counts = new int[16];
            foreach (int l in Lengths) if (l > 0) counts[l]++;
            counts[0] = 0;
            var next = new int[16];
            int code = 0;
            for (int len = 1; len <= 15; len++)
            {
                code = (code + counts[len - 1]) << 1;
                next[len] = code;
                for (int i = 0; i < Lengths.Length; i++)
                    if (Lengths[i] == len) _table[i] = (next[len]++, len);
            }
        }
        public void Emit(BitWriter bw, int sym)
        {
            // 单符号树：libwebp 解码端使用 0-bit 码，编码端不得写入任何位。
            // 早期版本对每个像素都写一个 0 bit，导致多符号通道的位流错位（致命 bug）。
            if (_symbolCount == 1) return;

            var (c, l) = _table[sym];
            if (l == 0) throw new InvalidOperationException($"符号 {sym} 无 Huffman 码");
            int rev = 0, v = c;
            for (int i = 0; i < l; i++) { rev = (rev << 1) | (v & 1); v >>= 1; }
            bw.Write(rev, l);
        }
    }

    // VP8L literal alphabet = 256 字面量 + 24 长度码（无 color cache）
    private const int LiteralAlphabet = 256 + 24;
    private const int DistanceAlphabet = 40;

    private static Tree BuildTree(int[] freqs, int alphabet)
    {
        var lengths = new int[alphabet];
        // 标准 Huffman 生成完整树（Kraft 和 = 1），VP8L 解码器要求完整树
        int[] partial = HuffmanDepths(freqs, 15);
        Array.Copy(partial, 0, lengths, 0, Math.Min(partial.Length, alphabet));
        return new Tree(lengths, alphabet);
    }

    private readonly record struct Token(int Code, int Extra);

    /// <summary>按 libwebp VP8LCreateCompressedHuffmanTree 生成码长 token 序列。</summary>
    private static List<Token> CreateTokens(int[] lengths)
    {
        var tokens = new List<Token>();
        int prev = 8;
        int i = 0;
        while (i < lengths.Length)
        {
            int value = lengths[i];
            int k = i + 1;
            while (k < lengths.Length && lengths[k] == value) k++;
            int runs = k - i;
            if (value == 0)
            {
                // 解码端遇到 17/18 会把 prev 置 0；编码端必须同步，
                // 否则后续非零游程若等于旧 prev 会被误写为 repeat(16)，位流错位。
                prev = 0;
                // 与 libwebp CodeRepeatedZeros 完全一致：
                // <3 逐字面量；<11 用 17(extra=runs-3)；<139 用 18(extra=runs-11)；
                // 否则用 18(extra=127) 表示 138 个零，再继续循环。
                while (runs >= 1)
                {
                    if (runs < 3) { for (int j = 0; j < runs; j++) tokens.Add(new Token(0, 0)); break; }
                    else if (runs < 11) { tokens.Add(new Token(17, runs - 3)); break; }
                    else if (runs < 139) { tokens.Add(new Token(18, runs - 11)); break; }
                    else { tokens.Add(new Token(18, 0x7f)); runs -= 138; }
                }
            }
            else
            {
                // 与 libwebp CodeRepeatedValues 完全一致：
                // 注意 <7 分支必须写 extra=runs-3 并 break，
                // 不能进 else 分支减 6，否则尾部 4~6 个重复会被过度消耗，
                // 导致后续符号值错位（256 个同深度码长的大图必现）。
                if (value != prev) { tokens.Add(new Token(value, 0)); runs--; }
                while (runs >= 1)
                {
                    if (runs < 3) { for (int j = 0; j < runs; j++) tokens.Add(new Token(value, 0)); break; }
                    else if (runs < 7) { tokens.Add(new Token(16, runs - 3)); break; }  // 关键修复：runs-3
                    else { tokens.Add(new Token(16, 3)); runs -= 6; }
                }
                prev = value;
            }
            i = k;
        }
        return tokens;
    }

    /// <summary>依据 token 频率构建 code-length-code 的 canonical 码（bitDepths/codes）。</summary>
    private static (int[] Depths, int[] Codes) BuildCodeLengthCode(List<Token> tokens, int alphabetSize)
    {
        var hist = new int[alphabetSize];
        foreach (var t in tokens) hist[t.Code]++;
        var depths = HuffmanDepths(hist, 7);

        // 单符号 CLCL 的特殊处理：
        // libwebp 会在写完 CLCL bitdepth 后 ClearHuffmanTreeIfOnlyOneSymbol，
        // 使解码端 BuildHuffmanTable 走 0-bit 单符号分支。但部分解码器（PIL 内置
        // libwebp 老版本）对此处理不一致。为兼容性，强制补一个未使用的 CLCL 符号
        // 并置深度 1，把单符号树变成双符号树；token 仍只使用真实符号，1 bit 一个，
        // 编码/解码完全对称，且 CLCL header 中码长非零，兼容性最好。
        int used = 0, only = -1;
        for (int i = 0; i < alphabetSize; i++)
            if (depths[i] > 0) { used++; only = i; }
        if (used == 1 && only >= 0)
        {
            int dummy = only == 0 ? 1 : 0;
            depths[dummy] = 1;
        }

        var codes = CanonicalCodes(depths);
        return (depths, codes);
    }

    /// <summary>生成完整 Huffman 树的每个符号码长（限深 maxDepth），频率 0 的符号码长为 0。</summary>
    private static int[] HuffmanDepths(int[] freq, int maxDepth)
    {
        int n = freq.Length;
        var depths = new int[n];
        // 节点保存子树结构：叶子 (Sym>=0) 或内部节点 (Left/Right)
        var nodes = new List<Node>();
        for (int i = 0; i < n; i++)
            if (freq[i] > 0) nodes.Add(Node.Leaf(freq[i], i));
        if (nodes.Count == 0) return depths;
        if (nodes.Count == 1) { depths[nodes[0].Sym] = 1; return depths; }

        while (nodes.Count > 1)
        {
            nodes.Sort((a, b) => a.Weight != b.Weight ? a.Weight.CompareTo(b.Weight) : a.MinSym.CompareTo(b.MinSym));
            var a = nodes[0]; var b = nodes[1];
            nodes.RemoveRange(0, 2);
            nodes.Add(Node.Branch(a, b));
        }
        AssignExactDepths(nodes[0], 0, depths);
        LimitDepths(depths, freq, maxDepth);
        return depths;
    }

    private sealed class Node
    {
        public long Weight;
        public int Sym = -1;
        public Node? Left, Right;
        public int MinSym;
        public static Node Leaf(long w, int sym) => new() { Weight = w, Sym = sym, MinSym = sym };
        public static Node Branch(Node a, Node b) => new()
        {
            Weight = a.Weight + b.Weight, Left = a, Right = b, MinSym = Math.Min(a.MinSym, b.MinSym)
        };
    }

    private static void AssignExactDepths(Node node, int depth, int[] depths)
    {
        if (node.Sym >= 0) { depths[node.Sym] = Math.Max(1, depth); return; }
        AssignExactDepths(node.Left!, depth + 1, depths);
        AssignExactDepths(node.Right!, depth + 1, depths);
    }

    /// <summary>
    /// 将无约束 Huffman 码长限制到 maxDepth 以内，同时保持 Kraft 和恰好为 1（完整树）。
    /// <para>旧实现用 Math.Min(depth, max) 硬截断，把深度 &gt; 15 的叶子压到 15，
    /// 导致 Kraft 和 &gt; 1、canonical 码字重叠、VP8L 位流从该像素起整体错位
    /// （特征：字形细笔画丰富的页面出现 5 万+ 像素错乱）。</para>
    /// 修正策略：先把超长叶子截到 maxDepth（Kraft 和 ≥ 1，且以 2^-15 为最小单位），
    /// 再以 2^-15 为整数单位双向调整码长（低频叶子优先延长、高频叶子优先缩短），
    /// 直到 Kraft 和精确回到 1（完整树）。d=14↔15 的单步变化量为 1，保证任意整数差值可达。
    /// </summary>
    private static void LimitDepths(int[] depths, int[] freq, int maxDepth)
    {
        const int ScaleShift = 15;
        const int Scale = 1 << ScaleShift;
        bool truncated = false;
        for (int i = 0; i < depths.Length; i++)
        {
            if (depths[i] > maxDepth) { depths[i] = maxDepth; truncated = true; }
        }
        if (!truncated) return; // 未发生截断，原本就是完整树

        // K * Scale = Σ 2^(ScaleShift - d)，整数运算避免浮点误差
        long k = 0;
        for (int i = 0; i < depths.Length; i++)
            if (depths[i] > 0) k += 1L << (ScaleShift - depths[i]);

        // 以 2^-15 为整数单位，将 k 精确调整到 Scale（Kraft 和 = 1，树完整）。
        // 延长 d→d+1 使 k 减 2^(14-d)；缩短 d→d-1 使 k 增 2^(15-d)。
        // 双向贪心保证任意整数差值都能收敛（d=14 延长减 1，可消除奇数差值）。
        int guard = 0;
        while (k != Scale)
        {
            if (++guard > 4096) throw new InvalidOperationException($"Huffman 码长限制未收敛: k={k}, scale={Scale}, maxDepth={maxDepth}");
            long diff = k - Scale;
            int best = -1; long bestFreq = diff > 0 ? long.MaxValue : -1;
            int bestDepth = -1; bool bestGrow = false;
            for (int i = 0; i < depths.Length; i++)
            {
                int d = depths[i];
                if (d <= 0 || d > maxDepth) continue;
                if (diff > 0 && d < maxDepth)
                {
                    long delta = 1L << (ScaleShift - d - 1); // 延长减量
                    if (delta <= diff)
                    {
                        long f = freq[i];
                        if (f < bestFreq || (f == bestFreq && d > bestDepth))
                        { best = i; bestFreq = f; bestDepth = d; bestGrow = true; }
                    }
                }
                else if (diff < 0 && d > 1)
                {
                    long delta = 1L << (ScaleShift - d); // 缩短增量
                    if (delta <= -diff)
                    {
                        long f = freq[i];
                        if (f > bestFreq || (f == bestFreq && d > bestDepth))
                        { best = i; bestFreq = f; bestDepth = d; bestGrow = false; }
                    }
                }
            }
            if (best < 0)
            {
                // 奇偶卡点：diff 为奇数但没有 d=maxDepth-1 的叶子可直接减 1。
                // 先延长一个更浅的叶子使 k 略低于 Scale，下一轮由缩短分支补回 1。
                for (int i = 0; i < depths.Length; i++)
                    if (depths[i] > 0 && depths[i] < maxDepth)
                    { best = i; bestGrow = true; break; }
                if (best < 0) throw new InvalidOperationException($"Huffman 码长限制失败: k={k}, scale={Scale}, maxDepth={maxDepth}");
            }
            if (bestGrow) { k -= 1L << (ScaleShift - depths[best] - 1); depths[best]++; }
            else { k += 1L << (ScaleShift - depths[best]); depths[best]--; }
        }
    }

    private static void ClearIfOnlyOneSymbol(int[] depths)
    {
        int count = 0;
        foreach (int d in depths) if (d > 0) count++;
        if (count <= 1) Array.Clear(depths);
    }

    /// <summary>canonical codes（MSB 对齐的码字；写出时调用方反转）。</summary>
    private static int[] CanonicalCodes(int[] depths)
    {
        var codes = new int[depths.Length];
        var counts = new int[16];
        foreach (int d in depths) if (d > 0) counts[d]++;
        counts[0] = 0;
        // libwebp ConvertBitDepthsToSymbols: next_code[i] = (next_code[i-1] + count[i-1]) << 1
        var next = new int[16];
        int code = 0;
        for (int len = 1; len <= 15; len++)
        {
            code = (code + counts[len - 1]) << 1;
            next[len] = code;
            for (int i = 0; i < depths.Length; i++)
                if (depths[i] == len) codes[i] = next[len]++;
        }
        return codes;
    }

    private static void WriteTree(BitWriter bw, Tree tree)
    {
        int[] lengths = tree.Lengths;
        int count = 0, sym0 = 0, sym1 = 0;
        for (int i = 0; i < lengths.Length && count < 3; i++)
            if (lengths[i] != 0) { if (count < 2) { if (count == 0) sym0 = i; else sym1 = i; } count++; }

        if (count == 0)
        {
            bw.Write(1, 1); bw.Write(0, 1); bw.Write(0, 1); bw.Write(0, 1); // 规范中 4 bit: 1, count-1, large=0, code=0
            return;
        }
        if (count <= 2 && sym0 < 256 && sym1 < 256)
        {
            bw.Write(1, 1);                      // simple tree marker
            bw.Write(count - 1, 1);             // 符号数 - 1
            if (sym0 <= 1) { bw.Write(0, 1); bw.Write(sym0, 1); }
            else { bw.Write(1, 1); bw.Write(sym0, 8); }
            if (count == 2) bw.Write(sym1, 8);
            return;
        }
        // ── full tree（libwebp StoreFullHuffmanCode）──
        bw.Write(0, 1);
        var tokens = CreateTokens(lengths);
        var (clDepths, clCodes) = BuildCodeLengthCode(tokens, CodeLengthCodes);

        // StoreHuffmanTreeOfHuffmanTreeToBitMask —— 必须先写原始 bitdepth
        int codesToStore = CodeLengthCodes;
        for (; codesToStore > 4; codesToStore--)
            if (clDepths[CodeLengthStorageOrder[codesToStore - 1]] != 0) break;
        bw.Write(codesToStore - 4, 4);
        for (int i = 0; i < codesToStore; i++)
            bw.Write(clDepths[CodeLengthStorageOrder[i]], 3);

        // trailing zeros → trimmed length（简化：不启用 trimming，总是写全 tokens）
        bw.Write(0, 1);
        foreach (var t in tokens)
        {
            int ix = t.Code;
            int depth = clDepths[ix];
            int code = ReverseBits(clCodes[ix], depth);
            bw.Write(code, depth);
            if (ix == 16) bw.Write(t.Extra, 2);
            else if (ix == 17) bw.Write(t.Extra, 3);
            else if (ix == 18) bw.Write(t.Extra, 7);
        }
    }

    private static int ReverseBits(int code, int len)
    {
        int r = 0;
        for (int i = 0; i < len; i++) { r = (r << 1) | (code & 1); code >>= 1; }
        return r;
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _bytes = new();
        private uint _buf; private int _bits;
        public void Write(int value, int length)
        {
            _buf |= (uint)(value & ((1 << length) - 1)) << _bits;
            _bits += length;
            while (_bits >= 8) { _bytes.Add((byte)_buf); _buf >>= 8; _bits -= 8; }
        }
        public byte[] Finish()
        {
            if (_bits > 0) { _bytes.Add((byte)_buf); _buf = 0; _bits = 0; }
            return _bytes.ToArray();
        }
    }
}
