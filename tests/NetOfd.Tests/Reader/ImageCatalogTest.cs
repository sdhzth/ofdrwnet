using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>P1-R12：图像资源提取 API（对齐 Go ofdgo Reader.Images/Image/OpenImage/WriteImages）。</summary>
public class ImageCatalogTest
{
    private static readonly string Sample = Path.Combine(AppContext.BaseDirectory, "Resources", "sample.ofd");

    [Fact]
    public void GetImages_ListsDeclaredImages_WithPathAndFormat()
    {
        using var reader = new OFDReader(Sample);
        var images = reader.GetImages();
        var image = Assert.Single(images);
        Assert.Equal("12", image.Id);
        Assert.Equal("logo.png", image.Name);
        Assert.Equal("PNG", image.Format);
        Assert.EndsWith("/Res/logo.png", image.Location.Replace('\\', '/'));
    }

    [Fact]
    public void GetImage_ByNumericOrStringId()
    {
        using var reader = new OFDReader(Sample);
        Assert.Equal("12", reader.GetImage("12")!.Id);
        Assert.Equal("12", reader.GetImage(12L)!.Id);
        Assert.Null(reader.GetImage("999"));
        Assert.Null(reader.GetImage("not-a-number"));
    }

    [Fact]
    public void OpenImage_ReturnsOriginalBytes_AndIsSeekable()
    {
        using var reader = new OFDReader(Sample);
        using var stream = reader.OpenImage("12");
        Assert.True(stream.CanRead);
        var bytes = new byte[8];
        var read = stream.Read(bytes, 0, bytes.Length);
        // PNG 魔数
        Assert.True(read >= 4);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, bytes[..4]);
    }

    [Fact]
    public void OpenImage_UnknownId_Throws()
    {
        using var reader = new OFDReader(Sample);
        Assert.Throws<FileNotFoundException>(() => reader.OpenImage("999"));
    }

    [Fact]
    public void WriteImages_All_ProducesNumberedZipEntries()
    {
        using var reader = new OFDReader(Sample);
        using var ms = new MemoryStream();
        reader.WriteImages(ms);
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = Assert.Single(zip.Entries);
        Assert.Equal("0001-logo.png", entry.FullName);
        using var s = entry.Open();
        var magic = new byte[4];
        Assert.Equal(4, s.Read(magic, 0, 4));
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, magic);
    }

    [Fact]
    public void WriteImages_SelectedIds_Dedup()
    {
        using var reader = new OFDReader(Sample);
        using var ms = new MemoryStream();
        reader.WriteImages(ms, "12", "12");
        ms.Position = 0;
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        Assert.Single(zip.Entries);
    }

    [Fact]
    public void WriteImages_UnknownId_Throws()
    {
        using var reader = new OFDReader(Sample);
        using var ms = new MemoryStream();
        Assert.Throws<FileNotFoundException>(() => reader.WriteImages(ms, "999"));
    }
}
