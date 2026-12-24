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

    /// <summary>
    /// 创建带显式 Soft Mask 的 RGB 图像（P1-P6：OFD ImageMask）。
    /// <para>
    /// OFD 的 ImageMask 是独立图像资源，以灰度亮度作为主图的透明度：
    /// 0 = 全透明、1 = 不透明。PDF 侧等价为 /SMask（DeviceGray 图像），
    /// 与主图共用同一落点绘制。蒙版按需要缩放/灰度化到主图像素尺寸。
    /// </para>
    /// </summary>
    /// <param name="doc">PDF 文档</param>
    /// <param name="mainPixels">主图 RGBA8888 像素</param>
    /// <param name="maskPixels">蒙版 RGBA8888 像素（取亮度）</param>
    /// <param name="width">主图宽（像素）</param>
    /// <param name="height">主图高（像素）</param>
    public static PdfReference CreateWithMask(PdfDocument doc, byte[] mainPixels, byte[] maskPixels,
        int width, int height)
    {
        int count = width * height;
        var rgb = new byte[count * 3];
        for (int i = 0; i < count; i++)
        {
            int s = i * 4;
            rgb[i * 3] = mainPixels[s];
            rgb[i * 3 + 1] = mainPixels[s + 1];
            rgb[i * 3 + 2] = mainPixels[s + 2];
        }
        // 蒙版灰度：亮度 = 0.299R + 0.587G + 0.114B；若蒙版本身带 alpha，
        // 用 亮度×alpha 合成（半透明灰像素 → 部分透明），与 PDF /SMask 语义一致。
        var gray = new byte[count];
        for (int i = 0; i < count; i++)
        {
            int s = i * 4;
            int luma = (77 * maskPixels[s] + 150 * maskPixels[s + 1] + 29 * maskPixels[s + 2]) / 256;
            gray[i] = (byte)(luma * maskPixels[s + 3] / 255);
        }
        var smaskDict = new PdfDictionary()
            .Set("Type", "XObject")
            .Set("Subtype", "Image")
            .Set("Width", width)
            .Set("Height", height)
            .Set("ColorSpace", "DeviceGray")
            .Set("BitsPerComponent", 8)
            .Set("Filter", "FlateDecode");
        var smaskRef = doc.Add(new PdfStream(gray, smaskDict));

        var dict = new PdfDictionary()
            .Set("Type", "XObject")
            .Set("Subtype", "Image")
            .Set("Width", width)
            .Set("Height", height)
            .Set("ColorSpace", "DeviceRGB")
            .Set("BitsPerComponent", 8)
            .Set("Filter", "FlateDecode")
            .Set("SMask", smaskRef);
        return doc.Add(new PdfStream(rgb, dict));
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
