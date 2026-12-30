using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.Core.Imaging;
using Xunit;

namespace NetOfd.Tests.Imaging;

/// <summary>
/// 低/高位深 PNG 解码与 TransFlag 裁剪坐标回归（v1.11.13 质量修复）。
/// <para>
/// 1-bit 调色板 + tRNS 是 OFD 电子印章常见格式（zsbk.ofd Seal.esl 内嵌 PNG）：
/// 旧版解码器强制 bitDepth==8 会静默返回 null，导致整枚公章消失；
/// ApplyClips 在 TransFlag=true + 1×1 单位 ClipBox 时重复乘 Boundary 尺寸，
/// 会把裁剪区推出画布，导致模板底图整幅丢失。
/// </para>
/// </summary>
public class PngBitDepthAndClipTest
{
    private static byte[] BuildPng(int width, int height, int bitDepth, int colorType,
        byte[] palette, byte[]? trns, byte[] scanlines)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        void Chunk(string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
            ms.Write(len);
            ms.Write(System.Text.Encoding.ASCII.GetBytes(type));
            ms.Write(data);
            uint crc = Crc32(System.Text.Encoding.ASCII.GetBytes(type), data);
            Span<byte> cb = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(cb, crc);
            ms.Write(cb);
        }
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = (byte)bitDepth; ihdr[9] = (byte)colorType;
        Chunk("IHDR", ihdr);
        if (palette.Length > 0) Chunk("PLTE", palette);
        if (trns is not null) Chunk("tRNS", trns);
        using var comp = new MemoryStream();
        using (var z2 = new ZLibStream(comp, CompressionMode.Compress, leaveOpen: true))
            z2.Write(scanlines);
        Chunk("IDAT", comp.ToArray());
        Chunk("IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint c = 0xFFFFFFFF;
        foreach (var v in a) c = Step(c, v);
        foreach (var v in b) c = Step(c, v);
        return ~c;
    }
    private static uint Step(uint c, byte v)
    {
        c ^= v;
        for (int i = 0; i < 8; i++) c = (c >> 1) ^ (0xEDB88320u & (uint)-(int)(c & 1));
        return c;
    }

    [Fact]
    public void Decode_1BitPaletteWithTransparency_ProducesRedStamp()
    {
        // width=8, bitDepth=1, colorType=3; PLTE: 白/红, tRNS[0]=0（索引0透明）
        // 扫描线：1 滤波字节(0) + 1 字节位图 0b10101010 = 索引 1,0,1,0,1,0,1,0
        var png = BuildPng(8, 1, 1, 3,
            [255, 255, 255, 255, 0, 0], [0],
            [0, 0b1010_1010]);
        var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.Equal(8, bmp!.Width);
        Assert.Equal(1, bmp.Height);
        for (int x = 0; x < 8; x++)
        {
            int k = x * 4;
            if (x % 2 == 0)
            {
                Assert.Equal(255, bmp.Pixels[k]);
                Assert.Equal(0, bmp.Pixels[k + 1]);
                Assert.Equal(0, bmp.Pixels[k + 2]);
                Assert.Equal(255, bmp.Pixels[k + 3]);
            }
            else Assert.Equal(0, bmp.Pixels[k + 3]); // 透明
        }
    }

    [Fact]
    public void Decode_2BitPalette_ExtractsFourIndices()
    {
        // 2-bit: 4 像素 M 0 1 2 3 -> 0b00_01_10_11 = 0x1B
        byte[] palette = [0, 0, 0, 255, 0, 0, 0, 255, 255, 255, 255, 255];
        var png = BuildPng(4, 1, 2, 3, palette, null, [0, 0x1B]);
        var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.Equal(4, bmp!.Width);
        Assert.Equal((byte)0, bmp.Pixels[0]);
        Assert.Equal((byte)255, bmp.Pixels[3]); // 无 tRNS 时全不透明
        Assert.Equal((byte)255, bmp.Pixels[4]); // 索引 1 红 (R=255)
        Assert.Equal((byte)255, bmp.Pixels[8 + 1]); // 索引 2 绿 (G=255)
        Assert.Equal((byte)255, bmp.Pixels[12 + 2]); // 索引 3 蓝 (B=255)
    }

    [Fact]
    public void Decode_4BitPalette_ExtractsTwoIndices()
    {
        // 4-bit: 2 像素 M 0 15 -> 0x0F；调色板仅 1 项，索引 15 越界为透明
        byte[] palette = [0, 0, 0];
        var png = BuildPng(2, 1, 4, 3, palette, null, [0, 0x0F]);
        var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.Equal(2, bmp!.Width);
        Assert.Equal((byte)255, bmp.Pixels[3]); // 索引 0 有效且不透明
        Assert.Equal((byte)0, bmp.Pixels[4 + 3]); // 索引 15 越界 → 透明
    }

