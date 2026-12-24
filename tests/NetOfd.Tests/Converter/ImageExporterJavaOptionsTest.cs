using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>对齐 Java CanvasImageExporter 的导出选项：旋转/质量/像素上限/命名模板/序号基准/尺寸快照。</summary>
public class ImageExporterJavaOptionsTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_image_exporter_java_options");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string MakeOfd(string name)
    {
        var path = Path.Combine(OutDir(), name);
        using var doc = new OFDDoc(path);
        doc.Add(new Paragraph().AddText("Java options alignment").SetFontSize(12d));
        return path;
    }

    [Fact]
    public void Rotation90_SwapsOutputDimensions()
    {
        var ofd = MakeOfd("rot90.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "rot90"), "png", ppm: 5);
        exporter.Rotation = 90;
        var path = Assert.Single(exporter.Export());
        var bmp = SKBitmapLoader.Load(path);
        Assert.Equal(1485, bmp.Width);  // 297mm * 5
        Assert.Equal(1050, bmp.Height); // 210mm * 5
        Assert.Equal(90, exporter.ImageInfos.Single().Rotation);
    }

    [Fact]
    public void Rotation_InvalidValue_IsIgnored()
    {
        var ofd = MakeOfd("rotbad.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "rotbad"), "png", ppm: 5);
        exporter.Rotation = 45;
        Assert.Equal(0, exporter.Rotation);
        exporter.Rotation = -90;
        Assert.Equal(270, exporter.Rotation);
    }

    [Fact]
    public void FilenamePattern_AndSequenceBase_AreApplied()
    {
        var ofd = MakeOfd("names.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "names"), "png", ppm: 5);
        exporter.FilenamePattern = "page-%02d";
        exporter.FilenameIndexBase = ImageIndexBase.Sequence;
        var path = Assert.Single(exporter.Export(0));
        Assert.Equal("page-00.png", Path.GetFileName(path));
    }

    [Fact]
    public void MaxPixels_OverLimit_Throws()
    {
        var ofd = MakeOfd("maxpx.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "maxpx"), "png", ppm: 5);
        exporter.MaxPixels = 1000;
        var ex = Assert.Throws<InvalidDataException>(() => exporter.Export());
        Assert.Contains("MaxPixels", ex.Message);
    }

    [Fact]
    public void JpegQuality_ClampsAndAffectsBytes()
    {
        var ofd = MakeOfd("jpgq.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "jpgq"), "jpg", ppm: 5);
        exporter.JpegQuality = 2.0;
        Assert.Equal(1.0, exporter.JpegQuality);
        var high = Assert.Single(exporter.Export());
        var highBytes = File.ReadAllBytes(high);

        using var lowExporter = new ImageExporter(ofd, Path.Combine(OutDir(), "jpgq2"), "jpg", ppm: 5);
        lowExporter.JpegQuality = 0.1;
        var low = Assert.Single(lowExporter.Export());
        Assert.True(File.ReadAllBytes(low).Length < highBytes.Length, "低质量 JPG 应更小");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no-placeholder")]
    [InlineData("a-%d-%d")]
    [InlineData("sub/%d")]
    public void InvalidFilenamePattern_Throws(string? pattern)
    {
        var ofd = MakeOfd("patbad.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "patbad"), "png", ppm: 5);
        Assert.Throws<ArgumentException>(() => exporter.FilenamePattern = pattern!);
    }

    [Fact]
    public void ImageInfos_RecordsSizeAndPpm()
    {
        var ofd = MakeOfd("info.ofd");
        using var exporter = new ImageExporter(ofd, Path.Combine(OutDir(), "info"), "png", ppm: 5);
        exporter.Export();
        var info = Assert.Single(exporter.ImageInfos);
        Assert.Equal(1050, info.Width);
        Assert.Equal(1485, info.Height);
        Assert.Equal(5, info.Ppm);
    }
}
