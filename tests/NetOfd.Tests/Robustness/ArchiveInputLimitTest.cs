using System.IO.Compression;
using System.Text;
using NetOfd.Archive;
using NetOfd.Archive.Convert;
using NetOfd.Core;
using Xunit;

namespace NetOfd.Tests.Robustness;

/// <summary>
/// P0-4：ArchiveContext / ArchiveWorkspace 必须复用 OfdZipGuard 的输入有界化，
/// 不得再裸调 ZipFile.OpenRead / CopyTo 造成 zip bomb 或超大条目 OOM。
/// </summary>
public class ArchiveInputLimitTest
{
    private static byte[] MakeZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var za = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
            {
                var e = za.CreateEntry(name, CompressionLevel.NoCompression);
                using var s = e.Open();
                s.Write(data, 0, data.Length);
            }
        return ms.ToArray();
    }

    [Fact]
    public void ArchiveContext_ShouldApplyInputLimits()
    {
        var zip = MakeZip(("OFD.xml", Encoding.UTF8.GetBytes("<OFD />")), ("big.dat", new byte[2048]));
        var opt = new OfdInputOptions { MaxEntryBytes = 1024 };
        Assert.Throws<OfdInputLimitException>(() => new ArchiveContext(zip, opt));
    }

    [Fact]
    public void ArchiveWorkspace_ShouldApplyInputLimits()
    {
        var zip = MakeZip(("OFD.xml", Encoding.UTF8.GetBytes("<OFD />")), ("big.dat", new byte[2048]));
        var opt = new OfdInputOptions { MaxEntryBytes = 1024 };
        Assert.Throws<OfdInputLimitException>(() => new ArchiveWorkspace(zip, opt));
    }

    [Fact]
    public void ArchiveContext_ShouldKeepNormalZipPathKeys()
    {
        var xml = Encoding.UTF8.GetBytes("<OFD />");
        var zip = MakeZip(("OFD.xml", xml), ("dir/a.png", new byte[] { 1, 2, 3 }));
        using var ctx = new ArchiveContext(zip);
        Assert.Equal(xml, ctx.GetBytes("/OFD.xml"));
        Assert.NotNull(ctx.GetBytes("/dir/a.png"));
    }
}