    [Fact]
    public void Decode_1BitGrayscale_ExpandsToFullRange()
    {
        // 1-bit 灰度：2 像素 0,1（MSB 优先）-> 0b0100_0000；tRNS 存 2 字节大端原始样本值，[0,0] 令样本 0 透明
        var png = BuildPng(2, 1, 1, 0, [], [0, 0], [0, 0b0100_0000]);
        var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.Equal((byte)0, bmp!.Pixels[0]);
        Assert.Equal((byte)0, bmp.Pixels[3]); // 样本 0 透明
        Assert.Equal((byte)255, bmp.Pixels[4]);
        Assert.Equal((byte)255, bmp.Pixels[7]);
    }

    [Fact]
    public void Decode_16BitRgba_TakesHighByte()
    {
        // 1 像素 RGBA 16-bit: R=0xFF00, G=0x8000, B=0x0000, A=0xFFFF
        byte[] scan = [0, 0xFF, 0, 0x80, 0, 0, 0, 0xFF, 0xFF];
        var png = BuildPng(1, 1, 16, 6, [], null, scan);
        var bmp = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(png);
        Assert.NotNull(bmp);
        Assert.Equal(0xFF, bmp!.Pixels[0]);
        Assert.Equal(0x80, bmp.Pixels[1]);
        Assert.Equal(0x00, bmp.Pixels[2]);
        Assert.Equal(0xFF, bmp.Pixels[3]);
    }

    [Fact]
    public void Render_TransFlagUnitClipBox_DoesNotScaleClipOutOfCanvas()
    {
        // zsbk.ofd 模板底图写法：ImageObject CTM="50 0 0 50 0 0" Boundary="10 10 50 50"，
        // Clips TransFlag="true" 且 Area/Path 为单位盒 1×1、AbbreviatedData 为单位正方形。
        // 旧实现重复叠加 Boundary 缩放且 Translate 在 CTM 之后，裁剪区飞到百万像素级，整幅底图消失。
        var basePng = BuildPng(4, 4, 8, 2, [], null,
            BuildSolidRgbScanlines(4, 4, 200, 190, 170));
        var dir = Path.Combine(Path.GetTempPath(), "netofd_clip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var ofd = Path.Combine(dir, "clip.ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res><MultiMedias>" +
                "<MultiMedia ID=\"10\" Type=\"Image\" Format=\"PNG\"><MediaFile>Res/bg.png</MediaFile></MultiMedia>" +
                "</MultiMedias></Res>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<ImageObject ID=\"3\" CTM=\"50 0 0 50 0 0\" Boundary=\"10 10 50 50\" ResourceID=\"10\">" +
                "<Clips TransFlag=\"true\"><Clip><Area><Path Boundary=\"0 0 1 1\" Fill=\"true\">" +
                "<AbbreviatedData>M 0 1 L 1 1 L 1 0 L 0 0 C </AbbreviatedData>" +
                "</Path></Area></Clip></Clips></ImageObject>" +
                "</Layer></Content></Page>"),
            ["Doc_0/Res/bg.png"] = basePng,
        };
        using (var fs = File.Create(ofd))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }

        var outDir = Path.Combine(dir, "out");
        using (var exporter = new ImageExporter(ofd, outDir, "png", 3.779527559))
            exporter.Export();
        var rendered = NetOfd.Core.Imaging.ManagedPngDecoder.Decode(File.ReadAllBytes(Path.Combine(outDir, "0.png")));
        Assert.NotNull(rendered);
        // 底图覆盖 (10,10)-(60,60) mm ≈ (38,38)-(227,227) px，中心应为米色而非白色
        int cx = rendered!.Width / 4, cy = rendered.Height / 4;
        var (r, g, b, a) = rendered.GetPixel(cx, cy);
        Assert.Equal(255, a);
        Assert.True(r < 230 && g < 230 && b < 230, $"底图被裁空，中心像素=({r},{g},{b},{a})");
    }

    private static byte[] BuildSolidRgbScanlines(int w, int h, byte r, byte g, byte b)
    {
        var result = new byte[h * (1 + w * 3)];
        for (int y = 0; y < h; y++)
        {
            int off = y * (1 + w * 3);
            result[off] = 0; // filter None
            for (int x = 0; x < w; x++)
            {
                result[off + 1 + x * 3] = r;
                result[off + 2 + x * 3] = g;
                result[off + 3 + x * 3] = b;
            }
        }
        return result;
    }
}
