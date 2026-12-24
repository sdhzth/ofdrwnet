using System.Buffers.Binary;
using System.IO;

namespace NetOfd.Font.Managed;

/// <summary>
/// WOFF 2.0 表变换解码（纯托管）。规范：W3C WOFF2 2024 §5。
/// 实现逐字节对齐 fontTools ttLib/woff2.py 的 WOFF2GlyfTable / WOFF2HmtxTable。
/// </summary>
internal static class Woff2Transforms
{
    private const int GlyfHeaderSize = 36;

    /// <summary>解码 transformed glyf，返回重建的 glyf 与 loca 表字节。</summary>
    internal static (byte[] Glyf, byte[] Loca) DecodeGlyf(byte[] src, int numGlyphs)
    {
        if (src.Length < GlyfHeaderSize) throw new InvalidDataException("WOFF2 transformed glyf 数据太短");
        int p = 0;
        int version = SfntFont.U16(src, p); p += 2;
        if (version != 0) throw new InvalidDataException($"WOFF2 glyf 变换版本 {version} 暂不支持");
        int optionFlags = SfntFont.U16(src, p); p += 2;
        int num = SfntFont.U16(src, p); p += 2;
        int indexFormat = SfntFont.U16(src, p); p += 2;
        int nContourSize = (int)SfntFont.U32(src, p); p += 4;
        int nPointsSize = (int)SfntFont.U32(src, p); p += 4;
        int flagSubSize = (int)SfntFont.U32(src, p); p += 4;
        int glyphSubSize = (int)SfntFont.U32(src, p); p += 4;
        int compositeSize = (int)SfntFont.U32(src, p); p += 4;
        int bboxSize = (int)SfntFont.U32(src, p); p += 4;
        int instrSize = (int)SfntFont.U32(src, p); p += 4;
        if (num != numGlyphs) throw new InvalidDataException($"WOFF2 glyf numGlyphs 不符（{num}/{numGlyphs}）");
        if (indexFormat > 1) throw new InvalidDataException("WOFF2 glyf indexFormat 非法");
        long totalStreams = GlyfHeaderSize + (long)nContourSize + nPointsSize + flagSubSize + glyphSubSize + compositeSize + bboxSize + instrSize;
        int overlapSize = (optionFlags & 0x40) != 0 ? (numGlyphs + 7) >> 3 : 0;
        if (totalStreams + overlapSize != src.Length)
            throw new InvalidDataException($"WOFF2 glyf 变换长度不符（期望 {totalStreams + overlapSize}，实际 {src.Length}）");

        var nc = Slice(src, ref p, nContourSize);
        var np = Slice(src, ref p, nPointsSize);
        var fs = Slice(src, ref p, flagSubSize);
        var gs = Slice(src, ref p, glyphSubSize);
        var cs = Slice(src, ref p, compositeSize);
        var bs = Slice(src, ref p, bboxSize);
        var ins = Slice(src, ref p, instrSize);
        var overlap = overlapSize > 0 ? Slice(src, ref p, overlapSize) : null;

        int bboxBitmapSize = ((numGlyphs + 31) >> 5) << 2;
        if (bs.Length < bboxBitmapSize) throw new InvalidDataException("WOFF2 bboxBitmap 太短");
        var bboxData = new byte[bs.Length - bboxBitmapSize];
        Buffer.BlockCopy(bs, bboxBitmapSize, bboxData, 0, bboxData.Length);

        var glyphs = new GlyphBuild[numGlyphs];
        int ncPos = 0, npPos = 0, fsPos = 0, gsPos = 0, csPos = 0, bbPos = 0, insPos = 0;
        for (int gid = 0; gid < numGlyphs; gid++)
        {
            if (ncPos + 2 > nc.Length) throw new InvalidDataException("WOFF2 nContourStream 截断");
            int contours = SfntFont.I16(nc, ncPos); ncPos += 2;
            var g = new GlyphBuild { Contours = contours };
            glyphs[gid] = g;
            if (contours == 0) continue;
            if (contours < 0)
            {
                DecodeComposite(cs, ref csPos, g, gs, ref gsPos, ins, ref insPos);
            }
            else
            {
                g.Ends = new int[contours];
                int end = -1;
                for (int i = 0; i < contours; i++)
                {
                    Read255(np, ref npPos, out int pts);
                    end += pts;
                    g.Ends[i] = end;
                }
                int nPoints = end + 1;
                if (nPoints <= 0) throw new InvalidDataException($"WOFF2 glyph {gid} 点数非法");
                if (fsPos + nPoints > fs.Length) throw new InvalidDataException("WOFF2 flagStream 截断");
                var flagsRaw = new byte[nPoints];
                Buffer.BlockCopy(fs, fsPos, flagsRaw, 0, nPoints); fsPos += nPoints;
                g.Points = new (int X, int Y, bool On)[nPoints];
                int x = 0, y = 0, tp = gsPos;
                for (int i = 0; i < nPoints; i++)
                {
                    byte raw = flagsRaw[i];
                    bool on = (raw >> 7) == 0;
                    int flag = raw & 0x7F;
                    int nBytes = flag < 84 ? 1 : flag < 120 ? 2 : flag < 124 ? 3 : 4;
                    if (tp + nBytes > gs.Length) throw new InvalidDataException("WOFF2 glyphStream 截断");
                    int dx, dy;
                    if (flag < 10) { dx = 0; dy = Sign(flag, ((flag & 14) << 7) + gs[tp]); }
                    else if (flag < 20) { dx = Sign(flag, (((flag - 10) & 14) << 7) + gs[tp]); dy = 0; }
                    else if (flag < 84)
                    {
                        int b0 = flag - 20, b1 = gs[tp];
                        dx = Sign(flag, 1 + (b0 & 0x30) + (b1 >> 4));
                        dy = Sign(flag >> 1, 1 + ((b0 & 0x0C) << 2) + (b1 & 0x0F));
                    }
                    else if (flag < 120)
                    {
                        int b0 = flag - 84;
                        dx = Sign(flag, 1 + ((b0 / 12) << 8) + gs[tp]);
                        dy = Sign(flag >> 1, 1 + (((b0 % 12 >> 2) << 8) + gs[tp + 1]));
                    }
                    else if (flag < 124)
                    {
                        int b2 = gs[tp + 1];
                        dx = Sign(flag, (gs[tp] << 4) + (b2 >> 4));
                        dy = Sign(flag >> 1, ((b2 & 0x0F) << 8) + gs[tp + 2]);
                    }
                    else
                    {
                        dx = Sign(flag, (gs[tp] << 8) + gs[tp + 1]);
                        dy = Sign(flag >> 1, (gs[tp + 2] << 8) + gs[tp + 3]);
                    }
                    tp += nBytes;
                    x += dx; y += dy;
                    g.Points[i] = (x, y, on);
                }
                gsPos = tp;
                if (overlap != null && nPoints > 0 && (overlap[gid >> 3] & (0x80 >> (gid & 7))) != 0)
                    g.OverlapSimple = true;
                ReadInstructionLength(gs, ref gsPos, ins, ref insPos, g);
            }
            bool haveBBox = (bs[gid >> 3] & (0x80 >> (gid & 7))) != 0;
            if (haveBBox)
            {
                if (bbPos + 8 > bboxData.Length) throw new InvalidDataException("WOFF2 bboxStream 截断");
                g.XMin = SfntFont.I16(bboxData, bbPos); g.YMin = SfntFont.I16(bboxData, bbPos + 2);
                g.XMax = SfntFont.I16(bboxData, bbPos + 4); g.YMax = SfntFont.I16(bboxData, bbPos + 6);
                bbPos += 8;
            }
            else
            {
                if (g.Points is { Length: > 0 })
                {
                    g.XMin = g.XMax = g.Points[0].X; g.YMin = g.YMax = g.Points[0].Y;
                    foreach (var pt in g.Points)
                    {
                        if (pt.X < g.XMin) g.XMin = pt.X;
                        if (pt.X > g.XMax) g.XMax = pt.X;
                        if (pt.Y < g.YMin) g.YMin = pt.Y;
                        if (pt.Y > g.YMax) g.YMax = pt.Y;
                    }
                }
                else if (contours < 0) throw new InvalidDataException($"WOFF2 复合字形 {gid} 缺 bbox");
            }
        }
        if (npPos != np.Length || csPos != cs.Length || bbPos != bboxData.Length || gsPos != gs.Length || insPos != ins.Length)
            throw new InvalidDataException("WOFF2 glyf 子流未完全消费");
        return (BuildGlyf(glyphs, indexFormat, out var loca), loca);
    }

