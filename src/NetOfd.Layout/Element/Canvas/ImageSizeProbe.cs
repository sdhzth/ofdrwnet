using System;
using System.IO;

namespace NetOfd.Layout.Element.Canvas;

/// <summary>
/// 极简图片像素尺寸探测（仅解析文件头，不解码全图）。
/// <para>支持 PNG / JPEG / BMP / GIF；无法识别时返回 null。
/// 用途：<see cref="DrawContext.CreatePattern(string,string)"/> 需要按 Java 语义
/// 用像素尺寸换算底纹单元的毫米尺寸，而 Layout 模块不引入任何图像解码库。</para>
/// </summary>
public static class ImageSizeProbe
{
    /// <summary>尝试读取图片像素宽高；无法识别返回 null。</summary>
    /// <summary>从内存字节探测图片像素宽高；无法识别返回 null。</summary>
    public static (int Width, int Height)? TryGetPixelSize(byte[] data)
    {
        if (data is null) return null;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            return TryGetPixelSize(ms);
        }
        catch
        {
            return null;
        }
    }

    public static (int Width, int Height)? TryGetPixelSize(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryGetPixelSize(fs);
        }
        catch
        {
            return null;
        }
    }

    public static (int Width, int Height)? TryGetPixelSize(Stream s)
    {
        Span<byte> head = stackalloc byte[32];
        int got = ReadUpTo(s, head);
        if (got < 24) return null;

        // PNG: 8 字节签名，宽高为大端 @16/@20
        if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
            return (Be16(head[16..20]), Be16(head[20..24]));

        // GIF: "GIF87a"/"GIF89a"，宽高为小端 @6/@8
        if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F')
            return (head[6] | head[7] << 8, head[8] | head[9] << 8);

        // BMP: "BM"，宽为小端 @18（高 @22 可能为负，取绝对值）
        if (head[0] == 'B' && head[1] == 'M')
        {
            int w = head[18] | head[19] << 8 | head[20] << 16 | head[21] << 24;
            int h = head[22] | head[23] << 8 | head[24] << 16 | head[25] << 24;
            return (w, Math.Abs(h));
        }

        // WebP: "RIFF"...."WEBP"，再按 chunk 区分 VP8 / VP8L / VP8X。
        if (head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
            && got >= 16 && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
            return ProbeWebP(s, head, got);

        // JPEG: FFD8，需扫描段直到 SOF0/1/2。
        // 注意：上面已消费 head.Length 字节，段数据从偏移 2 开始，
        // 必须把流回退到 2，否则 SOF 之前的段被跳过会导致探测失败。
        if (head[0] == 0xFF && head[1] == 0xD8)
        {
            if (s.CanSeek) s.Seek(Math.Min(2, got) - got, SeekOrigin.Current);
            return ProbeJpeg(s);
        }

        return null;
    }

    /// <summary>WebP 尺寸探测：VP8(有损) / VP8L(无损) / VP8X(扩展)，只读文件头。</summary>
    private static (int Width, int Height)? ProbeWebP(Stream s, Span<byte> head, int got)
    {
        Span<byte> chunk = stackalloc byte[16];
        if (s.CanSeek) s.Seek(-got + 12, SeekOrigin.Current); // 回到 "WEBP" 之后
        int n = ReadUpTo(s, chunk);
        if (n < 10) return null;
        if (chunk[0] == 'V' && chunk[1] == 'P' && chunk[2] == '8' && chunk[3] == 'L')
        {
            // VP8L: 4 字节 payload，低 14 位 = w-1，次 14 位 = h-1
            uint bits = (uint)(chunk[8] | chunk[9] << 8 | chunk[10] << 16 | chunk[11] << 24);
            int w = (int)(bits & 0x3FFF) + 1;
            int h = (int)((bits >> 14) & 0x3FFF) + 1;
            return (w, h);
        }
        if (chunk[0] == 'V' && chunk[1] == 'P' && chunk[2] == '8' && chunk[3] == 'X')
        {
            // VP8X: 10 字节 payload，canvas w-1/h-1 各 24 位小端 @4/@7
            int w = (chunk[4] | chunk[5] << 8 | chunk[6] << 16) + 1;
            int h = (chunk[7] | chunk[8] << 8 | chunk[9] << 16) + 1;
            return (w, h);
        }
        if (chunk[0] == 'V' && chunk[1] == 'P' && chunk[2] == '8' && chunk[3] == ' ')
        {
            // VP8: 3 字节帧头 + 同步码 9d 01 2a，随后 w/h 各 14 位小端
            if (n < 16 || chunk[6] != 0x9D || chunk[7] != 0x01 || chunk[8] != 0x2A) return null;
            int w = chunk[9] | (chunk[10] & 0x3F) << 8;
            int h = (chunk[10] >> 6) | chunk[11] << 2 | (chunk[12] & 0x0F) << 10;
            return (w, h);
        }
        return null;
    }

    /// <summary>扫描 JPEG 段定位 SOF（C0/C1/C2），其高度/宽度为大端。</summary>
    private static (int Width, int Height)? ProbeJpeg(Stream s)
    {
        // 已消费前 2 字节（FF D8），从当前位置继续
        var buf = new byte[512];
        while (true)
        {
            int b0 = s.ReadByte();
            if (b0 < 0) return null;
            if (b0 != 0xFF)
            {
                // 填充字节 FF 00 或乱序，继续找段标记
                continue;
            }
            int marker = s.ReadByte();
            if (marker < 0) return null;
            if (marker == 0xFF) { s.Seek(-1, SeekOrigin.Current); continue; } // 填充 FF
            if (marker == 0x00 || marker == 0x01 || marker == 0xD8 || marker == 0xD9) continue;

            // 段长度（含长度自身 2 字节，大端）
            int hi = s.ReadByte();
            int lo = s.ReadByte();
            if (hi < 0 || lo < 0) return null;
            int segLen = (hi << 8) | lo;
            if (segLen < 2) return null;

            // SOF0/1/2/3/5/6/7/9/10/11/13/14/15: 高度在段数据偏移 1 处（跳过 1 字节精度），宽度偏移 3
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7
                          or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                var data = new byte[8];
                // 只读前 5 字节（precision + 高 + 宽）即可；原写法把 max 设为
                // segLen-2（常 > 8）会在 ReadUpTo 的切片处越界，被外层 catch 吞成“无法识别”。
                int n = ReadUpTo(s, data, Math.Min(data.Length, segLen - 2));
                if (n < 5) return null;
                int height = (data[1] << 8) | data[2];
                int width = (data[3] << 8) | data[4];
                if (width <= 0 || height <= 0) return null;
                return (width, height);
            }

            // 跳过非 SOF 段
            long toSkip = segLen - 2;
            while (toSkip > 0)
            {
                int skip = (int)Math.Min(toSkip, int.MaxValue);
                s.Seek(skip, SeekOrigin.Current);
                toSkip -= skip;
            }
        }
    }

    private static int ReadUpTo(Stream s, Span<byte> buffer) => ReadUpTo(s, buffer, buffer.Length);

    private static int ReadUpTo(Stream s, Span<byte> buffer, int max)
    {
        int total = 0;
        while (total < max)
        {
            int n = s.Read(buffer[total..max]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static int Be16(Span<byte> b) => (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3];
}
