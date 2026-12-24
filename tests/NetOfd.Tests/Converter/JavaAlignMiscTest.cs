using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Converter;
using NetOfd.Graphics2D;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>A2 附件写入 / A4 选择性加密过滤器 / A6 印章白底清理 的基础回归。</summary>
public class JavaAlignMiscTest
{
    private static readonly XNamespace Ns = "http://www.ofdspec.org/2016";

    [Fact]
    public void GraphicsDocument_AddAttachment_WritesAttachmentsXmlAndResource()
    {
        string ofdPath = Path.Combine(Path.GetTempPath(), "netofd_g2d_attach.ofd");
        string srcPath = Path.Combine(Path.GetTempPath(), "netofd_attach_src.txt");
        if (File.Exists(ofdPath)) File.Delete(ofdPath);
        File.WriteAllText(srcPath, "attachment payload");

        using (var doc = OFDGraphicsDocument.Create(ofdPath))
        {
            doc.NewPage();
            string id = doc.AddAttachment(srcPath);
            Assert.False(string.IsNullOrEmpty(id));
        }
        File.Delete(srcPath);

        using var ms = new MemoryStream(File.ReadAllBytes(ofdPath));
        using var za = new ZipArchive(ms, ZipArchiveMode.Read);
        var names = za.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
        Assert.Contains("Doc_0/Attachments.xml", names);
        Assert.Contains("Doc_0/Res/netofd_attach_src.txt", names);

        var attEntry = za.Entries.First(e => e.FullName.Replace('\\', '/') == "Doc_0/Attachments.xml");
        using var sr = new StreamReader(attEntry.Open(), Encoding.UTF8);
        var root = XDocument.Parse(sr.ReadToEnd()).Root!;
        var att = root.Element(Ns + "Attachment");
        Assert.NotNull(att);
        Assert.Equal("netofd_attach_src.txt", att!.Attribute("Name")?.Value);
        Assert.Equal("/Doc_0/Res/netofd_attach_src.txt", att.Element(Ns + "FileLoc")?.Value);

        var docEntry = za.Entries.First(e => e.FullName.Replace('\\', '/') == "Doc_0/Document.xml");
        using var dr = new StreamReader(docEntry.Open(), Encoding.UTF8);
        var docRoot = XDocument.Parse(dr.ReadToEnd()).Root!;
        Assert.Equal("Attachments.xml", docRoot.Element(Ns + "Attachments")?.Value);
    }

    [Fact]
    public void ClearWhiteBackground_TransparentizesLightPixels_KeepsDarkPixels()
    {
        using var bmp = new SKBitmap(2, 1, SKColorType.Bgra8888, SKAlphaType.Premul);
        bmp.SetPixel(0, 0, SKColors.White);                    // gray 255 -> 透明
        bmp.SetPixel(1, 0, new SKColor(200, 0, 0, 255));         // gray ~39 -> 保留
        Assert.True(StampBackgroundCleaner.Clear(bmp, 244));
        Assert.Equal((byte)0, bmp.GetPixel(0, 0).Alpha);
        var red = bmp.GetPixel(1, 0);
        Assert.Equal((byte)255, red.Alpha);
        Assert.Equal((byte)200, red.Red);

        // 纯托管重载结果必须与 Skia 路径逐像素一致
        var rgba = new byte[2 * 4];
        rgba[0] = 255; rgba[1] = 255; rgba[2] = 255; rgba[3] = 255;  // 白
        rgba[4] = 200; rgba[5] = 0; rgba[6] = 0; rgba[7] = 255;        // 红
        Assert.True(StampBackgroundCleaner.Clear(rgba, 2, 1, 244));
        Assert.Equal((byte)0, rgba[3]);
        Assert.Equal((byte)255, rgba[7]);
        Assert.Equal((byte)200, rgba[4]);
    }

    [Fact]
    public void Encryptor_ContainerFileFilter_ApiIsAvailable()
    {
        using var encryptor = new NetOfd.Crypto.OfdEncryptor("in.ofd", "out.ofd");
        var result = encryptor
            .SetContainerFileFilter((containerPath, absPath)
                => !containerPath.EndsWith("skip.dat", StringComparison.OrdinalIgnoreCase))
            .SetParameters(new NetOfd.Core.Signatures.Parameters()
                .AddParameter("Scope", "Partial"));
        Assert.Same(encryptor, result);
        Assert.True(encryptor.SetContainerFileFilter(null) is not null);
    }
}