    private static void DecodeComposite(byte[] cs, ref int csPos, GlyphBuild g, byte[] gs, ref int gsPos, byte[] ins, ref int insPos)
    {
        var comps = new List<ComponentBuild>();
        bool more, haveInstr = false;
        do
        {
            if (csPos + 4 > cs.Length) throw new InvalidDataException("WOFF2 compositeStream 截断");
            ushort flags = SfntFont.U16(cs, csPos);
            ushort gid = SfntFont.U16(cs, csPos + 2);
            csPos += 4;
            more = (flags & 0x20) != 0;
            haveInstr |= (flags & 0x100) != 0;
            bool words = (flags & 1) != 0;
            var c = new ComponentBuild { Flags = flags, Gid = gid, Words = words };
            // 参数：两个位移 (words ? int16 : int8) + 可选 transform (全部 int16)
            c.Dx = words ? SfntFont.I16(cs, csPos) : (sbyte)cs[csPos];
            csPos += words ? 2 : 1;
            c.Dy = words ? SfntFont.I16(cs, csPos) : (sbyte)cs[csPos];
            csPos += words ? 2 : 1;
            if ((flags & 8) != 0) { c.A = c.D = SfntFont.I16(cs, csPos); csPos += 2; }
            else if ((flags & 0x40) != 0) { c.A = SfntFont.I16(cs, csPos); c.D = SfntFont.I16(cs, csPos + 2); csPos += 4; }
            else if ((flags & 0x80) != 0)
            {
                c.A = SfntFont.I16(cs, csPos); c.B = SfntFont.I16(cs, csPos + 2);
                c.C = SfntFont.I16(cs, csPos + 4); c.D = SfntFont.I16(cs, csPos + 6); csPos += 8;
            }
            comps.Add(c);
        } while (more);
        g.Components = comps;
        if (haveInstr) ReadInstructionLength(gs, ref gsPos, ins, ref insPos, g);
    }

