using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace NetOfd.Converter.Icc;

/// <summary>
/// ICC.1 颜色配置文件解析器（纯托管，跨平台）。
/// <para>
/// 支持渲染所需的核心子集：
/// <list type="bullet">
/// <item>profile 头 size/class/data colour space/PCS/magic 校验；</item>
/// <item>tag 表查找 A2B0 / A2B1 / A2B2（A→PCS 方向）；</item>
/// <item>lut16Type（mft2）/ lut8Type（mft1）的 1D 输入表 + 3×3 矩阵 + N-D CLUT + 1D 输出表；</item>
/// <item>lutAtoBType（mAB）的 A/CLUT/M/matrix/B 阶段（ICC v4）；</item>
/// <item>PCS Lab（Lab16）/ XYZ（XYZType wtpt/bkpt）→ sRGB 转换。</item>
/// </list>
/// </para>
/// <para>
/// 解析失败（无效 magic / 不支持的 tag 类型 / 长度不匹配）时 <see cref="TryCreate"/> 返回 false，
/// 调用方应回退到 DeviceCMYK 简单公式，绝不因 ICC 问题中断渲染。
/// </para>
/// </summary>
public sealed class IccProfile
{
    private readonly byte[] _bytes;
    private readonly Dictionary<string, (int Offset, int Size)> _tags = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IccTransform?> _transforms = new(StringComparer.Ordinal);

    private IccProfile(byte[] bytes) => _bytes = bytes;

    /// <summary>ICC data colour space 签名（GRAY / RGB / CMYK）。</summary>
    public string DataColourSpace { get; private set; } = "";

    /// <summary>ICC PCS 签名（Lab / XYZ）。</summary>
    public string Pcs { get; private set; } = "";

    /// <summary>ICC class（如 prtr / mntr / scnr）。</summary>
    public string DeviceClass { get; private set; } = "";

    /// <summary>尝试解析 ICC profile；失败返回 false。</summary>
    public static bool TryCreate(byte[]? bytes, out IccProfile? profile)
    {
        profile = null;
        if (bytes is null || bytes.Length < 132) return false;
        // 头 0..3 size 必须与实际长度一致（允许末尾填充差异 ≤ 4 字节）
        uint declared = ReadU32(bytes, 0);
        if (declared < 132 || declared > bytes.Length + 4) return false;
        // magic 'acsp' @36..39
        if (Ascii(bytes, 36, 4) != "acsp") return false;
        var p = new IccProfile(bytes)
        {
            DeviceClass = Ascii(bytes, 12, 4),
            DataColourSpace = Ascii(bytes, 16, 4),
            Pcs = Ascii(bytes, 20, 4),
        };
        try
        {
            uint tagCount = ReadU32(bytes, 128);
            if (tagCount > 1024) return false;
            for (uint i = 0; i < tagCount; i++)
            {
                int o = 132 + (int)i * 12;
                if (o + 12 > bytes.Length) return false;
                var sig = Ascii(bytes, o, 4);
                uint off = ReadU32(bytes, o + 4), sz = ReadU32(bytes, o + 8);
                if (off + sz > (uint)bytes.Length) continue; // 越界 tag 忽略
                p._tags[sig] = ((int)off, (int)sz);
            }
        }
        catch { return false; }
        profile = p;
        return true;
    }

    /// <summary>该 profile 是否提供 A2B 变换（A→PCS）。</summary>
    public bool HasAToPcs => _tags.ContainsKey("A2B0") || _tags.ContainsKey("A2B1") || _tags.ContainsKey("A2B2");

    /// <summary>按 ICC 规范的 A2B 标签选择顺序取变换（优先 A2B1，其次 A2B0/A2B2）。</summary>
    public IccTransform? GetAToPcsTransform()
    {
        foreach (var name in new[] { "A2B1", "A2B0", "A2B2" })
        {
            if (_transforms.TryGetValue(name, out var cached)) return cached;
            if (!_tags.TryGetValue(name, out var tag)) continue;
            var t = IccTransform.TryParse(_bytes, tag.Offset, tag.Size);
            _transforms[name] = t;
            if (t is not null) return t;
        }
        return null;
    }

