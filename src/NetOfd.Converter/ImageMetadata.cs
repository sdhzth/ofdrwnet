using System.Buffers.Binary;
using SkiaSharp;

namespace NetOfd.Converter;

/// <summary>
/// 为导出的位图写入物理分辨率（DPI）元数据，使看图/排版软件按正确尺寸显示。
/// <para>
/// PNG 写入标准 <c>pHYs</c> 块（单位：像素/米）；JPEG 写入 JFIF <c>APP0</c> 段
/// （单位：像素/英寸）。两者均由导出时的 <c>ppm</c>（像素/毫米）换算：
/// px/m = ppm × 1000；dpi = ppm × 25.4。
/// </para>
/// 参考 Java ofdrw 2.5.0 <c>CanvasImageExporter.writeDpiMetadata</c>。
/// </summary>
internal static class ImageMetadata
{
    /// <summary>写入 DPI 元数据；格式不支持或数据非法时原样返回。</summary>
    public static byte[] WithDpi(byte[] encoded, SKEncodedImageFormat format, double ppm)
    {
        if (encoded.Length == 0 || ppm <= 0) return encoded;
        // 限制合理范围，避免异常 ppm 产生畸形元数据
        if (ppm is < 0.001 or > 10000) return encoded;

        return format switch
        {
            SKEncodedImageFormat.Png => InjectPngPhys(encoded, ppm),
            SKEncodedImageFormat.Jpeg => InjectJfifDensity(encoded, ppm),
            _ => encoded
        };
    }