    private static void ReadInstructionLength(byte[] gs, ref int gsPos, byte[] ins, ref int insPos, GlyphBuild g)
    {
        Read255(gs, ref gsPos, out int len);
        if (len <= 0) return;
        if (insPos + len > ins.Length) throw new InvalidDataException("WOFF2 instructionStream 截断");
        g.Instructions = new byte[len];
        Buffer.BlockCopy(ins, insPos, g.Instructions, 0, len);
        insPos += len;
    }

    /// <summary>解码 transformed hmtx，返回重建的 hmtx（需要 glyf 的 xMin）。</summary>
    internal static byte[] DecodeHmtx(byte[] src, int numGlyphs, int numberOfHMetrics, int[] xMins)
    {
        if (src.Length < 1) throw new InvalidDataException("WOFF2 hmtx 变换数据太短");
        int flags = src[0];
        if ((flags & 0xFC) != 0) throw new InvalidDataException("WOFF2 hmtx flags 保留位非 0");
        bool hasLsbArray = (flags & 1) == 0;
        bool hasLeftSideBearingArray = (flags & 2) == 0;
        if (hasLsbArray && hasLeftSideBearingArray) throw new InvalidDataException("WOFF2 hmtx 变换 flags 非法");
        int nm = Math.Min(numberOfHMetrics, numGlyphs);
        int p = 1;
        if (p + nm * 2 > src.Length) throw new InvalidDataException("WOFF2 hmtx advance 数组截断");
        var adv = new ushort[nm];
        for (int i = 0; i < nm; i++) { adv[i] = SfntFont.U16(src, p); p += 2; }
        var lsb = new short[nm];
        if (hasLsbArray)
        {
            if (p + nm * 2 > src.Length) throw new InvalidDataException("WOFF2 hmtx lsb 数组截断");
            for (int i = 0; i < nm; i++) { lsb[i] = SfntFont.I16(src, p); p += 2; }
        }
        else for (int i = 0; i < nm; i++) lsb[i] = (short)xMins[i];
        int rest = numGlyphs - nm;
        var restLsb = new short[rest];
        if (hasLeftSideBearingArray)
        {
            if (p + rest * 2 > src.Length) throw new InvalidDataException("WOFF2 hmtx 剩余 lsb 数组截断");
            for (int i = 0; i < rest; i++) { restLsb[i] = SfntFont.I16(src, p); p += 2; }
        }
        else for (int i = 0; i < rest; i++) restLsb[i] = (short)xMins[nm + i];
        if (p != src.Length) throw new InvalidDataException("WOFF2 hmtx 变换数据有多余字节");
        var result = new byte[numGlyphs * 4];
        ushort last = nm > 0 ? adv[nm - 1] : (ushort)0;
        for (int i = 0; i < numGlyphs; i++)
        {
            ushort a = i < nm ? adv[i] : last;
            short l = i < nm ? lsb[i] : restLsb[i - nm];
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(i * 4), a);
            BinaryPrimitives.WriteInt16BigEndian(result.AsSpan(i * 4 + 2), l);
        }
        return result;
    }

    // ---------------- helpers ----------------

    private sealed class GlyphBuild
    {
        public int Contours;
        public int[]? Ends;
        public (int X, int Y, bool On)[]? Points;
        public List<ComponentBuild>? Components;
        public byte[]? Instructions;
        public bool OverlapSimple;
        public int XMin, YMin, XMax, YMax;
    }

    private sealed class ComponentBuild
    {
        public ushort Flags;
        public ushort Gid;
        public bool Words;
        public int Dx, Dy;
        public int A = 16384, B, C, D = 16384;
    }

    private static byte[] Slice(byte[] d, ref int p, int len)
    {
        if (len < 0 || p + len > d.Length) throw new InvalidDataException("WOFF2 子流越界");
        var b = new byte[len];
        Buffer.BlockCopy(d, p, b, 0, len);
        p += len;
        return b;
    }

    private static int Sign(int flag, int v) => (flag & 1) != 0 ? v : -v;

    private static void Read255(byte[] d, ref int p, out int value)
    {
        if (p >= d.Length) throw new InvalidDataException("255UInt16 截断");
        byte b = d[p++];
        if (b == 253)
        {
            if (p + 2 > d.Length) throw new InvalidDataException("255UInt16 截断");
            value = SfntFont.U16(d, p); p += 2;
        }
        else if (b == 255)
        {
            if (p >= d.Length) throw new InvalidDataException("255UInt16 截断");
            value = d[p++] + 253;
        }
        else if (b == 254)
        {
            if (p >= d.Length) throw new InvalidDataException("255UInt16 截断");
            value = d[p++] + 506;
        }
        else value = b;
    }

    private static byte[] BuildGlyf(GlyphBuild[] glyphs, int indexFormat, out byte[] loca)
    {
        var offsets = new int[glyphs.Length + 1];
        int offset = 0;
        for (int i = 0; i < glyphs.Length; i++)
        {
            offsets[i] = offset;
            var g = glyphs[i];
            if (g.Contours == 0) continue;
            int len = 10 + 2; // glyph header + instructionLength
            if (g.Contours > 0)
            {
                len += g.Contours * 2; // endPtsOfContours
                len += (g.Instructions?.Length ?? 0);
                len += g.Points!.Length * 5; // 每点最多 1 flag + 2 x + 2 y
            }
            else
            {
                foreach (var c in g.Components!)
                {
                    len += 8; // flags+gid+dx+dy（统一按 int16 重写）
                    if ((c.Flags & 8) != 0) len += 2;
                    else if ((c.Flags & 0x40) != 0) len += 4;
                    else if ((c.Flags & 0x80) != 0) len += 8;
                }
                len += g.Instructions?.Length ?? 0;
            }
            offset += (len + 3) & ~3;
            offsets[i + 1] = offset;
        }
        var glyf = new byte[offset];
        for (int i = 0; i < glyphs.Length; i++)
        {
            var g = glyphs[i];
            if (g.Contours == 0) continue;
            int p = offsets[i];
            BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)g.Contours);
            BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p + 2), (short)g.XMin);
            BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p + 4), (short)g.YMin);
            BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p + 6), (short)g.XMax);
            BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p + 8), (short)g.YMax);
            p += 10;
            if (g.Contours > 0)
            {
                foreach (int e in g.Ends!) { BinaryPrimitives.WriteUInt16BigEndian(glyf.AsSpan(p), (ushort)e); p += 2; }
                int il = g.Instructions?.Length ?? 0;
                BinaryPrimitives.WriteUInt16BigEndian(glyf.AsSpan(p), (ushort)il); p += 2;
                if (il > 0) { Buffer.BlockCopy(g.Instructions!, 0, glyf, p, il); p += il; }
                int x = 0, y = 0;
                var pts = g.Points!;
                var flags = new byte[pts.Length];
                var deltas = new (int X, int Y)[pts.Length];
                for (int k = 0; k < pts.Length; k++)
                {
                    int dx = pts[k].X - x, dy = pts[k].Y - y; x = pts[k].X; y = pts[k].Y;
                    deltas[k] = (dx, dy);
                    byte f = pts[k].On ? (byte)1 : (byte)0;
                    if (dx == 0) f |= 0x10; // X_SAME
                    if (dy == 0) f |= 0x20; // Y_SAME
                    flags[k] = f;
                }
                // TrueType: 先写所有 flags，再写所有 X delta，最后所有 Y delta
                Buffer.BlockCopy(flags, 0, glyf, p, flags.Length); p += flags.Length;
                foreach (var (dx, _) in deltas)
                    if (dx != 0) { BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)dx); p += 2; }
                foreach (var (_, dy) in deltas)
                    if (dy != 0) { BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)dy); p += 2; }
            }
            else
            {
                foreach (var c in g.Components!)
                {
                    ushort flags = c.Flags;
                    if (!c.Words) flags |= 1; // 原为 int8 参数，重写后须标记 int16
                    BinaryPrimitives.WriteUInt16BigEndian(glyf.AsSpan(p), flags);
                    BinaryPrimitives.WriteUInt16BigEndian(glyf.AsSpan(p + 2), c.Gid);
                    p += 4;
                    BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.Dx); p += 2;
                    BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.Dy); p += 2;
                    if ((c.Flags & 8) != 0) { BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.A); p += 2; }
                    else if ((c.Flags & 0x40) != 0)
                    {
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.A); p += 2;
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.D); p += 2;
                    }
                    else if ((c.Flags & 0x80) != 0)
                    {
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.A); p += 2;
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.B); p += 2;
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.C); p += 2;
                        BinaryPrimitives.WriteInt16BigEndian(glyf.AsSpan(p), (short)c.D); p += 2;
                    }
                }
                int il = g.Instructions?.Length ?? 0;
                BinaryPrimitives.WriteUInt16BigEndian(glyf.AsSpan(p), (ushort)il); p += 2;
                if (il > 0) Buffer.BlockCopy(g.Instructions!, 0, glyf, p, il);
            }
        }
        loca = new byte[(glyphs.Length + 1) * (indexFormat == 0 ? 2 : 4)];
        for (int i = 0; i <= glyphs.Length; i++)
        {
            int v = indexFormat == 0 ? offsets[i] / 2 : offsets[i];
            if (indexFormat == 0) BinaryPrimitives.WriteUInt16BigEndian(loca.AsSpan(i * 2), (ushort)v);
            else BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(i * 4), (uint)v);
        }
        return glyf;
    }
}
