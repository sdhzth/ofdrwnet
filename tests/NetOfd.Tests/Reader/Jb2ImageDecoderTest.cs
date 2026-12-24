using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>J1：JBIG2（.jb2/.gbig2）解码及 ResourceManage 接入测试。</summary>
public class Jb2ImageDecoderTest
{
    private const string Ns = "http://www.ofdspec.org/2016";
    private static readonly string Sample = Path.Combine(AppContext.BaseDirectory, "Resources", "examplepicture_nl.jb2");

    [Fact]
    public void IsJbig2_MagicOnly()
    {
        Assert.True(Jb2ImageDecoder.IsJbig2(new byte[] { 0x97, 0x4A, 0x42, 0x32, 0x0D, 0x0A, 0x1A, 0x0A, 1 }));
        Assert.False(Jb2ImageDecoder.IsJbig2(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }));
        Assert.False(Jb2ImageDecoder.IsJbig2(Array.Empty<byte>()));
        Assert.False(Jb2ImageDecoder.IsJbig2(null));
    }

    [Fact]
    public void RealJbig2_DecodesTo96x96Png()
    {
        var raw = File.ReadAllBytes(Sample);
        var png = Jb2ImageDecoder.TryDecodeToPng(raw);
        Assert.NotNull(png);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
        using var bitmap = SKBitmap.Decode(png);
        Assert.NotNull(bitmap);
        Assert.Equal(96, bitmap.Width);
        Assert.Equal(96, bitmap.Height);
    }

    [Fact]
    public void Decode_IsCachedByIdentity()
    {
        var raw = File.ReadAllBytes(Sample);
        var a = Jb2ImageDecoder.TryDecodeToPng(raw);
        var b = Jb2ImageDecoder.TryDecodeToPng(raw);
        Assert.Same(a, b);
    }

    [Fact]
    public void MalformedStream_ReturnsNull_NoThrow()
    {
        var broken = new byte[] { 0x97, 0x4A, 0x42, 0x32, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0, 0 };
        Assert.Null(Jb2ImageDecoder.TryDecodeToPng(broken));
    }

    [Fact]
    public void ResourceManage_GetImageData_DecodesJbig2Resource()
    {
        var path = Path.Combine(Path.GetTempPath(), "netofd_jb2_" + Guid.NewGuid().ToString("N") + ".ofd");
        var jb2 = File.ReadAllBytes(Sample);
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string name, string xml) => AddEntry(zip, name, Encoding.UTF8.GetBytes(xml));
            Add("OFD.xml", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ofd:OFD xmlns:ofd="{Ns}" Version="1.2" DocType="OFD"><ofd:DocBody><ofd:DocRoot>Doc_0/Document.xml</ofd:DocRoot></ofd:DocBody></ofd:OFD>
                """);
            Add("Doc_0/Document.xml", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ofd:Document xmlns:ofd="{Ns}"><ofd:CommonData><ofd:MaxUnitID>10</ofd:MaxUnitID><ofd:DocumentRes>DocumentRes.xml</ofd:DocumentRes></ofd:CommonData><ofd:Pages><ofd:Page ID="1" BaseLoc="Pages/Page_0/Content.xml"/></ofd:Pages></ofd:Document>
                """);
            Add("Doc_0/Pages/Page_0/Content.xml", $"""<?xml version="1.0"?><ofd:Page xmlns:ofd="{Ns}"/>""");
            Add("Doc_0/DocumentRes.xml", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <ofd:Res xmlns:ofd="{Ns}"><ofd:MultiMedias><ofd:MultiMedia ID="3" Type="Image" Format="JBIG2"><ofd:MediaFile>Res/img.jb2</ofd:MediaFile></ofd:MultiMedia></ofd:MultiMedias></ofd:Res>
                """);
            using var s = zip.CreateEntry("Doc_0/Res/img.jb2").Open();
            s.Write(jb2, 0, jb2.Length);
        }
        using (var reader = new OFDReader(path))
        {
            var mm = reader.GetResourceManager().GetMultiMedia(3);
            Assert.NotNull(mm);
            var data = reader.GetResourceManager().GetImageData(mm!);
            Assert.NotNull(data);
            Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, data![..4]);
            using var bmp = SKBitmap.Decode(data);
            Assert.NotNull(bmp);
            Assert.Equal(96, bmp.Width);
        }
        File.Delete(path);
    }

    private static void AddEntry(ZipArchive zip, string name, byte[] bytes)
    {
        using var s = zip.CreateEntry(name).Open();
        s.Write(bytes, 0, bytes.Length);
    }
}
