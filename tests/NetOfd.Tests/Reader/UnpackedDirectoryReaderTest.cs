using System.IO.Compression;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>P1-J：从已解压目录直接构造 OFDReader（对齐 Java OFDReader(File dir)）。</summary>
public class UnpackedDirectoryReaderTest
{
    [Fact]
    public void FromDirectory_ShouldReadSamePagesAsZipReader()
    {
        var ofd = Path.Combine(Path.GetTempPath(), "netofd_p1j_" + Guid.NewGuid().ToString("N") + ".ofd");
        var dir = Path.Combine(Path.GetTempPath(), "netofd_p1j_dir_" + Guid.NewGuid().ToString("N"));
        if (File.Exists(ofd)) File.Delete(ofd);
        Directory.CreateDirectory(dir);
        try
        {
            using (var doc = new OFDDoc(ofd))
                for (int i = 0; i < 2; i++)
                {
                    doc.AddPage();
                    doc.Add(new Paragraph().AddText("解压目录 Reader 测试").SetFontSize(9d));
                }
            ZipFile.ExtractToDirectory(ofd, dir);

            using var fromZip = new OFDReader(ofd);
            using var fromDir = OFDReader.FromDirectory(dir);
            Assert.Equal(fromZip.GetPageCount(), fromDir.GetPageCount());
            Assert.Equal(2, fromDir.GetPageCount());
            Assert.NotNull(fromDir.GetPage(0));
        }
        finally
        {
            if (File.Exists(ofd)) File.Delete(ofd);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
