using System.IO.Compression;

namespace NetOfd.PdfWriter;

/// <summary>
/// 把解码后的 RGBA 位图转成 PDF Image XObject。
/// <para>有 Alpha 时生成 SMask 亮度蒙版；RGB 用 FlateDecode 压缩。</para>
/// </summary>
public static class PdfImageFactory
{
    /// <summary>
    /// 创建图像 XObject。pixels 为 RGBA8888（行优先，从上到下）。
    /// </summary>
    public static PdfReference Create(PdfDocument doc, byte[] pixels, int width, int height)
    {
        int count = width * height;
        var rgb = new byte[count * 3];
        var alpha = new byte[count];
        bool hasAlpha = false;
        for (int i = 0; i < count; i++)
        {
            int s = i * 4;
            rgb[i * 3] = pixels[s];
            rgb[i * 3 + 1] = pixels[s + 1];
            rgb[i * 3 + 2] = pixels[s + 2];
            alpha[i] = pixels[s + 3];
            if (pixels[s + 3] != 255) hasAlpha = true;
        }

        var dict = new PdfDictionary()
            .Set("Type", "XObject")
            .Set("Subtype", "Image")
            .Set("Width", width)
            .Set("Height", height)
            .Set("ColorSpace", "DeviceRGB")
            .Set("BitsPerComponent", 8)
            .Set("Filter", "FlateDecode");
        var stream = new PdfStream(rgb, dict);
        var reference = doc.Add(stream);

        if (hasAlpha)
        {
            var smaskDict = new PdfDictionary()
                .Set("Type", "XObject")
                .Set("Subtype", "Image")
                .Set("Width", width)
                .Set("Height", height)
                .Set("ColorSpace", "DeviceGray")
                .Set("BitsPerComponent", 8)
                .Set("Filter", "FlateDecode");
            var smask = doc.Add(new PdfStream(alpha, smaskDict));
            // SMask 必须在图像字典中声明，这里通过 Replace 重建
            dict.Set("SMask", smask);
        }
        return reference;
    }

    /// <summary>用 JPEG 原始字节创建 DCTDecode 图像（体积更小）。</summary>
    public static PdfReference CreateJpeg(PdfDocument doc, byte[] jpeg, int width, int height)
    {
        var dict = new PdfDictionary()
            .Set("Type", "XObject")
            .Set("Subtype", "Image")
            .Set("Width", width)
            .Set("Height", height)
            .Set("ColorSpace", "DeviceRGB")
            .Set("BitsPerComponent", 8)
            .Set("Filter", "DCTDecode");
        return doc.Add(new PdfStream(jpeg, dict));
    }
}
