using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// J2：OFD 渲染路径的 ImageMask 合成（对齐 Java ResourceManage.getImage + ImageUtils.renderMask）。
/// PDF 路径由 P1-P6 NativePdfImageMaskTest 覆盖；此处验证 Skia 位图渲染。
/// </summary>
public class ImageMaskCompositeTest
{
    private static byte[] SolidPng(SKColor color, int size = 8)
    {
        using var bmp = new SKBitmap(size, size);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(color);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static string BuildOfd(SKColor maskColor, int maskSize = 8)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_j2_mask_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "mask.ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res>" +
                "<MultiMedias>" +
                "<MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/main.png</MediaFile></MultiMedia>" +
                "<MultiMedia ID=\"11\" Type=\"Image\"><MediaFile>Res/mask.png</MediaFile></MultiMedia>" +
                "</MultiMedias></Res>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<ImageObject ID=\"3\" Boundary=\"10 10 50 50\" ResourceID=\"10\" ImageMask=\"11\"/>" +
                "</Layer></Content></Page>"),
            ["Doc_0/Res/main.png"] = SolidPng(SKColors.Red),
            ["Doc_0/Res/mask.png"] = SolidPng(maskColor, maskSize),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return path;
    }

    private static SKColor RenderCenterPixel(string ofdPath)
    {
        var dir = Path.GetDirectoryName(ofdPath)!;
        using var exporter = new ImageExporter(ofdPath, dir, "png", 10);
        exporter.Export(0);
        var files = Directory.GetFiles(dir, "*.png");
        using var bmp = SKBitmap.Decode(File.ReadAllBytes(files[0]));
        Assert.NotNull(bmp);
        return bmp.GetPixel(bmp.Width / 2, bmp.Height / 2);
    }

    [Fact]
    public void GrayMask_KeepsMainImagePixels()
    {
        var ofd = BuildOfd(new SKColor(128, 128, 128));
        var pixel = RenderCenterPixel(ofd);
        Assert.Equal(255, pixel.Red);
        Assert.Equal(0, pixel.Green);
        Assert.Equal(0, pixel.Blue);
        Assert.Equal(255, pixel.Alpha);
    }

    [Fact]
    public void WhiteMask_TransparentOutMainImagePixels()
    {
        var ofd = BuildOfd(new SKColor(255, 255, 255));
        var pixel = RenderCenterPixel(ofd);
        // 蒙版灰度 > 244 → 透明；渲染背景为白色（ConverterOptions 默认）
        Assert.Equal(255, pixel.Red);
        Assert.Equal(255, pixel.Green);
        Assert.Equal(255, pixel.Blue);
    }

    [Fact]
    public void MismatchedMaskSize_FallsBackToOriginalImage()
    {
        var ofd = BuildOfd(new SKColor(255, 255, 255), maskSize: 4);
        var pixel = RenderCenterPixel(ofd);
        // Java ImageUtils.renderMask：尺寸不一致直接返回原图 —— 主图红色仍应可见
        Assert.Equal(255, pixel.Red);
        Assert.Equal(255, pixel.Alpha);
    }
}