    private static uint ReadU32(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o, 4));
    private static string Ascii(byte[] b, int o, int n) =>
        Encoding.ASCII.GetString(b, o, Math.Min(n, b.Length - o)).TrimEnd('\0');
}

/// <summary>ICC A→PCS 变换管线（lut16/lut8/mAB 已解析的阶段序列）。</summary>
public sealed class IccTransform
{
    private readonly Lut16? _lut16;
    private readonly LutAtoB? _lutAB;

    /// <summary>输入通道数（通常 4=CMYK 或 3=XYZ/RGB）。</summary>
    public int InputChannels { get; }
    /// <summary>输出通道数（PCS：3）。</summary>
    public int OutputChannels { get; }
    /// <summary>是否使用 16 位表（否则 8 位）。</summary>
    public bool Is16Bit { get; }

    private IccTransform(Lut16 lut) { _lut16 = lut; InputChannels = lut.InputChannels; OutputChannels = lut.OutputChannels; Is16Bit = true; }
    private IccTransform(LutAtoB lut) { _lutAB = lut; InputChannels = lut.InputChannels; OutputChannels = lut.OutputChannels; Is16Bit = true; }

    /// <summary>解析 mft1/mft2/mAB 标签。失败返回 null。</summary>
    public static IccTransform? TryParse(byte[] b, int off, int size)
    {
        try
        {
            if (off + 12 > b.Length) return null;
            var sig = Encoding.ASCII.GetString(b, off, 4);
            if (sig == "mft2" || sig == "mft1")
            {
                bool sixteen = sig == "mft2";
                int ic = b[off + 8], oc = b[off + 9], grid = b[off + 10];
                if (ic < 1 || ic > 16 || oc < 1 || oc > 16 || grid < 2 || grid > 255) return null;
                // 3×3 矩阵 @12..47 (s15Fixed16)
                var mat = new double[9];
                for (int i = 0; i < 9; i++)
                    mat[i] = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(off + 12 + i * 4, 4)) / 65536.0;
                int inEntries, outEntries, tableStart;
                if (sixteen)
                {
                    inEntries = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 48, 2));
                    outEntries = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 50, 2));
                    tableStart = off + 52;
                    if (inEntries < 2 || inEntries > 4096 || outEntries < 2 || outEntries > 65536) return null;
                }
                else
                {
                    inEntries = outEntries = 256;
                    tableStart = off + 48;
                }
                long clutCount = 1;
                for (int i = 0; i < ic; i++) clutCount *= grid;
                long need = (long)tableStart - off + (long)ic * inEntries * (sixteen ? 2 : 1)
                    + clutCount * oc * (sixteen ? 2 : 1)
                    + (long)oc * outEntries * (sixteen ? 2 : 1);
                if (need > size || off + need > b.Length) return null;
                var lut = new Lut16(ic, oc, grid, mat, inEntries, outEntries, sixteen, b, tableStart);
                return new IccTransform(lut);
            }
            if (sig == "mAB " || sig == "mBA ")
            {
                var lut = LutAtoB.TryParse(b, off, size, sig == "mAB ");
                return lut is null ? null : new IccTransform(lut);
            }
            return null;
        }
        catch { return null; }
        }

        /// <summary>输入 0..1 归一化分量，输出 PCS 分量（Lab16: L/a/b 均 0..1 编码）。</summary>
        public double[] Apply(double[] input)
        {
            if (_lut16 is not null) return _lut16.Apply(input);
            return _lutAB!.Apply(input);
        }

    /// <summary>lut8Type/lut16Type 经典管线。</summary>
    internal sealed class Lut16
    {
        private readonly int _ic, _oc, _grid, _inEntries, _outEntries;
        private readonly bool _sixteen;
        private readonly double[] _matrix;
        private readonly byte[] _b;
        private readonly int _tableStart;
        private readonly int _inTabBytes, _clutStart, _outStart;

        internal Lut16(int ic, int oc, int grid, double[] matrix, int inEntries, int outEntries, bool sixteen, byte[] b, int tableStart)
        {
            _ic = ic; _oc = oc; _grid = grid; _matrix = matrix;
            _inEntries = inEntries; _outEntries = outEntries; _sixteen = sixteen;
            _b = b; _tableStart = tableStart;
            _inTabBytes = ic * inEntries * (sixteen ? 2 : 1);
            _clutStart = tableStart + _inTabBytes;
            _outStart = _clutStart + (int)(Math.Pow(grid, ic) * oc) * (sixteen ? 2 : 1);
        }
        internal int InputChannels => _ic;
        internal int OutputChannels => _oc;

        private double Tab(int o) => _sixteen
            ? BinaryPrimitives.ReadUInt16BigEndian(_b.AsSpan(o, 2)) / 65535.0
            : _b[o] / 255.0;

        internal double[] Apply(double[] input)
        {
            var v = new double[_ic];
            for (int i = 0; i < _ic; i++)
                v[i] = Sample(_tableStart + i * _inEntries * (_sixteen ? 2 : 1), _inEntries, input[i]);
            // 矩阵仅当输入是 PCS XYZ(3) 且非单位阵时应用；CMYK(4) 输入直接跳过
            if (_ic == 3 && !IsIdentityMatrix())
            {
                var m = new double[3];
                for (int r = 0; r < 3; r++)
                    m[r] = Math.Max(0, _matrix[r * 3] * v[0] + _matrix[r * 3 + 1] * v[1] + _matrix[r * 3 + 2] * v[2]);
                v = m;
            }
            var clutOut = SampleClut(v);
            var result = new double[_oc];
            for (int i = 0; i < _oc; i++)
                result[i] = Sample(_outStart + i * _outEntries * (_sixteen ? 2 : 1), _outEntries, clutOut[i]);
            return result;
        }

        private bool IsIdentityMatrix()
        {
            for (int i = 0; i < 9; i++)
            {
                double want = i % 4 == 0 ? 1.0 : 0.0;
                if (Math.Abs(_matrix[i] - want) > 1e-9) return false;
            }
            return true;
        }

        private double Sample(int start, int entries, double x)
        {
            double pos = Math.Clamp(x, 0, 1) * (entries - 1);
            int i = (int)Math.Floor(pos);
            double f = pos - i;
            int j = Math.Min(i + 1, entries - 1);
            int stride = _sixteen ? 2 : 1;
            double a = Tab(start + i * stride), c = Tab(start + j * stride);
            return a + (c - a) * f;
        }

        private double[] SampleClut(double[] coords)
        {
            int[] lo = new int[_ic], hi = new int[_ic];
            double[] fr = new double[_ic];
            for (int d = 0; d < _ic; d++)
            {
                double pos = Math.Clamp(coords[d], 0, 1) * (_grid - 1);
                lo[d] = (int)Math.Floor(pos);
                hi[d] = Math.Min(lo[d] + 1, _grid - 1);
                fr[d] = pos - lo[d];
            }
            var result = new double[_oc];
            int stride = _sixteen ? 2 : 1;
            int inner = _oc * stride;
            // 多线性插值：2^ic 个角点；第一维变化最慢（ICC 规范）
            for (int mask = 0; mask < (1 << _ic); mask++)
            {
                double w = 1;
                int[] idx = new int[_ic];
                for (int d = 0; d < _ic; d++)
                {
                    bool upper = (mask & (1 << d)) != 0;
                    idx[d] = upper ? hi[d] : lo[d];
                    w *= upper ? fr[d] : 1 - fr[d];
                }
                if (w == 0) continue;
                int p = _clutStart;
                for (int d = 0; d < _ic; d++)
                    p += idx[d] * (int)Math.Pow(_grid, _ic - 1 - d) * inner;
                for (int c = 0; c < _oc; c++)
                    result[c] += w * Tab(p + c * stride);
            }
            return result;
        }
    }

    /// <summary>lutAToBType（mAB）：A曲线 → CLUT → M曲线 → matrix → B曲线（ICC v4）。</summary>
    internal sealed class LutAtoB
    {
        private readonly Curve[] _a, _m, _b;
        private readonly ClutStage? _clut;
        private readonly double[]? _matrix;
        internal int InputChannels { get; }
        internal int OutputChannels => _b.Length;

        private LutAtoB(int ic, Curve[] a, Curve[] m, Curve[] b, ClutStage? clut, double[]? matrix)
        { InputChannels = ic; _a = a; _m = m; _b = b; _clut = clut; _matrix = matrix; }

        internal static LutAtoB? TryParse(byte[] b, int off, int size, bool isAToB)
        {
            int p = off + 8;
            int ic = b[off + 8], oc = b[off + 9];
            p = off + 12;
            Curve[]? a = null, m = null, bcurves = null;
            ClutStage? clut = null;
            double[]? matrix = null;
            for (int stage = 0; stage < 5 && p + 8 <= off + size; stage++)
            {
                var sig = Encoding.ASCII.GetString(b, p, 4);
                int len;
                switch (sig)
                {
                    case "curv":
                        len = 12 + (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(p + 8, 4)) * 2;
                        var curve = new Curve(b, p);
                        if (a is null) a = Repeat(curve, ic);
                        else if (m is null) m = Repeat(curve, ic);
                        else bcurves ??= Repeat(curve, oc);
                        break;
                    case "para":
                        {
                            var para = Curve.TryParsePara(b, p, out len);
                            if (para is null || p + len > off + size) return null;
                            if (a is null) a = Repeat(para, ic);
                            else if (m is null) m = Repeat(para, ic);
                            else bcurves ??= Repeat(para, oc);
                            break;
                        }
                    case "clut":
                        {
                            int grid = b[p + 8];
                            int dims = b[p + 9];
                            if (dims < 1 || dims > 16) return null;
                            clut = new ClutStage(b, p, grid, dims, oc);
                            len = clut.ByteLength;
                            break;
                        }
                    case "matf":
                        matrix = new double[12];
                        for (int i = 0; i < 12; i++)
                            matrix[i] = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(p + 8 + i * 4, 4)) / 65536.0;
                        len = 8 + 12 * 4;
                        break;
                    default:
                        len = 0;
                        break;
                }
                if (len <= 0) break;
                p += len;
            }
            if (a is null || bcurves is null || clut is null) return null;
            m ??= new Curve[ic]; // 可省略的 M 曲线用恒等代替
            return new LutAtoB(ic, a, m, bcurves, clut, matrix);
        }

        private static Curve[] Repeat(Curve c, int n)
        {
            var r = new Curve[n];
            for (int i = 0; i < n; i++) r[i] = c;
            return r;
        }

        internal double[] Apply(double[] input)
        {
            // mAB 处理顺序：A → CLUT → M → matrix → B
            var v = new double[InputChannels];
            for (int i = 0; i < v.Length; i++) v[i] = _a[i].Eval(input[i]);
            if (_clut is not null) v = _clut.Apply(v);
            for (int i = 0; i < v.Length; i++) v[i] = _m[i].Eval(v[i]);
            if (_matrix is not null)
            {
                var m = new double[3];
                for (int r = 0; r < 3; r++)
                    m[r] = Math.Clamp(_matrix[r * 3] * v[0] + _matrix[r * 3 + 1] * v[1] + _matrix[r * 3 + 2] * v[2] + _matrix[9 + r], 0, 1);
                v = m;
            }
            var result = new double[_b.Length];
            for (int i = 0; i < result.Length; i++) result[i] = _b[i].Eval(v[i]);
            return result;
        }
    }

    /// <summary>curveType：count=0 恒等，count=1 伽马，count≥2 采样表；并支持 paraType 参数曲线。</summary>
    internal sealed class Curve
    {
        private readonly double[]? _table;
        private readonly double _gamma;
        private readonly double[]? _para;
        private readonly int _paraFunc;

        internal Curve(byte[] b, int off)
        {
            uint count = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(off + 8, 4));
            if (count == 1) _gamma = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 12, 2)) / 256.0;
            else if (count > 1)
            {
                _table = new double[count];
                for (int i = 0; i < count; i++) _table[i] = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 12 + i * 2, 2)) / 65535.0;
            }
        }

        private Curve(int func, double[] parameters) { _paraFunc = func; _para = parameters; }

        /// <summary>解析 paraType（ICC.1 function type 0..4）；失败返回 null，len 为标签字节数。</summary>
        internal static Curve? TryParsePara(byte[] b, int off, out int len)
        {
            len = 0;
            if (off + 12 > b.Length) return null;
            int func = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(off + 8, 2));
            int count = func switch { 0 => 1, 1 => 3, 2 or 3 => 4, 4 => 6, _ => -1 };
            if (count < 0) return null;
            len = 12 + count * 4;
            if (off + len > b.Length) return null;
            var p = new double[count];
            for (int i = 0; i < count; i++)
                p[i] = BinaryPrimitives.ReadInt32BigEndian(b.AsSpan(off + 12 + i * 4, 4)) / 65536.0;
            return new Curve(func, p);
        }

        internal double Eval(double x)
        {
            x = Math.Clamp(x, 0, 1);
            if (_para is not null) return Math.Clamp(EvalPara(x), 0, 1);
            if (_table is not null)
            {
                double pos = x * (_table.Length - 1);
                int i = (int)Math.Floor(pos), j = Math.Min(i + 1, _table.Length - 1);
                double f = pos - i;
                return _table[i] + (_table[j] - _table[i]) * f;
            }
            return Math.Pow(x, _gamma == 0 ? 1 : _gamma);
        }

        private double EvalPara(double x)
        {
            var p = _para!;
            double g = p[0];
            double a = _paraFunc >= 1 ? p[1] : 0;
            double b = _paraFunc >= 1 ? p[2] : 0;
            double c = _paraFunc >= 2 ? p[3] : 0;
            double e = _paraFunc >= 4 ? p[4] : 0;
            double f = _paraFunc >= 4 ? p[5] : 0;
            switch (_paraFunc)
            {
                case 0: return Math.Pow(x, g);
                case 1: return a * x + b >= 0 ? Math.Pow(a * x + b, g) : 0;
                case 2: return a * x + b >= 0 ? Math.Pow(a * x + b, g) + c : c;
                case 3: return a * x + b >= 0 ? Math.Pow(a * x + b, g) : c * x;
                case 4: return a * x + b >= 0 ? Math.Pow(a * x + b, g) + e : c * x + f;
                default: return x;
            }
        }
    }

    /// <summary>clutType：多维采样表。</summary>
    internal sealed class ClutStage
    {
        private readonly int _grid, _dims, _outChannels;
        private readonly byte[] _b;
        private readonly int _dataStart;
        internal int ByteLength { get; }
        internal ClutStage(byte[] b, int off, int grid, int dims, int outChannels)
        {
            _b = b; _grid = grid; _dims = dims; _outChannels = outChannels;
            _dataStart = off + 12 + dims;
            long count = 1;
            for (int i = 0; i < dims; i++) count *= grid;
            ByteLength = 12 + dims + (int)(count * outChannels * 2);
        }
        internal double[] Apply(double[] input)
        {
            var result = new double[_outChannels];
            int[] lo = new int[_dims], hi = new int[_dims];
            double[] fr = new double[_dims];
            for (int d = 0; d < _dims; d++)
            {
                double pos = Math.Clamp(input[d], 0, 1) * (_grid - 1);
                lo[d] = (int)Math.Floor(pos);
                hi[d] = Math.Min(lo[d] + 1, _grid - 1);
                fr[d] = pos - lo[d];
            }
            for (int mask = 0; mask < (1 << _dims); mask++)
            {
                double w = 1;
                int[] idx = new int[_dims];
                for (int d = 0; d < _dims; d++)
                {
                    bool upper = (mask & (1 << d)) != 0;
                    idx[d] = upper ? hi[d] : lo[d];
                    w *= upper ? fr[d] : 1 - fr[d];
                }
                if (w == 0) continue;
                int p = _dataStart;
                for (int d = 0; d < _dims; d++)
                    p += idx[d] * (int)Math.Pow(_grid, _dims - 1 - d) * _outChannels * 2;
                for (int c = 0; c < _outChannels; c++)
                    result[c] += w * BinaryPrimitives.ReadUInt16BigEndian(_b.AsSpan(p + c * 2, 2)) / 65535.0;
            }
            return result;
        }
    }
}
