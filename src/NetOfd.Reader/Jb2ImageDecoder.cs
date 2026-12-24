using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using NetOfd.Core;
using NetOfd.Reader.Jbig2;

namespace NetOfd.Reader;

/// <summary>
/// J1：OFD 中 JBIG2（.jb2 / .gbig2）位图的跨平台解码，对齐 Java
/// <c>ResourceManage → ImageUtils.readJB2</c> 与 Go <c>DecodeJBIG2</c>。
/// <para>
/// 使用本仓库自研纯托管 <see cref="JBIG2StreamDecoder"/>（T.88 解码器源码已落地，
/// 不依赖任何第三方包、无原生库、无平台图形 API），解码结果为 RGB 字节，
/// 再用纯托管 PNG 编码器编码为 PNG，供既有渲染/PDF 路径直接使用。
/// <b>零 SkiaSharp 依赖。</b>
/// </para>
/// </summary>
public static class Jb2ImageDecoder
{
    /// <summary>JBIG2 独立文件魔数：97 4A 42 32 0D 0A 1A 0A。</summary>
    private static readonly byte[] Magic = { 0x97, 0x4A, 0x42, 0x32, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly byte[] PngSignature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    /// <summary>单张 JBIG2 解码结果像素上限，防止畸形段头分配超大位图（约 256MB RGBA）。</summary>
    public const int MaxPixels = 64 * 1024 * 1024;

    /// <summary>内容寻址缓存（KB 预算），避免同一资源在渲染/PDF 导出中重复解码。</summary>
    private static readonly BoundedLruCache<string, byte[]?> Cache = new(16 * 1024, v => v is null ? 1 : Math.Max(1, v.Length / 1024));

    /// <summary>是否为独立 JBIG2 文件（魔数判定，兼容 .jb2/.gbig2 扩展名误标）。</summary>
    public static bool IsJbig2(byte[]? data)
    {
        if (data is null || data.Length < Magic.Length) return false;
        return data.AsSpan(0, Magic.Length).SequenceEqual(Magic);
    }

    /// <summary>
    /// 将 JBIG2 字节解码为 PNG；非 JBIG2 或解码失败返回 null（调用方按原字节回退）。
    /// </summary>
    public static byte[]? TryDecodeToPng(byte[] data)
    {
        if (!IsJbig2(data)) return null;
        var key = Convert.ToHexString(SHA256.HashData(data))[..24];
        return Cache.GetOrAdd(key, static (_, raw) => DecodeCore(raw), data);
    }

    private static byte[]? DecodeCore(byte[] data)
    {
        try
        {
            var rgb = new JBIG2StreamDecoder().DecodeJBIG2(data, out int width, out int height);
            if (width <= 0 || height <= 0 || rgb is null) return null;
            long pixels = (long)width * height;
            if (pixels > MaxPixels || rgb.Length < pixels * 3) return null;

            // JBIG2 解码器输出紧密 RGB（3B/px），展开为 RGBA8888（alpha=255）
            var rgba = new byte[pixels * 4];
            for (long i = 0, s = 0, d = 0; i < pixels; i++, s += 3, d += 4)
            {
                rgba[d] = rgb[s];         // R
                rgba[d + 1] = rgb[s + 1]; // G
                rgba[d + 2] = rgb[s + 2]; // B
                rgba[d + 3] = 255;       // A
            }
            return EncodeRgbaPng(rgba, width, height);
        }
        catch
        {
            // 畸形/不支持的 JBIG2 流：交由调用方按原字节处理
            return null;
        }
    }

    /// <summary>
    /// 最小纯托管 PNG 编码器：RGBA8888 输入，color type 6，每扫描线 filter=None，zlib 默认压缩。
    /// 输出为合法无损 PNG，任何解码器（Skia/PIL/系统看图）均可解码。
    /// </summary>
    private static byte[] EncodeRgbaPng(byte[] rgba, int width, int height)
    {
        // 每行前缀 1 字节 filter type 0
        int stride = width * 4;
        var raw = new byte[(stride + 1) * height];
        for (int y = 0; y < height; y++)
        {
            raw[y * (stride + 1)] = 0;
            Buffer.BlockCopy(rgba, y * stride, raw, y * (stride + 1) + 1, stride);
        }

        byte[] zlib;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            zlib = ms.ToArray();
        }

        using var outMs = new MemoryStream();
        outMs.Write(PngSignature);
        WriteChunk(outMs, "IHDR", 13, d =>
        {
            BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(0, 4), width);
            BinaryPrimitives.WriteInt32BigEndian(d.AsSpan(4, 4), height);
            d[8] = 8;   // bit depth
            d[9] = 6;   // color type RGBA
            d[10] = 0; // compression
            d[11] = 0; // filter
            d[12] = 0; // interlace
        });
        WriteChunk(outMs, "IDAT", zlib.Length, d => Buffer.BlockCopy(zlib, 0, d, 0, zlib.Length));
        WriteChunk(outMs, "IEND", 0, _ => { });
        return outMs.ToArray();
    }

    private static void WriteChunk(Stream s, string name, int dataLength, Action<byte[]> writeData)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, dataLength);
        s.Write(len);
        var nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
        s.Write(nameBytes);
        var data = new byte[dataLength];
        writeData(data);
        s.Write(data);
        uint crc = Crc32(nameBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static uint Crc32(byte[] name, byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in name) crc = UpdateCrc(crc, b);
        foreach (byte b in data) crc = UpdateCrc(crc, b);
        return crc ^ 0xFFFFFFFF;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int k = 0; k < 8; k++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        return crc;
    }
}
