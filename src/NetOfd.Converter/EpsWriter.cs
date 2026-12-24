using System.Globalization;
using System.Text;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管单页 EPS（Encapsulated PostScript）写出器。
/// <para>
/// 用 PostScript Level 2 的 <c>image</c> 操作符 + ASCII85 编码写入页面位图。
/// 不依赖任何第三方库或平台图形 API；SkiaSharp 仅用于前置的 OFD 页面光栅化。
/// </para>
/// </summary>
public static class EpsWriter
{
    /// <summary>把后端无关位图写为单页 EPS 流（不关闭输出流）。</summary>
    public static void Write(RasterBitmap bitmap, Stream output, string title = "NetOfd")
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(output);
        int w = bitmap.Width, h = bitmap.Height;
        if (w <= 0 || h <= 0) throw new ArgumentException("位图尺寸无效", nameof(bitmap));

        using var wrt = new StreamWriter(output, new UTF8Encoding(false), 65536, leaveOpen: true);
        wrt.NewLine = "\n";
        wrt.WriteLine("%!PS-Adobe-3.0 EPSF-3.0");
        wrt.WriteLine($"%%Creator: NetOfd EPS writer");
        wrt.WriteLine($"%%Title: ({EscapeLiteral(title)})");
        wrt.WriteLine($"%%BoundingBox: 0 0 {w} {h}");
        wrt.WriteLine($"%%HiResBoundingBox: 0 0 {w.ToString(CultureInfo.InvariantCulture)} {h.ToString(CultureInfo.InvariantCulture)}");
        wrt.WriteLine("%%DocumentData: Clean7Bit");
        wrt.WriteLine("%%LanguageLevel: 2");
        wrt.WriteLine("%%EndComments");
        wrt.WriteLine("%%BeginProlog");
        wrt.WriteLine("/NetOfdImageDict 10 dict def");
        wrt.WriteLine("%%EndProlog");
        wrt.WriteLine("%%BeginSetup");
        wrt.WriteLine("%%EndSetup");
        wrt.WriteLine("%%Page: 1 1");
        wrt.WriteLine("gsave");
        wrt.WriteLine("0 0 translate");
        wrt.WriteLine("/DeviceRGB setcolorspace");
        wrt.WriteLine($"{w} {h} 8 [{w} 0 0 {(-h).ToString(CultureInfo.InvariantCulture)} 0 {h}] currentfile /ASCII85Decode filter image");

        // RGB 三通道原始字节（RasterBitmap.Pixels 为 RGBA8888）
        var pixels = bitmap.Pixels;
        long rawLen = (long)w * h * 3;
        if (rawLen > int.MaxValue) throw new InvalidOperationException("EPS 位图过大");
        var raw = new byte[(int)rawLen];
        int p = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            raw[p++] = pixels[i];
            raw[p++] = pixels[i + 1];
            raw[p++] = pixels[i + 2];
        }
        WriteAscii85(wrt, raw);
        wrt.WriteLine();
        wrt.WriteLine("grestore");
        wrt.WriteLine("%%PageTrailer");
        wrt.WriteLine("%%Trailer");
        wrt.WriteLine("%%EOF");
        wrt.Flush();
    }

    private static string EscapeLiteral(string s)
        {
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is '(' or ')' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Adobe ASCII85 编码（4 字节→5 字符，0 组写 'z'，末尾 ~&gt;），每 75 列换行。</summary>
    internal static void WriteAscii85(TextWriter writer, byte[] data)
    {
        const string chars = "!\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstu";
        int pos = 0, col = 0;
        void Emit(char c)
        {
            writer.Write(c);
            if (++col >= 75) { writer.Write('\n'); col = 0; }
        }
        Span<char> buf = stackalloc char[5]; // 移出循环，避免大图像几十万次迭代导致栈溢出
        while (pos + 4 <= data.Length)
        {
            uint v = ((uint)data[pos] << 24) | ((uint)data[pos + 1] << 16) | ((uint)data[pos + 2] << 8) | data[pos + 3];
            if (v == 0) { Emit('z'); pos += 4; continue; }
            for (int j = 4; j >= 0; j--) { buf[j] = chars[(int)(v % 85)]; v /= 85; }
            for (int j = 0; j < 5; j++) Emit(buf[j]);
            pos += 4;
        }
        int rem = data.Length - pos;
        if (rem > 0)
        {
            uint v = 0;
            for (int j = 0; j < 4; j++)
                v = (v << 8) | (uint)(j < rem ? data[pos + j] : 0);
            // 补零的组只写实际字节数 + 1 个字符
            int count = rem + 1;
            for (int j = 4; j >= 0; j--) { buf[j] = chars[(int)(v % 85)]; v /= 85; }
            for (int j = 0; j < count; j++) Emit(buf[j]);
        }
        Emit('~'); Emit('>');
    }
}
