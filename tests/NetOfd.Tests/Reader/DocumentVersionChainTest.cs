using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using NetOfd.Layout;
using NetOfd.Layout.Edit;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>P2-R14 文档版本链读取 API 专项（对齐 ofdgo DocumentVersionCount/DocumentVersions）。</summary>
public class DocumentVersionChainTest
{
    private static string Temp(string name)
    {
        var p = Path.Combine(Path.GetTempPath(), "netofd_verchain", name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        return p;
    }

    private static byte[] BuildSample(string name)
    {
        var path = Temp(name);
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            doc.Add(new NetOfd.Layout.Element.Paragraph().AddText("版本链样本").SetFontSize(5d));
        }
        return File.ReadAllBytes(path);
    }

    private static byte[] ReplaceEntry(byte[] ofd, string entry, string content)
    {
        using var src = new MemoryStream(ofd);
        using var za = new ZipArchive(src, ZipArchiveMode.Read);
        var entries = za.Entries.ToDictionary(e => e.FullName.Replace('\\', '/'), e => Read(e));
        entries[entry] = Encoding.UTF8.GetBytes(content);

        using var dst = new MemoryStream();
        using (var outZip = new ZipArchive(dst, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var kv in entries)
            {
                var e = outZip.CreateEntry(kv.Key);
                using var s = e.Open();
                s.Write(kv.Value);
            }
        return dst.ToArray();
    }

    private static byte[] Read(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void NoVersions_ReturnsEmpty()
    {
        var ofd = BuildSample("plain.ofd");
        using var reader = new OFDReader(new MemoryStream(ofd));
        Assert.Empty(reader.Versions());
        Assert.Equal(0, reader.DocumentVersionCount());
        Assert.Empty(reader.DocumentVersions());
    }

    [Fact]
    public void RealVersionerOutput_ReadsFullChain()
    {
        var baseOfd = BuildSample("base.ofd");
        var v1 = OfdVersioner.AddVersion(baseOfd, "初稿", out var i1);
        var v2 = OfdVersioner.AddVersion(v1, "修订稿", out var i2);
        Assert.Equal(1, i1);
        Assert.Equal(2, i2);

        using var reader = new OFDReader(new MemoryStream(v2));
        Assert.Equal(2, reader.DocumentVersionCount());
        var versions = reader.DocumentVersions();
        Assert.Equal(2, versions.Count);

        Assert.Equal("v1", versions[0].Id);
        Assert.Equal(1, versions[0].Index);
        Assert.False(versions[0].Current);
        Assert.Equal("初稿", versions[0].Name);
        Assert.Equal("Doc_0/Versions/V_1/DocVersion.xml", versions[0].Location);
        Assert.Equal("Doc_0/V_1/Document.xml", versions[0].DocRoot);
        Assert.Contains(versions[0].Files, f => f.Location == versions[0].DocRoot);

        Assert.Equal("v2", versions[1].Id);
        Assert.Equal(2, versions[1].Index);
        Assert.True(versions[1].Current);
        Assert.Equal("修订稿", versions[1].Name);
        Assert.Equal("Doc_0/Versions/V_2/DocVersion.xml", versions[1].Location);
        Assert.Equal("Doc_0/V_2/Document.xml", versions[1].DocRoot);
        // 不切换当前版本：读取器仍指向主文档页数
        Assert.Equal(1, reader.GetPageCount());
    }

    [Fact]
    public void RelativeLocations_ResolvedAgainstDescriptorDirectory()
    {
        var baseOfd = BuildSample("relative.ofd");
        var v1 = OfdVersioner.AddVersion(baseOfd, "初稿", out _);

        // 把 DocVersion.xml 中前导 '/' 改为相对路径，模拟 Go/标准写法
        var rel = @"<DocVersion ID=""v1"" Version=""1.0"" Name=""初稿"" CreationDate=""2026-01-02"">
  <FileList>
    <File ID=""fDoc"">../../V_1/Document.xml</File>
  </FileList>
  <DocRoot>../../V_1/Document.xml</DocRoot>
</DocVersion>";
        var modified = ReplaceEntry(v1, "Doc_0/Versions/V_1/DocVersion.xml", rel);

        using var reader = new OFDReader(new MemoryStream(modified));
        var info = Assert.Single(reader.DocumentVersions());
        Assert.Equal("1.0", info.Version);
        Assert.Equal("2026-01-02", info.CreationDate);
        Assert.Equal("Doc_0/V_1/Document.xml", info.DocRoot);
        Assert.Equal("Doc_0/V_1/Document.xml", Assert.Single(info.Files).Location);
    }

    [Fact]
    public void DocRootNotInFileList_ThrowsBadOFD()
    {
        var baseOfd = BuildSample("badroot.ofd");
        var v1 = OfdVersioner.AddVersion(baseOfd, "初稿", out _);
        var bad = @"<DocVersion ID=""v1"">
  <FileList><File ID=""fOther"">/Doc_0/V_1/Other.xml</File></FileList>
  <DocRoot>/Doc_0/V_1/Document.xml</DocRoot>
</DocVersion>";
        var modified = ReplaceEntry(v1, "Doc_0/Versions/V_1/DocVersion.xml", bad);

        using var reader = new OFDReader(new MemoryStream(modified));
        Assert.Throws<BadOFDException>(() => reader.DocumentVersions());
    }

    [Fact]
    public void EscapeOutOfPackage_ThrowsBadOFD()
    {
        var baseOfd = BuildSample("escape.ofd");
        var v1 = OfdVersioner.AddVersion(baseOfd, "初稿", out _);
        var bad = @"<DocVersion ID=""v1"">
  <FileList><File ID=""fDoc"">../../../../../../etc/passwd</File></FileList>
  <DocRoot>../../../../../../etc/passwd</DocRoot>
</DocVersion>";
        var modified = ReplaceEntry(v1, "Doc_0/Versions/V_1/DocVersion.xml", bad);

        using var reader = new OFDReader(new MemoryStream(modified));
        Assert.Throws<BadOFDException>(() => reader.DocumentVersions());
    }
}