    // ── PNG: pHYs ──────────────────────────────────────────────────────

    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    private static byte[] InjectPngPhys(byte[] png, double ppm)
    {
        // 签名(8) + IHDR(25) = 33；pHYs 必须在 IDAT 之前、IHDR 之后
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(PngSignature)) return png;
        if (!png.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return png;

        int ppmMeter = Math.Max(1, (int)Math.Round(ppm * 1000));
        Span<byte> chunk = stackalloc byte[21]; // 4 len + 4 type + 9 data + 4 crc
        BinaryPrimitives.WriteUInt32BigEndian(chunk[..4], 9);
        "pHYs"u8.CopyTo(chunk[4..8]);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[8..12], (uint)ppmMeter);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[12..16], (uint)ppmMeter);
        chunk[16] = 1; // unit specifier: meter
        uint crc = Crc32(chunk[4..17]);
        BinaryPrimitives.WriteUInt32BigEndian(chunk[17..21], crc);

        // 若已存在 pHYs（Skia 有时写入 0 值），先移除旧块再插入
        int existing = FindPngChunk(png, "pHYs"u8);
        byte[] result;
        if (existing >= 0)
        {
            // existing 指向 type；整块起点 = existing - 4（含长度字段）
            int start = existing - 4;
            int oldLen = 12 + BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(start, 4));
            if (start + oldLen > png.Length) return png;
            result = new byte[png.Length - oldLen + chunk.Length];
            png.AsSpan(0, start).CopyTo(result);
            png.AsSpan(start + oldLen).CopyTo(result.AsSpan(start));
            chunk.CopyTo(result.AsSpan(start));
        }
        else
        {
            result = new byte[png.Length + chunk.Length];
            png.AsSpan(0, 33).CopyTo(result);
            chunk.CopyTo(result.AsSpan(33));
            png.AsSpan(33).CopyTo(result.AsSpan(33 + chunk.Length));
        }
        return result;
    }

    /// <summary>
    /// 为 PNG 写入标准 <c>tEXt</c> 文本块（keyword=Software，value=生成器标识），
    /// 对齐 ofdgo 的 ofdPNGTextChunks。块插入在 IHDR 之后、IDAT 之前，像素不变。
    /// </summary>
    public static byte[] WithSoftwareTag(byte[] png, string value)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(PngSignature)) return png;
        if (!png.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return png;
        if (string.IsNullOrWhiteSpace(value)) return png;
        if (FindPngChunk(png, "tEXt"u8) >= 0) return png; // 已有文本块则不重复写

        // tEXt 数据：keyword \0 value（均为 Latin-1/ASCII）；Software 固定 ASCII
        byte[] valueBytes = System.Text.Encoding.ASCII.GetBytes(value);
        int dataLen = "Software"u8.Length + 1 + valueBytes.Length;
        int chunkLen = 12 + dataLen; // 4 len + 4 type + data + 4 crc
        // 插在 IDAT 之前（pHYs 之后），保持 pHYs 紧跟 IHDR 的既有布局
        int insertAt = FindPngChunk(png, "IDAT"u8);
        if (insertAt < 0) insertAt = 33 + 12 + 9; // 兜底：pHYs 之后
        int typeStart = insertAt - 4; // IDAT 长度字段起点
        var result = new byte[png.Length + chunkLen];
        png.AsSpan(0, typeStart).CopyTo(result);
        int p = typeStart;
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(p, 4), dataLen); p += 4;
        "tEXt"u8.CopyTo(result.AsSpan(p, 4)); p += 4;
        "Software"u8.CopyTo(result.AsSpan(p, "Software"u8.Length)); p += "Software"u8.Length;
        result[p++] = 0;
        valueBytes.CopyTo(result.AsSpan(p)); p += valueBytes.Length;
        uint crc = Crc32(result.AsSpan(typeStart + 4, 4 + dataLen)); // type + data
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(p, 4), crc);
        png.AsSpan(typeStart).CopyTo(result.AsSpan(typeStart + chunkLen));
        return result;
    }

    /// <summary>定位 PNG 块类型起始偏移（跳过 4 字节长度），不存在返回 -1。</summary>
    private static int FindPngChunk(byte[] png, ReadOnlySpan<byte> type)
    {
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > png.Length) return -1;
            if (png.AsSpan(pos + 4, 4).SequenceEqual(type)) return pos + 4;
            pos += 12 + len;
        }
        return -1;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    // ── JPEG: JFIF APP0 ────────────────────────────────────────────────

    private static byte[] InjectJfifDensity(byte[] jpg, double ppm)
    {
        if (jpg.Length < 4 || jpg[0] != 0xFF || jpg[1] != 0xD8) return jpg;
        int dpi = Math.Clamp((int)Math.Round(ppm * 25.4), 1, 65535);

        // 已有 JFIF APP0：只改 density 字段（units=1 表示 dpi）
        int app0 = FindJfifApp0(jpg);
        if (app0 >= 0)
        {
            var copy = (byte[])jpg.Clone();
            copy[app0 + 7] = 1; // units（app0 指向 'J'，其后 7 字节为 units）
            BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(app0 + 8, 2), (ushort)dpi);
            BinaryPrimitives.WriteUInt16BigEndian(copy.AsSpan(app0 + 10, 2), (ushort)dpi);
            return copy;
        }

        // 无 JFIF APP0：在 SOI 之后插入标准 18 字节段
        Span<byte> seg = stackalloc byte[18];
        seg[0] = 0xFF; seg[1] = 0xE0;
        BinaryPrimitives.WriteUInt16BigEndian(seg[2..4], 16);
        "JFIF\0"u8.CopyTo(seg[4..9]);
        seg[9] = 1; seg[10] = 1; // version 1.1
        seg[11] = 1;             // units: dots per inch
        BinaryPrimitives.WriteUInt16BigEndian(seg[12..14], (ushort)dpi);
        BinaryPrimitives.WriteUInt16BigEndian(seg[14..16], (ushort)dpi);
        seg[16] = 0; seg[17] = 0; // thumbnail w/h

        var result = new byte[jpg.Length + seg.Length];
        jpg.AsSpan(0, 2).CopyTo(result);
        seg.CopyTo(result.AsSpan(2));
        jpg.AsSpan(2).CopyTo(result.AsSpan(2 + seg.Length));
        return result;
    }

    /// <summary>定位 JFIF APP0 段的 'J' 字符偏移，不存在返回 -1。</summary>
    private static int FindJfifApp0(byte[] jpg)
    {
        int pos = 2;
        while (pos + 4 <= jpg.Length)
        {
            if (jpg[pos] != 0xFF) return -1;
            byte marker = jpg[pos + 1];
            if (marker == 0xD9 || marker == 0xDA) return -1; // EOI / SOS
            int len = BinaryPrimitives.ReadUInt16BigEndian(jpg.AsSpan(pos + 2, 2));
            if (len < 2 || pos + 2 + len > jpg.Length) return -1;
            if (marker == 0xE0 && pos + 9 <= jpg.Length &&
                jpg.AsSpan(pos + 4, 5).SequenceEqual("JFIF\0"u8))
                return pos + 4;
            pos += 2 + len;
        }
        return -1;
    }
}
