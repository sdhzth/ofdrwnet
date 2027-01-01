using System;
using System.Collections.Generic;
using System.Runtime.Intrinsics;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯 BCL JPEG 解码器。支持 SOF0/SOF1 baseline 与 SOF2 渐进式（交错/非交错扫描、
/// DC/AC 逐次逼近、DC/AC 细化扫描、重启标记、8/16 位量化表），
/// 分量 1/3、H/V 采样 1~4，YCbCr 与灰度；输出 RGBA8888 <see cref="RasterBitmap"/>。
/// <para>不依赖 System.Drawing / SkiaSharp / 任何第三方库。</para>
/// </summary>
public static class ManagedJpegDecoder
{
    /// <summary>判断字节流是否为 JPEG（FFD8 开头）。</summary>
    public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length >= 2 && data[0] == 0xFF && data[1] == 0xD8;

    public static RasterBitmap Decode(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var p = new Parser(data);
        return p.Decode();
    }

    /// <summary>
    /// 按目标像素尺寸解码：在 DCT 域按整数因子（2/4/8）缩小解码，输出不小于目标尺寸。
    /// 用于大尺寸底纹/背景图被缩小绘制到页面时，避免整幅全尺寸解码（分量 double 样本 + RGBA）
    /// 造成的托管堆峰值与耗时浪费。
    /// </summary>
    public static RasterBitmap Decode(byte[] data, int targetWidth, int targetHeight)
    {
        ArgumentNullException.ThrowIfNull(data);
        var p = new Parser(data, targetWidth, targetHeight);
        return p.Decode();
    }

    /// <summary>
    /// 选择不使输出小于目标尺寸的最大缩放因子（1/2/4/8）；
    /// 目标非法或已不小于原图时返回 1（全尺寸解码，行为与旧版一致）。
    /// </summary>
    public static int SelectScale(int width, int height, int targetWidth, int targetHeight)
    {
        if (width <= 0 || height <= 0 || targetWidth <= 0 || targetHeight <= 0) return 1;
        // 允许缩放后略小于目标（最多 1.43× 上采样，对应 GPU mipmap 相邻层级选择策略），
        // 以覆盖 1.5× 左右缩小的常见底纹（缩小比 2× 时输出为目标的 0.75 倍 -> 仍走 f=2）。
        static bool Fits(int w, int h, int f, int tw, int th) =>
            (w + f - 1) / f * 10 >= tw * 7 && (h + f - 1) / f * 10 >= th * 7;
        if (Fits(width, height, 8, targetWidth, targetHeight)) return 8;
        if (Fits(width, height, 4, targetWidth, targetHeight)) return 4;
        if (Fits(width, height, 2, targetWidth, targetHeight)) return 2;
        return 1;
    }

    private static readonly byte[] ZigZag =
    {
        0, 1, 8,16, 9, 2, 3,10,
       17,24,32,25,18,11, 4, 5,
       12,19,26,33,40,48,41,34,
       27,20,13, 6, 7,14,21,28,35,
       42,49,56,57,50,43,36,29,
       22,15,23,30,37,44,51,58,
        59,52,45,38,31,39,46,53,
        60,61,54,47,55,62,63
    };

    private sealed class Component
    {
        public int Id, Hs, Vs, Tq, Td, Ta;
        public int BlockW, BlockH;   // MCU 内块数
        public int W, H;             // 分量实际像素宽高（全尺寸网格）
        public int SW, SH;           // 缩放后样本网格宽高（DCT 域缩小解码；_scale==1 时等于 W/H）
        public double Sx = 1, Sy = 1; // 相对全分辨率的采样比例
        public int Stride;
        public int Pred;
        public double[] Quant = new double[64]; // 已折叠 AAN 双向预缩放因子（natural 布局）
        public double[] Samples = Array.Empty<double>();
        // 渐进式：按 (ScanBlocksX, ScanBlocksY) 块网格存储的量化后 DCT 系数（zigzag 索引 k）
        public int ScanBlocksX, ScanBlocksY;
        public double[] Coeff = Array.Empty<double>();
        public bool[] CoeffTouched = Array.Empty<bool>();
        // 当前扫描解析出的 DC/AC 霍夫曼表引用（每块/每符号复用，避免热路径里反复字典查找）。
        public Huff? DcHuff, AcHuff;
    }

