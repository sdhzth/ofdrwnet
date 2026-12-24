using System;
using System.Buffers.Binary;
using System.IO;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>PNG Software tEXt 块测试（对齐 ofdgo ofdPNGTextChunks）。</summary>
public class PngSoftwareTagTest
{
    private static string MakeOfd(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("Software tEXt 测试").SetFontSize(11d));
        return path;
    }

    private static int FindChunk(byte[] png, string type)
    {
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos, 4));
            if (len < 0 || pos + 12 + len > png.Length) break;
            if (System.Text.Encoding.ASCII.GetString(png, pos + 4, 4) == type) return pos;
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

    [Fact]
    public void ExportPng_ContainsValidSoftwareTextChunk()
    {
        var ofd = MakeOfd("software_tag.ofd");
        using var exp = new ImageExporter(ofd, Path.Combine(Path.GetTempPath(), "software_tag"), "png", 7.874);
        var paths = exp.Export();
        var png = File.ReadAllBytes(paths[0]);

        int ihdr = FindChunk(png, "IHDR");
        int phys = FindChunk(png, "pHYs");
        int text = FindChunk(png, "tEXt");
        int idat = FindChunk(png, "IDAT");
        Assert.True(ihdr >= 0);
        Assert.True(phys > ihdr, "pHYs 应在 IHDR 之后");
        Assert.True(text > 0, "应含 tEXt 块");
        Assert.True(idat > text, "tEXt 应在 IDAT 之前");
        Assert.True(text > phys, "tEXt 应在 pHYs 之后");

        int len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(text, 4));
        var data = png.AsSpan(text + 8, len);
        int nul = data.IndexOf((byte)0);
        Assert.True(nul > 0);
        Assert.Equal("Software", System.Text.Encoding.ASCII.GetString(data[..nul]));
        Assert.Contains("NetOfd", System.Text.Encoding.ASCII.GetString(data[(nul + 1)..]), StringComparison.Ordinal);

        uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(text + 8 + len, 4));
        Assert.Equal(Crc32(png.AsSpan(text + 4, 4 + len)), storedCrc);
    }

    [Fact]
    public void SoftwareTag_DoesNotChangePixels()
    {
        using var bmp = new SKBitmap(32, 16, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.CornflowerBlue);
        using var pix = bmp.PeekPixels();
        using var encoded = pix.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub | SKPngEncoderFilterFlags.Up, 3))!;
        byte[] before = encoded.ToArray();
        byte[] after = ImageMetadata.WithSoftwareTag(before, "NetOfd/1.x test");
        using var a = SKBitmap.Decode(before);
        using var b = SKBitmap.Decode(after);
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.Equal(a!.Width, b!.Width);
        Assert.Equal(a.Height, b.Height);
        for (int y = 0; y < a.Height; y++)
            for (int x = 0; x < a.Width; x++)
                Assert.Equal(a.GetPixel(x, y), b.GetPixel(x, y));
    }
}
