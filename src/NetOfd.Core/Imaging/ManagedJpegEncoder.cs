using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using NetOfd.Core.Rendering;

namespace NetOfd.Core.Imaging;

/// <summary>
/// 纯托管 baseline JPEG 编码器（零 SkiaSharp / 零 System.Drawing / 零第三方库）。
/// <para>JFIF APP0 + 标准量化/霍夫曼表 + 8×8 FDCT + 4:2:0 色度下采样；
/// 输出标准 baseline JPEG，质量通过缩放量化表控制。</para>
/// </summary>
public static class ManagedJpegEncoder
{
    private static readonly byte[] QL = {
        16,11,10,16,24,40,51,61, 12,12,14,19,26,58,60,55,
        14,13,16,24,40,57,69,56, 14,17,22,29,51,87,80,62,
        18,22,37,56,68,109,103,77, 24,35,55,64,81,104,113,92,
        49,64,78,87,103,121,120,101, 72,92,95,98,112,100,103,99,
    };
    private static readonly byte[] QC = {
        17,18,24,47,99,99,99,99, 18,21,26,66,99,99,99,99,
        24,26,56,99,99,99,99,99, 47,66,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99,
        99,99,99,99,99,99,99,99, 99,99,99,99,99,99,99,99,
    };
    // zigzag 顺序：第 n 项 = 该 zigzag 位置对应的自然序索引
    private static readonly byte[] Zigzag = {
         0, 1, 8,16, 9, 2, 3,10, 17,24,32,25,18,11, 4, 5,
12,19,26,33,40,48,41,34,
        27,20,13, 6, 7,14,21,28, 35,42,49,56,57,50,43,36, 29,22,15,23,30,37,44,51,
        58,59,52,45,38,31,39,46, 53,60,61,54,47,55,62,63,
    };

    /// <summary>把 RGBA 位图编码为 JPEG（质量 0..1）。</summary>
    public static byte[] Encode(RasterBitmap bitmap, double quality = 0.9)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        if (bitmap.Width <= 0 || bitmap.Height <= 0) throw new ArgumentException("位图尺寸无效", nameof(bitmap));
        quality = Math.Clamp(quality, 0.01, 1.0);
        int scale = quality < 0.5 ? (int)(50.0 / quality) : (int)(200 - quality * 100);
        scale = Math.Clamp(scale, 1, 255);

        using var ms = new MemoryStream();
        Marker(ms, 0xD8);
        Marker(ms, 0xE0); U16(ms, 16);
        ms.Write("JFIF\0"u8);
        ms.WriteByte(1); ms.WriteByte(1); ms.WriteByte(0);
        U16(ms, 1); U16(ms, 1); ms.WriteByte(0); ms.WriteByte(0);

        Marker(ms, 0xDB); U16(ms, 2 * 65 + 2);
        Quant(ms, 0x00, QL, scale); Quant(ms, 0x01, QC, scale);

        Marker(ms, 0xC0); U16(ms, 17);
        ms.WriteByte(8); U16(ms, bitmap.Height); U16(ms, bitmap.Width); ms.WriteByte(3);
        ms.WriteByte(1); ms.WriteByte(0x22); ms.WriteByte(0);
        ms.WriteByte(2); ms.WriteByte(0x11); ms.WriteByte(1);
        ms.WriteByte(3); ms.WriteByte(0x11); ms.WriteByte(1);

        Huff.WriteTables(ms);

        Marker(ms, 0xDA); U16(ms, 12);
        ms.WriteByte(3);
        ms.WriteByte(1); ms.WriteByte(0x00);
        ms.WriteByte(2); ms.WriteByte(0x11);
        ms.WriteByte(3); ms.WriteByte(0x11);
        ms.WriteByte(0); ms.WriteByte(63); ms.WriteByte(0);