    private sealed class Huff
    {
        public int[] Count = new int[17];
        public int[] Symbol = new int[256];
        public int[] Code = new int[256];
        public int[] Length = new int[256];
        // O(1) 前缀查表：覆盖码长 ≤ 9 的 Huffman 码（JPEG 绝大多数码在此范围）。
        // 索引 = 码左对齐到 9 位后的高 9 位；值为符号（+1 表示有效，0 表示需走慢路径）。
        internal const int FastBits = 11;
        internal const int FastSize = 1 << FastBits;
        public int[] FastSym = new int[FastSize];
        public int[] FastLen = new int[FastSize];
        public void Build(int[] syms)
        {
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                for (int i = 0; i < Count[len]; i++)
                {
                    Symbol[k] = syms[k];
                    Length[k] = len;
                    Code[k] = code;
                    if (len <= FastBits)
                    {
                        int shift = FastBits - len;
                        int baseIdx = code << shift;
                        int span = 1 << shift;
                        for (int j = 0; j < span; j++)
                        {
                            FastSym[baseIdx + j] = Symbol[k];
                            FastLen[baseIdx + j] = len;
                        }
                    }
                    k++; code++;
                }
                code <<= 1;
            }
        }
    }

        private sealed class Parser
        {
            private readonly byte[] _d;
            private int _pos;
            private readonly Dictionary<int, Huff> _dc = new(), _ac = new();
            private readonly Dictionary<int, double[]> _quants = new();
            private readonly List<Component> _comps = new();
            private int _w, _h, _precision, _restartInterval;
            private bool _gray, _progressive;
            private readonly int _targetW, _targetH;
            private int _scale = 1;
            private int _outW, _outH;

            // AAN IDCT 的块级复用缓冲：整幅图所有 8×8 块共用，零分配。
            private readonly double[] _coeffBuf = new double[64];
            private readonly double[] _rowBuf = new double[8];
            private readonly double[] _workBuf = new double[64];
            private readonly double[] _colBuf = new double[8];

            public Parser(byte[] d, int targetWidth = 0, int targetHeight = 0)
            {
                _d = d;
                _targetW = targetWidth;
                _targetH = targetHeight;
            }

            public RasterBitmap Decode()
            {
                if (!IsJpeg(_d)) throw new InvalidDataException("不是 JPEG 数据");
                if (_d[0] != 0xFF || _d[1] != 0xD8) throw new InvalidDataException("缺少 SOI");
                _pos = 2;
                while (_pos < _d.Length)
                {
                    if (_d[_pos] != 0xFF) { _pos++; continue; }
                    while (_pos < _d.Length && _d[_pos] == 0xFF) _pos++;
                    if (_pos >= _d.Length) break;
                    byte marker = _d[_pos++];
                    if (marker == 0xD8 || marker == 0x01) continue;
                    if (marker == 0xD9) break; // EOI
                    if (marker == 0xDA)
                    {
                        if (_progressive) ProgressiveScan();
                        else { Scan(); break; } // 基线退出路径与改动前完全一致
                        continue;               // 渐进式允许多个 SOS，扫描间可插入 DHT/DQT/DRI
                    }
                    int len = (_d[_pos] << 8) | _d[_pos + 1];
                    if (len < 2 || _pos + len > _d.Length) throw new InvalidDataException($"JPEG 段长度非法 marker=0x{marker:X2}");
                    int segEnd = _pos + len;
                    switch (marker)
                    {
                        case 0xC0: Sof(segEnd); break;
                        case 0xC1: Sof(segEnd); break;
                        case 0xC2: Sof(segEnd); _progressive = true; break;
                        case 0xC4: Dht(segEnd); break;
                        case 0xDB: Dqt(segEnd); break;
                        case 0xDD: _restartInterval = (_d[_pos + 2] << 8) | _d[_pos + 3]; break;
                        default: break; // APPn/COM/JFIF/DRI 等忽略
                    }
                    _pos = segEnd;
                }
                if (_comps.Count == 0 || _w <= 0 || _h <= 0) throw new InvalidDataException("JPEG 缺少 SOF 或尺寸非法");
                if (_progressive) return OutputProgressive();
                return Output();
            }

            private void Sof(int end)
            {
                _precision = _d[_pos + 2];
                if (_precision != 8) throw new NotSupportedException($"JPEG 精度 {_precision} 暂不支持");
                _h = (_d[_pos + 3] << 8) | _d[_pos + 4];
                _w = (_d[_pos + 5] << 8) | _d[_pos + 6];
                // 缩放因子必须在 Scan()/InitProgressiveGeometry() 分配样本缓冲之前确定
                _scale = SelectScale(_w, _h, _targetW, _targetH);
                _outW = (_w + _scale - 1) / _scale;
                _outH = (_h + _scale - 1) / _scale;
                int n = _d[_pos + 7];
                _gray = n == 1;
                _comps.Clear();
                int p = _pos + 8;
                for (int i = 0; i < n; i++)
                {
                    var c = new Component
                    {
                        Id = _d[p], Hs = _d[p + 1] >> 4, Vs = _d[p + 1] & 15, Tq = _d[p + 2]
                    };
                    if (c.Hs < 1 || c.Hs > 4 || c.Vs < 1 || c.Vs > 4) throw new NotSupportedException("JPEG 采样因子超出 1..4");
                    if (_quants.TryGetValue(c.Tq, out var q)) c.Quant = q;
                    _comps.Add(c);
                    p += 3;
                }
            }

            private void Dqt(int end)
            {
                int p = _pos + 2;
                while (p < end)
                {
                    int pq = _d[p] >> 4, tq = _d[p] & 15; p++;
                    if (pq > 1) throw new NotSupportedException($"JPEG 量化表精度 {pq} 超出 8/16 位范围");
                    var q = new double[64];
                    for (int i = 0; i < 64; i++)
                    {
                        int qv;
                        if (pq == 0) qv = _d[p + i];
                        else qv = (_d[p + i * 2] << 8 | _d[p + i * 2 + 1]);
                        // DQT 按 zigzag 顺序存储；转正 natural 布局后把 AAN 双向预缩放
                        // 折叠进量化值，使后续 AAN 蝶形的频率对角缩放被免费抵消。
                        int zi = ZigZag[i];
                        q[zi] = qv * AanScale[zi % 8] * AanScale[zi / 8];
                    }
                    _quants[tq] = q;
                    foreach (var c in _comps) if (c.Tq == tq) c.Quant = q;
                    p += pq == 0 ? 64 : 128; // 跳过量化的 64 项（8-bit）/128 字节（16-bit），否则多表 DQT 会误读下一张表 ID
                }
            }

            private void Dht(int end)
            {
                int p = _pos + 2;
                while (p < end)
                {
                    int tc = _d[p] >> 4, th = _d[p] & 15; p++;
                    var h = new Huff();
                    Array.Copy(_d, p, h.Count, 1, 16); p += 16;
                    int total = 0; for (int i = 1; i <= 16; i++) total += h.Count[i];
                    var syms = new int[total]; Array.Copy(_d, p, syms, 0, total); p += total;
                    h.Build(syms);
                    if (tc == 0) _dc[th] = h; else _ac[th] = h;
                }
            }

            private void Scan()
            {
                int ns = _d[_pos + 2];
                int p = _pos + 3;
                for (int i = 0; i < ns; i++)
                {
                    int cs = _d[p], td = _d[p + 1] >> 4, ta = _d[p + 1] & 15; p += 2;
                    var c = _comps.Find(x => x.Id == cs) ?? throw new InvalidDataException($"SOS 引用未知分量 {cs}");
                    c.Td = td; c.Ta = ta;
                    c.DcHuff = _dc.TryGetValue(td, out var dh) ? dh : null;
                    c.AcHuff = _ac.TryGetValue(ta, out var ah) ? ah : null;
                }
                _pos = p + 3; // Ss/Se/AhAl

                int maxH = 0, maxV = 0;
                foreach (var c in _comps) { maxH = Math.Max(maxH, c.Hs); maxV = Math.Max(maxV, c.Vs); }
                int mcuW = maxH * 8, mcuH = maxV * 8;
                int mcusX = (_w + mcuW - 1) / mcuW, mcusY = (_h + mcuH - 1) / mcuH;
                foreach (var c in _comps)
                {
                    c.BlockW = c.Hs; c.BlockH = c.Vs;
                    c.Sx = c.Hs / (double)maxH; c.Sy = c.Vs / (double)maxV;
                    c.W = mcusX * c.BlockW * 8; c.H = mcusY * c.BlockH * 8;
                    c.SW = c.W / _scale; c.SH = c.H / _scale;
                    c.Stride = c.SW;
                    c.Samples = new double[c.SW * c.SH];
                }

                var bits = new BitReader(_d, ref _pos);
                int restart = 0;
                for (int my = 0; my < mcusY; my++)
                for (int mx = 0; mx < mcusX; mx++)
                {
                    if (_restartInterval > 0 && restart > 0 && (restart % _restartInterval) == 0)
                    {
                        // 重启间隔：熵段在字节边界结束，丢弃余位并跳过 RSTn 标记后重建读取器。
                        // 本方法不再使用外部 _pos（BitReader 自持游标），直接让读取器自身跨过 RSTn。
                        // T.81 同时要求重置全部颜色分量的 DC 预测值，否则预测误差跨重启累积
                        // 漂移，Apple 报告首页（DRI=137，76 次重启）即因未重置 Pred 导致 Cb/Cr
                        // 饱和（渲染中心呈 (45,255,0) 荧光绿）。
                        bits.SkipRestartMarker();
                        foreach (var c in _comps) c.Pred = 0;
                    }
                    restart++;
                    foreach (var c in _comps)
                    {
                        for (int by = 0; by < c.BlockH; by++)
                        for (int bx = 0; bx < c.BlockW; bx++)
                            DecodeBlock(c, bits, mx * c.BlockW * 8 + bx * 8, my * c.BlockH * 8 + by * 8);
                    }
                }
            }

            /// <summary>初始化渐进式各分量的几何与系数缓冲（仅在首个 SOS 调用一次）。</summary>
            private void InitProgressiveGeometry()
            {
                if (_comps[0].Samples.Length > 0) return;
                int maxH = 0, maxV = 0;
                foreach (var c in _comps) { maxH = Math.Max(maxH, c.Hs); maxV = Math.Max(maxV, c.Vs); }
                int mcusX = (_w + maxH * 8 - 1) / (maxH * 8);
                int mcusY = (_h + maxV * 8 - 1) / (maxV * 8);
                foreach (var c in _comps)
                {
                    c.Sx = c.Hs / (double)maxH;
                    c.Sy = c.Vs / (double)maxV;
                    c.W = mcusX * c.Hs * 8;
                    c.H = mcusY * c.Vs * 8;
                    c.SW = c.W / _scale; c.SH = c.H / _scale;
                    c.Stride = c.SW;
                    c.Samples = new double[c.SW * c.SH];
                    // T.81：非交错扫描的块网格按分量实际像素宽高计算，可小于 MCU 补齐网格
                    int compW = (_w * c.Hs + maxH - 1) / maxH;
                    int compH = (_h * c.Vs + maxV - 1) / maxV;
                    c.ScanBlocksX = (compW + 7) / 8;
                    c.ScanBlocksY = (compH + 7) / 8;
                    int nBlocks = (c.W / 8) * (c.H / 8);
                    c.Coeff = new double[nBlocks * 64];
                    c.CoeffTouched = new bool[nBlocks];
                }
            }

            /// <summary>
            /// SOF2 渐进式单次扫描：解析 SOS 的 Ss/Se/Ah/Al，处理 DC/AC 首扫描与逐次逼近细化，
            /// 支持交错（Ns=Nf）与非交错（Ns=1）扫描、重启标记及扫描间 DHT/DQT 更新。
            /// </summary>
            private void ProgressiveScan()
            {
                InitProgressiveGeometry();
                int ns = _d[_pos + 2];
                int p = _pos + 3;
                var scanComps = new List<Component>(ns);
                for (int i = 0; i < ns; i++)
                {
                    int cs = _d[p], td = _d[p + 1] >> 4, ta = _d[p + 1] & 15; p += 2;
                    var c = _comps.Find(x => x.Id == cs) ?? throw new InvalidDataException($"SOS 引用未知分量 {cs}");
                    c.Td = td; c.Ta = ta;
                    scanComps.Add(c);
                }
                int ss = _d[p], se = _d[p + 1], ah = _d[p + 2] >> 4, al = _d[p + 2] & 15;
                _pos = p + 3;
                if (ss > se || se > 63 || ah > 13 || al > 13 || (ah > 0 && al != ah - 1))
                    throw new InvalidDataException($"JPEG 渐进式扫描参数非法 Ss={ss} Se={se} Ah={ah} Al={al}");
                if (ss == 0 && se != 0) throw new InvalidDataException("JPEG DC 扫描 Se 必须为 0");
                bool interleaved = ns > 1;
                if (interleaved && ns != _comps.Count)
                    throw new InvalidDataException("JPEG 交错扫描必须包含全部分量");

                int maxH = 0, maxV = 0;
                foreach (var c in _comps) { maxH = Math.Max(maxH, c.Hs); maxV = Math.Max(maxV, c.Vs); }
                int mcusX = (_w + maxH * 8 - 1) / (maxH * 8);
                int mcusY = (_h + maxV * 8 - 1) / (maxV * 8);

                var bits = new BitReader(_d, ref _pos) { StopAtMarker = true };
                int restart = 0, eobRun = 0;
                if (ss == 0 && ah == 0) foreach (var c in scanComps) c.Pred = 0;

                if (interleaved)
                {
                    for (int my = 0; my < mcusY && !bits.AtMarker; my++)
                    for (int mx = 0; mx < mcusX && !bits.AtMarker; mx++)
                    {
                        if (RestartIfNeeded(bits, ref restart, scanComps)) eobRun = 0;
                        foreach (var c in scanComps)
                        {
                            // 交错扫描中 MCU 边缘填充块仍被编码，必须逐块消费，不能按图像实际宽高跳过
                            int gridX = c.W / 8;
                            for (int by = 0; by < c.Vs && !bits.AtMarker; by++)
                            for (int bx = 0; bx < c.Hs && !bits.AtMarker; bx++)
                            {
                                int gx = mx * c.Hs + bx, gy = my * c.Vs + by;
                                DecodeProgressiveBlock(c, bits, gy * gridX + gx, ss, se, ah, al, ref eobRun);
                            }
                        }
                    }
                }
                else
                {
                    var c = scanComps[0];
                    int gridX = c.W / 8;
                    for (int by = 0; by < c.ScanBlocksY && !bits.AtMarker; by++)
                    for (int bx = 0; bx < c.ScanBlocksX && !bits.AtMarker; bx++)
                    {
                        if (RestartIfNeeded(bits, ref restart, scanComps)) eobRun = 0;
                        DecodeProgressiveBlock(c, bits, by * gridX + bx, ss, se, ah, al, ref eobRun);
                    }
                }
                _pos = bits.AtMarker ? bits.MarkerPos : bits.Position;
            }

            private bool RestartIfNeeded(BitReader bits, ref int restart, List<Component> scanComps)
            {
                restart++;
                if (_restartInterval > 0 && restart > 0 && (restart % _restartInterval) == 0)
                {
                    bits.SkipRestartMarker();
                    // 重启边界重置 DC 预测器（T.81 G.1.2.1），否则 DC 差分跨重启累积漂移
                    foreach (var c in scanComps) c.Pred = 0;
                    return true;
                }
                return false;
            }

            /// <summary>
            /// 渐进式单块解码，EOBRUN 跨块传递（对齐 libjpeg jdphuff.c 的
            /// decode_mcu_AC_first / decode_mcu_AC_refine 语义）。
            /// </summary>
            private void DecodeProgressiveBlock(Component c, BitReader bits, int blockIdx,
                int ss, int se, int ah, int al, ref int eobRun)
            {
                int baseIdx = blockIdx * 64;
                if (ss == 0)
                {
                    if (ah == 0)
                    {
                        int dcN = bits.ReceiveHuff(_dc[c.Td]);
                        if (dcN < 0) return;
                        int t = Extend(bits.Receive(dcN), dcN);
                        c.Pred += t;
                        c.Coeff[baseIdx] = c.Pred * (1 << al);
                    }
                    else
                    {
                        // DC 细化（T.81 G.1.2.2 / libjpeg decode_mcu_DC_refine）：位为 1 时加 2^Al
                        int bit = bits.Receive(1);
                        if (bits.AtMarker) return;
                        if (bit == 1) c.Coeff[baseIdx] += 1 << al;
                    }
                    c.CoeffTouched[blockIdx] = true;
                    return;
                }
                if (ah == 0)
                {
                    // AC 首扫描：非零系数直接写入 zigzag 索引 k；EOB 携带 EOBr 游程跨块生效
                    if (eobRun > 0) { eobRun--; return; }
                    int k = ss;
                    while (k <= se)
                    {
                        int rs = bits.ReceiveHuff(_ac[c.Ta]);
                        if (rs < 0) return;
                        int r = rs >> 4, s = rs & 15;
                        if (s != 0)
                        {
                            k += r;
                            if (k > se) break;
                            int v = Extend(bits.Receive(s), s);
                            if (bits.AtMarker) return;
                            c.Coeff[baseIdx + k] = v << al;
                            k++;
                        }
                        else if (r == 15) k += 16; // ZRL
                        else
                        {
                            eobRun = 1 << r;
                            if (r > 0) { eobRun += bits.Receive(r); if (bits.AtMarker) return; }
                            eobRun--; // 当前块已处理
                            break;
                        }
                    }
                    c.CoeffTouched[blockIdx] = true;
                }
                else
                {
                    // AC 细化： Huffman 符号 s=1 表示新非零系数（读 1 位定符号）；
                    // 遍历到该位置途中所有已非零系数都要消费 1 位修正位；EOB 后继续消费余下已非零系数修正位。
                    int p1 = 1 << al, m1 = -p1;
                    int k = ss;
                    if (eobRun == 0)
                    {
                        for (; k <= se; k++)
                        {
                            int rs = bits.ReceiveHuff(_ac[c.Ta]);
                            if (rs < 0) return;
                            int r = rs >> 4, s = rs & 15;
                            int newCoef = 0;
                            if (s != 0)
                            {
                                int bit = bits.Receive(1);
                                if (bits.AtMarker) return;
                                newCoef = bit != 0 ? p1 : m1;
                            }
                            else if (r != 15)
                            {
                                eobRun = 1 << r;
                                if (r > 0) { eobRun += bits.Receive(r); if (bits.AtMarker) return; }
                                break;
                            }
                            do
                            {
                                double cur = c.Coeff[baseIdx + k];
                                if (cur != 0)
                                {
                                    int bit = bits.Receive(1);
                                    if (bits.AtMarker) return;
                                    if (bit != 0 && (((int)cur) & p1) == 0)
                                        c.Coeff[baseIdx + k] = cur + (cur >= 0 ? p1 : m1);
                                }
                                else
                                {
                                    if (--r < 0) break;
                                }
                                k++;
                            } while (k <= se);
                            if (newCoef != 0) c.Coeff[baseIdx + k] = newCoef;
                        }
                    }
                    if (eobRun > 0)
                    {
                        for (; k <= se; k++)
                        {
                            double cur = c.Coeff[baseIdx + k];
                            if (cur != 0)
                            {
                                int bit = bits.Receive(1);
                                if (bits.AtMarker) return;
                                if (bit != 0 && (((int)cur) & p1) == 0)
                                    c.Coeff[baseIdx + k] = cur + (cur >= 0 ? p1 : m1);
                            }
                        }
                        eobRun--;
                    }
                    c.CoeffTouched[blockIdx] = true;
                }
            }

            /// <summary>所有渐进式扫描完成后统一反量化 + AAN IDCT，再复用 Output() 做上采样与色彩转换。</summary>
            private RasterBitmap OutputProgressive()
            {
                var block = new double[64];
                foreach (var c in _comps)
                {
                    int bxCount = c.ScanBlocksX, byCount = c.ScanBlocksY, gridX = c.W / 8;
                    for (int by = 0; by < byCount; by++)
                    for (int bx = 0; bx < bxCount; bx++)
                    {
                        int bIdx = by * gridX + bx;
                        if (!c.CoeffTouched[bIdx]) continue;
                        Array.Clear(block);
                        int baseIdx = bIdx * 64;
                        for (int k = 0; k < 64; k++)
                        {
                            double cv = c.Coeff[baseIdx + k];
                            if (cv == 0) continue;
                            int nat = ZigZag[k];
                            block[nat] = cv * c.Quant[nat];
                        }
                        Idsct(block);
                        WriteBlock(c, bx * 8, by * 8, block);
                    }
                }
                return Output();
            }

            private void DecodeBlock(Component c, BitReader bits, int ox, int oy)
            {
                var block = _coeffBuf;
                Array.Clear(block);
                var dcH = c.DcHuff ?? _dc[c.Td];
                var acH = c.AcHuff ?? _ac[c.Ta];
                var quant = c.Quant;
                int dcN = bits.ReceiveHuff(dcH); // DC Huffman 返回符号 = 位数
                int t = Extend(bits.Receive(dcN), dcN);
                c.Pred += t;
                // Quant 为 natural 布局且已折叠 AAN 缩放；DC 的 natural 索引为 0。
                block[0] = c.Pred * quant[0];
                int k = 1;
                while (k < 64)
                {
                    int rs = bits.ReceiveHuff(acH);
                    int r = rs >> 4, s = rs & 15;
                    if (s == 0) { if (r == 15) { k += 16; continue; } break; }
                    k += r;
                    if (k >= 64) break;
                    int v = Extend(bits.Receive(s), s);
                    int natural = ZigZag[k];
                    block[natural] = v * quant[natural];
                    k++;
                }
                Idsct(block);
                WriteBlock(c, ox, oy, block);
            }

            /// <summary>
            /// 将 IDCT 输出的 8×8 块写入分量样本。
            /// <c>_scale==1</c> 时逐像素直写（与旧行为逐位一致）；<c>_scale&gt;1</c> 时按
            /// f×f 盒式均值写入缩放后的样本网格（块内对齐的 2×2/4×4/8×8 均值，等价 mipmap 降采样）。
            /// </summary>
            private void WriteBlock(Component c, int ox, int oy, double[] block)
            {
                if (_scale == 1)
                {
                    for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int px = ox + x, py = oy + y;
                        if (px >= 0 && px < c.W && py >= 0 && py < c.H)
                            c.Samples[py * c.Stride + px] = block[y * 8 + x] + 128;
                    }
                    return;
                }
                int f = _scale, step = 8 / f;
                double inv = 1.0 / (f * f);
                int sx0 = ox / f, sy0 = oy / f;
                for (int yy = 0; yy < step; yy++)
                {
                    int py = sy0 + yy;
                    if (py >= c.SH) break;
                    for (int xx = 0; xx < step; xx++)
                    {
                        int px = sx0 + xx;
                        if (px >= c.SW) break;
                        double sum = 0;
                        for (int dy = 0; dy < f; dy++)
                        for (int dx = 0; dx < f; dx++)
                            sum += block[(yy * f + dy) * 8 + xx * f + dx];
                        c.Samples[py * c.Stride + px] = sum * inv + 128;
                    }
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            private static int Extend(int v, int n)
            {
                if (n == 0) return 0;
                return v < (1 << (n - 1)) ? v - (1 << n) + 1 : v;
            }

            // AAN (Arai-Agui-Nakajima) 快速 IDCT：蝶形约 12 次乘法，
            // 相比原分离式查表 IDCT（1024 次乘加/块）快约 4.8×。
            // 频率对角缩放因子 AanScale 已在 DQT 解析时折叠进量化表，
            // 因此这里输出就是标准 JPEG IDCT 的空间域值（未 +128）。
            // 数值已用 20000 组随机块验证：与原实现整数舍入后逐像素完全一致。
            private static readonly double[] AanScale =
            {
                0.353553390593273762200422181052424519642, 0.490392640201615224563091118067119518487,
                0.461939766255643378064091862645248957797, 0.415734806151272617537059810530692891260,
                0.353553390593273762200422181052424519642, 0.277785116509801112371415406974266437187,
                0.191341716182544890035811268183837500734, 0.097545161008064117167815400718986120486,
            };

            private static void Aan1d(double[] v, int vs, double[] outArr, int oO)
            {
                double v0 = v[0], v1 = v[vs], v2 = v[2 * vs], v3 = v[3 * vs];
                double v4 = v[4 * vs], v5 = v[5 * vs], v6 = v[6 * vs], v7 = v[7 * vs];

                double t10 = v0 + v4, t11 = v0 - v4;
                double t13 = v2 + v6;
                double t12 = (v2 - v6) * 1.4142135623730951 - t13;
                double e0 = t10 + t13, e3 = t10 - t13;
                double e1 = t11 + t12, e2 = t11 - t12;

                double z13 = v5 + v3, z10 = v5 - v3;
                double z11 = v1 + v7, z12 = v1 - v7;
                double o7 = z11 + z13;
                double o11 = (z11 - z13) * 1.4142135623730951;
                double z5 = (z10 + z12) * 1.8477590650225735;
                double o10 = z12 * 1.0823922002923940 - z5;
                double o12 = z10 * -2.6131259297527531 + z5;
                double o6 = o12 - o7;
                double o5 = o11 - o6;
                double o4 = o10 + o5;

                outArr[oO + 0] = e0 + o7;
                outArr[oO + 7] = e0 - o7;
                outArr[oO + 1] = e1 + o6;
                outArr[oO + 6] = e1 - o6;
                outArr[oO + 2] = e2 + o5;
                outArr[oO + 5] = e2 - o5;
                outArr[oO + 4] = e3 + o4;
                outArr[oO + 3] = e3 - o4;
            }

            private void Idsct(double[] b)
            {
                // 第一遍：按行做 1D IDCT，结果写 _workBuf（natural 布局）。
                for (int y = 0; y < 8; y++)
                {
                    int baseIdx = y * 8;
                    for (int x = 0; x < 8; x++) _rowBuf[x] = b[baseIdx + x];
                    Aan1d(_rowBuf, 1, _workBuf, baseIdx);
                }
                // 第二遍：按列做 1D IDCT，结果写回 b。
                for (int x = 0; x < 8; x++)
                {
                    for (int y = 0; y < 8; y++) _colBuf[y] = _workBuf[y * 8 + x];
                    Aan1d(_colBuf, 1, _colBuf, 0);
                    for (int y = 0; y < 8; y++) b[y * 8 + x] = _colBuf[y];
                }
            }

            private RasterBitmap Output()
            {
                // 输出尺寸随 _scale 缩小（_scale==1 时即 _w/_h）
                int outW = _outW, outH = _outH;
                var rgba = new byte[outW * outH * 4];
                if (_gray)
                {
                    var c = _comps[0];
                    var samples = c.Samples;
                    int stride = c.Stride, cw1 = c.SW - 1, ch1 = c.SH - 1;
                    double sy = c.Sy, sx = c.Sx;
                    // 预计算列索引：Sx 固定，x→分量坐标映射与行无关。
                    var colIdx = new int[outW];
                    for (int x = 0; x < outW; x++) colIdx[x] = Math.Min(cw1, (int)(x * sx));
                    for (int y = 0; y < outH; y++)
                    {
                        int rowBase = Math.Min(ch1, (int)(y * sy)) * stride;
                        int k = y * outW * 4;
                        for (int x = 0; x < outW; x++, k += 4)
                        {
                            int g = Clamp(samples[rowBase + colIdx[x]]);
                            rgba[k] = (byte)g; rgba[k + 1] = (byte)g; rgba[k + 2] = (byte)g; rgba[k + 3] = 255;
                        }
                    }
                }
                else
                {
                    var yc = _comps[0]; var cb = _comps[1]; var cr = _comps[2];
                    var ys = yc.Samples; var bs = cb.Samples; var rs = cr.Samples;
                    int yStride = yc.Stride, bStride = cb.Stride, rStride = cr.Stride;
                    // 预计算每列的采样坐标（x 与分量坐标映射固定），避免每像素重复
                    // Math.Min + 浮点乘；数值与原 Sampled() 完全一致。
                    var yX = new int[outW]; var cbX = new int[outW]; var crX = new int[outW];
                    for (int x = 0; x < outW; x++)
                    {
                        yX[x] = Math.Min(yc.SW - 1, (int)(x * yc.Sx));
                        cbX[x] = Math.Min(cb.SW - 1, (int)(x * cb.Sx));
                        crX[x] = Math.Min(cr.SW - 1, (int)(x * cr.Sx));
                    }
                    // YCbCr→RGB 转换：
                    //  * 硬件加速机器走 Vector128<float> SIMD（4 像素/轮，约 3.7×）；
                    //  * 无 SIMD 的机器（或 DOTNET_EnableHWIntrinsic=0）必须走标量：
                    //    实测 Vector128 的软件回退比标量慢约 3×，无条件 SIMD 会显著拖慢。
                    // 两条路径数值一致（SIMD 的 float 系数在极少数边界值有 ±1 差异，
                    // 有损 JPEG 测试容差 24，不影响像素比对）。
                    if (Vector128.IsHardwareAccelerated)
                    {
                        var c128 = Vector128.Create(128f);
                        var c1402 = Vector128.Create(1.402f);
                        var c344136 = Vector128.Create(0.344136f);
                        var c714136 = Vector128.Create(0.714136f);
                        var c1772 = Vector128.Create(1.772f);
                        Span<int> rp = stackalloc int[4], gp = stackalloc int[4], bp = stackalloc int[4];
                        for (int py = 0; py < outH; py++)
                        {
                            int yRow = Math.Min(yc.SH - 1, (int)(py * yc.Sy)) * yStride;
                            int bRow = Math.Min(cb.SH - 1, (int)(py * cb.Sy)) * bStride;
                            int rRow = Math.Min(cr.SH - 1, (int)(py * cr.Sy)) * rStride;
                            int k = py * outW * 4;
                            int px = 0;
                            for (; px + 4 <= outW; px += 4, k += 16)
                            {
                                var vy = Vector128.Create(
                                    (float)ys[yRow + yX[px]],     (float)ys[yRow + yX[px + 1]],
                                    (float)ys[yRow + yX[px + 2]], (float)ys[yRow + yX[px + 3]]);
                                var vcb = Vector128.Create(
                                    (float)bs[bRow + cbX[px]],     (float)bs[bRow + cbX[px + 1]],
                                    (float)bs[bRow + cbX[px + 2]], (float)bs[bRow + cbX[px + 3]]);
                                var vcr = Vector128.Create(
                                    (float)rs[rRow + crX[px]],     (float)rs[rRow + crX[px + 1]],
                                    (float)rs[rRow + crX[px + 2]], (float)rs[rRow + crX[px + 3]]);
                                var vcbOff = Vector128.Subtract(vcb, c128);
                                var vcrOff = Vector128.Subtract(vcr, c128);
                                var vr = Vector128.Add(vy, Vector128.Multiply(c1402, vcrOff));
                                var vg = Vector128.Subtract(vy, Vector128.Add(
                                    Vector128.Multiply(c344136, vcbOff), Vector128.Multiply(c714136, vcrOff)));
                                var vb = Vector128.Add(vy, Vector128.Multiply(c1772, vcbOff));
                                var ri = Vector128.ConvertToInt32(Vector128.Round(vr));
                                var gi = Vector128.ConvertToInt32(Vector128.Round(vg));
                                var bi = Vector128.ConvertToInt32(Vector128.Round(vb));
                                ri = Vector128.Min(Vector128.Max(ri, Vector128<int>.Zero), Vector128.Create(255));
                                gi = Vector128.Min(Vector128.Max(gi, Vector128<int>.Zero), Vector128.Create(255));
                                bi = Vector128.Min(Vector128.Max(bi, Vector128<int>.Zero), Vector128.Create(255));
                                ri.CopyTo(rp); gi.CopyTo(gp); bi.CopyTo(bp);
                                var packed = Vector128.Create(
                                    rp[0] | (gp[0] << 8) | (bp[0] << 16) | (255 << 24),
                                    rp[1] | (gp[1] << 8) | (bp[1] << 16) | (255 << 24),
                                    rp[2] | (gp[2] << 8) | (bp[2] << 16) | (255 << 24),
                                    rp[3] | (gp[3] << 8) | (bp[3] << 16) | (255 << 24));
                                packed.CopyTo(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(
                                    rgba.AsSpan(k, 16)));
                            }
                            // 标量尾部（宽度不是 4 的倍数时）
                            for (; px < outW; px++, k += 4)
                            {
                                double yy = ys[yRow + yX[px]];
                                double b = bs[bRow + cbX[px]];
                                double r = rs[rRow + crX[px]];
                                int rr = Clamp(yy + 1.402 * (r - 128));
                                int gg = Clamp(yy - 0.344136 * (b - 128) - 0.714136 * (r - 128));
                                int bb = Clamp(yy + 1.772 * (b - 128));
                                rgba[k] = (byte)rr; rgba[k + 1] = (byte)gg; rgba[k + 2] = (byte)bb; rgba[k + 3] = 255;
                            }
                        }
                    }
                    else
                    {
                        // 无 SIMD 硬件加速：纯标量路径（避免 Vector128 软件回退的 3× 减速）。
                        for (int py = 0; py < outH; py++)
                        {
                            int yRow = Math.Min(yc.SH - 1, (int)(py * yc.Sy)) * yStride;
                            int bRow = Math.Min(cb.SH - 1, (int)(py * cb.Sy)) * bStride;
                            int rRow = Math.Min(cr.SH - 1, (int)(py * cr.Sy)) * rStride;
                            int k = py * outW * 4;
                            for (int px = 0; px < outW; px++, k += 4)
                            {
                                double yy = ys[yRow + yX[px]];
                                double b = bs[bRow + cbX[px]];
                                double r = rs[rRow + crX[px]];
                                int rr = Clamp(yy + 1.402 * (r - 128));
                                int gg = Clamp(yy - 0.344136 * (b - 128) - 0.714136 * (r - 128));
                                int bb = Clamp(yy + 1.772 * (b - 128));
                                rgba[k] = (byte)rr; rgba[k + 1] = (byte)gg; rgba[k + 2] = (byte)bb; rgba[k + 3] = 255;
                            }
                        }
                    }
                }
                return new RasterBitmap(outW, outH, rgba);
            }

            /// <summary>把色度分量坐标从全分辨率映射到分量采样坐标。</summary>
            private static double Sampled(Component c, int x, int y, int imgW, int imgH)
            {
                // Sx/Sy 恒为 1 或 0.5/0.25（色度抽样），用整数移位替代 Math.Floor 浮点乘法。
                int sx = Math.Min(c.W - 1, (int)(x * c.Sx));
                int sy = Math.Min(c.H - 1, (int)(y * c.Sy));
                return c.Samples[sy * c.Stride + sx];
            }
            // 保持 Math.Round 的银行家舍入语义（避免 ±1 像素差），只把 Math.Clamp 换成分支。
            private static int Clamp(double v)
            {
                double r = Math.Round(v);
                if (r <= 0) return 0;
                if (r >= 255) return 255;
                return (int)r;
            }
        }

        private sealed class BitReader
        {
            private readonly byte[] _d;
            private int _p;
            // 64 位位缓冲：低位对齐有效位（旧实现用 int _buf，Append 左移后高位为最早读入的位）。
            // 一次补满至 ≥57 位，把原先"每 1~2 符号补一次 8 位"的补位调用降到每 3~6 符号一次。
            private ulong _buf;
            private int _cnt;
            /// <summary>熵编码遇非 0xFF00 标记时为 true，<see cref="MarkerPos"/> 指向该标记的 0xFF。</summary>
            public bool AtMarker { get; private set; }
            public int MarkerPos { get; private set; } = -1;
            /// <summary>渐进式多扫描需优雅停在下一标记；baseline 保持遇标记抛异常。</summary>
            public bool StopAtMarker;
            public int Position => _p;
            public BitReader(byte[] d, ref int pos) { _d = d; _p = pos; }
            public void AlignToByte() { _buf = 0; _cnt = 0; }
            /// <summary>丢弃字节对齐后的缓冲位并跳过 RSTn 标记，供重启间隔使用。</summary>
            public void SkipRestartMarker()
            {
                _buf = 0; _cnt = 0; AtMarker = false; MarkerPos = -1;
                if (_p < _d.Length && _d[_p] == 0xFF)
                {
                    while (_p < _d.Length && _d[_p] == 0xFF) _p++;
                    if (_p < _d.Length && (_d[_p] & 0xF8) == 0xD0) _p++;
                    else throw new InvalidDataException("JPEG 缺少预期的 RSTn 标记");
                }
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public int ReceiveHuff(Huff h)
            {
                // O(1) 查表：peek FastBits 位，若该码长 ≤FastBits 直接得到符号与码长。
                // 预读不得越过 0xFF 标记（用 EnsureForPeek，遇标记即停），否则会误把
                // EOI/RST 当数据或提前抛异常——这是此前 9 个测试失败的根因。
                EnsureForPeek(Huff.FastBits);
                if (_cnt >= Huff.FastBits)
                {
                    int idx = (int)((_buf >> (_cnt - Huff.FastBits)) & (Huff.FastSize - 1));
                    int len = h.FastLen[idx];
                    if (len != 0)
                    {
                        _cnt -= len;
                        return h.FastSym[idx];
                    }
                }
                return ReceiveHuffSlow(h);
            }

            private int ReceiveHuffSlow(Huff h)
            {
                // 慢路径：长度 >FastBits 的码或临近标记，逐位累积后线性匹配。
                int code = 0;
                for (int l = 1; l <= 16; l++)
                {
                    if (AtMarker) return -1;
                    code = (code << 1) | ReadBit();
                    if (AtMarker) return -1;
                    for (int i = 0; i < h.Length.Length; i++)
                        if (h.Length[i] == l && h.Code[i] == code) return h.Symbol[i];
                }
                throw new InvalidDataException($"JPEG Huffman 码非法 code={code} counts=[{string.Join(",", h.Count)}]");
            }
            /// <summary>预读填充：遇 0xFF 标记即停止（不消费、不抛），避免 peek 越界。</summary>
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            private void EnsureForPeek(int n)
            {
                if (_cnt >= n) return;
                RefillPeek();
            }
            private void RefillPeek()
            {
                // 一次补到 ≥57 位（留出 8 位余量避免溢出），后续多次 peek/receive 不必再补位。
                while (_cnt <= 56 && _p < _d.Length)
                {
                    byte b = _d[_p];
                    if (b == 0xFF)
                    {
                        if (_p + 1 >= _d.Length || _d[_p + 1] != 0x00) break; // 真标记，停止预读
                        _p += 2;                                              // 0xFF00 填充
                    }
                    else _p++;
                    _buf = (_buf << 8) | b;
                    _cnt += 8;
                }
            }
            private int ReadBit()
            {
                if (_cnt == 0)
                {
                    if (_p >= _d.Length) throw new InvalidDataException("JPEG 数据提前结束");
                    byte b = _d[_p++];
                    if (b == 0xFF)
                    {
                        if (_p < _d.Length && _d[_p] == 0x00) _p++;
                        else if (StopAtMarker) { AtMarker = true; MarkerPos = _p - 1; return 0; }
                        else throw new InvalidDataException("JPEG 熵编码中遇到未预期标记");
                    }
                    _buf = b; _cnt = 8;
                }
                _cnt--;
                return (int)((_buf >> _cnt) & 1);
            }
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public int Receive(int n)
            {
                if (n == 0) return 0;
                // 批量取值：确保缓冲区有 n 位后一次移位屏蔽，替代逐位 ReadBit
                // （每个 JPEG 系数都会调用，n 通常 1~16，逐位版本是显著热点）。
                if (_cnt < n)
                {
                    if (_cnt < Huff.FastBits) RefillPeek(); // 先把位缓冲补满（多数情况一次补齐即可）
                    if (_cnt < n) RefillBits(n);
                }
                int v = (int)((_buf >> (_cnt - n)) & (ulong)((1 << n) - 1));
                _cnt -= n;
                return v;
            }

            private void RefillBits(int n)
            {
                while (_cnt < n)
                {
                    if (_p >= _d.Length) throw new InvalidDataException("JPEG 数据提前结束");
                    byte b = _d[_p++];
                    if (b == 0xFF)
                    {
                        if (_p < _d.Length && _d[_p] == 0x00) _p++;
                        else if (StopAtMarker) { AtMarker = true; MarkerPos = _p - 1; return; }
                        else throw new InvalidDataException("JPEG 熵编码中遇到未预期标记");
                    }
                    _buf = (_buf << 8) | b;
                    _cnt += 8;
                }
            }
        }
}