        int w = bitmap.Width, h = bitmap.Height;
        var yPlane = new byte[w * h];
        int cw = (w + 1) / 2, ch = (h + 1) / 2;
        var cbPlane = new byte[cw * ch];
        var crPlane = new byte[cw * ch];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = (y * w + x) * 4;
                int r = bitmap.Pixels[p], g = bitmap.Pixels[p + 1], b = bitmap.Pixels[p + 2];
                yPlane[y * w + x] = (byte)Clamp(0.299 * r + 0.587 * g + 0.114 * b);
                int ci = (y / 2) * cw + x / 2;
                cbPlane[ci] = (byte)Clamp(128 - 0.168736 * r - 0.331264 * g + 0.5 * b);
                crPlane[ci] = (byte)Clamp(128 + 0.5 * r - 0.418688 * g - 0.081312 * b);
            }
        var writer = new BitWriter(ms);
        var prev = new int[3];
        for (int my = 0; my < h; my += 16)
            for (int mx = 0; mx < w; mx += 16)
            {
                for (int by = 0; by < 2; by++)
                    for (int bx = 0; bx < 2; bx++)
                        Block(writer, yPlane, w, h, mx + bx * 8, my + by * 8, QL, scale,
                            Huff.DcL, Huff.AcL, prev, 0);
                Block(writer, cbPlane, cw, ch, mx / 2, my / 2, QC, scale,
                    Huff.DcC, Huff.ACC, prev, 1);
                Block(writer, crPlane, cw, ch, mx / 2, my / 2, QC, scale,
                    Huff.DcC, Huff.ACC, prev, 2);
            }
        writer.Flush();
        Marker(ms, 0xD9);
        return ms.ToArray();
    }

    private static int Clamp(double v) => Math.Clamp((int)Math.Round(v), 0, 255);
    private static void Marker(Stream s, byte m) { s.WriteByte(0xFF); s.WriteByte(m); }
    private static void U16(Stream s, int v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)v);
        s.Write(b);
    }
    private static void Quant(Stream s, byte id, byte[] table, int scale)
    {
        s.WriteByte(id);
        for (int i = 0; i < 64; i++)
            s.WriteByte((byte)Math.Clamp((table[i] * scale + 50) / 100, 1, 255));
    }

    private static void Block(BitWriter w, byte[] plane, int stride, int planeH, int bx, int by,
        byte[] quant, int scale, HuffTable dc, HuffTable ac, int[] prev, int prevIdx)
    {
        Span<int> samples = stackalloc int[64];
        for (int j = 0; j < 8; j++)
            for (int i = 0; i < 8; i++)
            {
                int sx = Math.Min(bx + i, stride - 1), sy = Math.Min(by + j, planeH - 1);
                samples[j * 8 + i] = plane[sy * stride + sx] - 128;
            }
        Span<double> coef = stackalloc double[64];
        Fdct(samples, coef);
        var q = new int[64];
        for (int i = 0; i < 64; i++)
        {
            // 量化表按 zigzag 顺序存储；第 i 个 zigzag 系数用 quant[i]（与解码端 c.Quant[k] 互逆）
            double step = (quant[i] * scale + 50) / 100.0;
            q[i] = (int)Math.Round(coef[Zigzag[i]] / step);
        }
        int diff = q[0] - prev[prevIdx]; prev[prevIdx] = q[0];
        WriteCategory(w, dc, diff);
        int run = 0;
        for (int k = 1; k < 64; k++)
        {
            if (q[k] == 0) { run++; continue; }
            while (run > 15) { w.WriteBits(ac.Code(0xF0), ac.Len(0xF0)); run -= 16; }
            int cat = Bits(q[k]);
            int sym = (run << 4) | cat;                 // AC 符号 = 游程<<4 | 幅度类别
            w.WriteBits(ac.Code(sym), ac.Len(sym));
            w.WriteBits(q[k] > 0 ? q[k] : ((1 << cat) - 1) + q[k], cat);
            run = 0;
        }
        if (run > 0) w.WriteBits(ac.Code(0x00), ac.Len(0x00));
    }
    private static void WriteCategory(BitWriter w, HuffTable t, int v)
    {
        if (v == 0) { w.WriteBits(t.Code(0), t.Len(0)); return; }
        int cat = Bits(Math.Abs(v));
        w.WriteBits(t.Code(cat), t.Len(cat));
        w.WriteBits(v > 0 ? v : ((1 << cat) - 1) + v, cat);
    }
    private static int Bits(int v) { if (v < 0) v = -v; int n = 0; while (v != 0) { n++; v >>= 1; } return n; }

    private static readonly double[] Cos = BuildCos();
    private static double[] BuildCos()
    {
        var t = new double[64];
        for (int i = 0; i < 8; i++)
            for (int k = 0; k < 8; k++)
                t[i * 8 + k] = Math.Cos((2 * k + 1) * i * Math.PI / 16.0);
        return t;
    }
    private static void Fdct(Span<int> input, Span<double> output)
    {
        // 可分离 8×8 二阶 DCT：F(v,u) = 1/4·C(u)·C(v)·Σ_y Σ_x f(y,x)·cos[(2x+1)uπ/16]·cos[(2y+1)vπ/16]
        Span<double> tmp = stackalloc double[64];
        for (int y = 0; y < 8; y++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int x = 0; x < 8; x++) s += input[y * 8 + x] * Cos[u * 8 + x];
                tmp[y * 8 + u] = s;
            }
        const double C0 = 0.7071067811865476;
        for (int v = 0; v < 8; v++)
            for (int u = 0; u < 8; u++)
            {
                double s = 0;
                for (int y = 0; y < 8; y++) s += tmp[y * 8 + u] * Cos[v * 8 + y];
                output[v * 8 + u] = s * (u == 0 ? C0 : 1.0) * (v == 0 ? C0 : 1.0) / 4.0;
            }
    }

    private sealed class HuffTable
    {
        private readonly int[] _code = new int[256], _len = new int[256];
        private readonly List<byte> _order = new();   // 按分配码字的顺序（标准表按码长分组，非按符号值排序）
        public int Code(int s) => _code[s];
        public int Len(int s) => _len[s];
        public void Set(int sym, int code, int len)
        {
            _code[sym] = code; _len[sym] = len; _order.Add((byte)sym);
        }
        public void WriteSpec(Stream s, byte id)
        {
            var counts = new int[17];
            foreach (int len in _len) if (len > 0) counts[len]++;
            s.WriteByte(id);
            for (int i = 1; i <= 16; i++) s.WriteByte((byte)counts[i]);
            foreach (byte sym in _order) s.WriteByte(sym);
        }
    }
    private static class Huff
    {
        private static readonly byte[] DcLBits = { 0,1,5,1,1,1,1,1,1,0,0,0,0,0,0,0 };
        private static readonly byte[] DcLVal = { 0,1,2,3,4,5,6,7,8,9,10,11 };
        private static readonly byte[] DcCBits = { 0,3,1,1,1,1,1,1,1,1,1,0,0,0,0,0 };
        private static readonly byte[] DcCVal = { 0,1,2,3,4,5,6,7,8,9,10,11 };
        private static readonly byte[] AcLBits = { 0,2,1,3,3,2,4,3,5,5,4,4,0,0,1,0x7d };
        private static readonly byte[] AcLVal = {
            0x01,0x02,0x03,0x00,0x04,0x11,0x05,0x12,0x21,0x31,0x41,0x06,0x13,0x51,0x61,0x07,
            0x22,0x71,0x14,0x32,0x81,0x91,0xa1,0x08,
            0x23,0x42,0xb1,0xc1,0x15,0x52,0xd1,0xf0,0x24,0x33,0x62,0x72,0x82,0x09,0x0a,0x16,
            0x17,0x18,0x19,0x1a,0x25,0x26,0x27,0x28,0x29,0x2a,0x34,0x35,0x36,0x37,0x38,0x39,
            0x3a,0x43,0x44,0x45,0x46,0x47,0x48,0x49,0x4a,0x53,0x54,0x55,0x56,0x57,0x58,0x59,
            0x5a,0x63,0x64,0x65,0x66,0x67,0x68,0x69,0x6a,0x73,0x74,0x75,0x76,0x77,0x78,0x79,
            0x7a,0x83,0x84,0x85,0x86,0x87,0x88,0x89,0x8a,0x92,0x93,0x94,0x95,0x96,0x97,0x98,
            0x99,0x9a,0xa2,0xa3,0xa4,0xa5,0xa6,0xa7,0xa8,0xa9,0xaa,0xb2,0xb3,0xb4,0xb5,0xb6,
            0xb7,0xb8,0xb9,0xba,0xc2,0xc3,0xc4,0xc5,0xc6,0xc7,0xc8,0xc9,0xca,0xd2,0xd3,0xd4,0xd5,
            0xd6,0xd7,0xd8,0xd9,0xda,0xe1,0xe2,0xe3,0xe4,0xe5,0xe6,0xe7,0xe8,0xe9,0xea,0xf1,0xf2,0xf3,0xf4,
            0xf5,0xf6,0xf7,0xf8,0xf9,0xfa };
        private static readonly byte[] AcCBits = { 0,2,1,2,4,4,3,4,7,5,4,4,0,1,2,0x77 };
        private static readonly byte[] AcCVal = {
            0x00,0x01,0x02,0x03,0x11,0x04,0x05,0x21,0x31,0x06,0x12,0x41,0x51,0x07,0x61,0x71,
            0x13,0x22,0x32,0x81,0x08,
            0x14,0x42,0x91,0xa1,0xb1,0xc1,0x09,0x23,0x33,0x52,
            0xf0,0x15,0x62,0x72,0xd1,0x0a,0x16,0x24,0x34,0xe1,0x25,0xf1,0x17,0x18,0x19,
            0x1a,0x26,0x27,0x28,0x29,0x2a,0x35,0x36,0x37,0x38,0x39,0x3a,0x43,0x44,0x45,0x46,
            0x47,0x48,0x49,0x4a,0x53,0x54,0x55,0x56,0x57,0x58,0x59,0x5a,0x63,0x64,0x65,0x66,0x67,
            0x68,0x69,0x6a,0x73,0x74,0x75,0x76,0x77,0x78,0x79,0x7a,0x82,0x83,0x84,0x85,0x86,0x87,0x88,
            0x89,0x8a,0x92,0x93,0x94,0x95,0x96,0x97,0x98,0x99,0x9a,0xa2,0xa3,0xa4,0xa5,0xa6,0xa7,0xa8,0xa9,
            0xaa,0xb2,0xb3,0xb4,0xb5,0xb6,0xb7,0xb8,0xb9,0xba,0xc2,0xc3,0xc4,0xc5,0xc6,0xc7,0xc8,0xc9,0xca,
            0xd2,0xd3,0xd4,0xd5,0xd6,0xd7,0xd8,0xd9,0xda,0xe2,0xe3,0xe4,0xe5,0xe6,0xe7,0xe8,0xe9,0xea,0xf2,0xf3,0xf4,
            0xf5,0xf6,0xf7,0xf8,0xf9,0xfa };
        public static readonly HuffTable DcL = Make(DcLBits!, DcLVal!);
        public static readonly HuffTable AcL = Make(AcLBits!, AcLVal!);
        public static readonly HuffTable DcC = Make(DcCBits!, DcCVal!);
        public static readonly HuffTable ACC = Make(AcCBits!, AcCVal!);
        private static HuffTable Make(byte[] bits, byte[] vals)
        {
            var t = new HuffTable();
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                for (int i = 0; i < bits[len - 1]; i++)
                    t.Set(vals[k++], code++, len);
                code <<= 1;
            }
            return t;
        }
        public static void WriteTables(Stream s)
        {
            // DHT 段长含自身 2 字节长度字段：2 + 每个表 (1 字节表 ID + 16 字节计数 + 符号)
            int len = 2 + 4 * 17 + DcLVal.Length + AcLVal.Length + DcCVal.Length + AcCVal.Length;
            Marker(s, 0xC4); U16(s, len);
            DcL.WriteSpec(s, 0x00); AcL.WriteSpec(s, 0x10);
            DcC.WriteSpec(s, 0x01); ACC.WriteSpec(s, 0x11);
        }

    }

    private sealed class BitWriter
    {
        private readonly Stream _s;
        private uint _buf;
        private int _bits;
        public BitWriter(Stream s) { _s = s; }
        public void WriteBits(int value, int length)
        {
            if (length <= 0) return;
            _buf = (_buf << length) | (uint)(value & ((1 << length) - 1));
            _bits += length;
            while (_bits >= 8) { _bits -= 8; Emit((byte)((_buf >> _bits) & 0xFF)); }
        }
        public void Flush()
        {
            if (_bits > 0) { Emit((byte)((_buf << (8 - _bits)) & 0xFF)); _bits = 0; }
        }
        /// <summary>JPEG 字节填充：熵编码数据中出现 FF 时必须追加 00，否则解码器误认为标记。</summary>
        private void Emit(byte b)
        {
            _s.WriteByte(b);
            if (b == 0xFF) _s.WriteByte(0x00);
        }
    }
}
