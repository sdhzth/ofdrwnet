using System.IO.Compression;
using System.Text;
using NetOfd.Core;
using Xunit;

namespace NetOfd.Tests.Robustness;

/// <summary>
/// P0-稳定：输入/OFD 包读取资源上限测试（zip bomb / 超大条目 / 输入过大）。
/// </summary>
public class OfdInputLimitTest
{
    private static byte[] MakeZip(params (string Name, byte[] Data)[] entries)
    {
        using var ms = new MemoryStream();
        using (var za = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var e = za.CreateEntry(name, CompressionLevel.NoCompression);
                using var s = e.Open();
                s.Write(data, 0, data.Length);
            }
        }
        return ms.ToArray();
    }

    [Fact]
    public void ReadAll_ShouldRejectOversizedInput()
    {
        var zip = MakeZip(("a.txt", new byte[16]));
        var opt = new OfdInputOptions { MaxInputBytes = zip.Length - 1 };
        Assert.Throws<OfdInputLimitException>(() => OfdZipGuard.ReadAll(zip, opt));
    }

    [Fact]
    public void ReadAll_ShouldRejectTooManyEntries()
    {
        var zip = MakeZip(("a", new byte[1]), ("b", new byte[1]), ("c", new byte[1]));
        var opt = new OfdInputOptions { MaxEntries = 2 };
        Assert.Throws<OfdInputLimitException>(() => OfdZipGuard.ReadAll(zip, opt));
    }

    [Fact]
    public void ReadAll_ShouldRejectOversizedEntry()
    {
        var zip = MakeZip(("a.txt", new byte[1024]));
        var opt = new OfdInputOptions { MaxEntryBytes = 512 };
        Assert.Throws<OfdInputLimitException>(() => OfdZipGuard.ReadAll(zip, opt));
    }

    [Fact]
    public void ReadAll_ShouldRejectOversizedTotal()
    {
        var zip = MakeZip(("a", new byte[300]), ("b", new byte[300]));
        var opt = new OfdInputOptions { MaxTotalUncompressedBytes = 500 };
        Assert.Throws<OfdInputLimitException>(() => OfdZipGuard.ReadAll(zip, opt));
    }

    [Fact]
    public void ReadAll_EntryLimitBoundary()
    {
        var zip = MakeZip(("a.txt", new byte[1024]));
        var exact = new OfdInputOptions { MaxEntryBytes = 1024 };
        Assert.Equal(1024, OfdZipGuard.ReadAll(zip, exact)["a.txt"].Length);
        var tight = new OfdInputOptions { MaxEntryBytes = 1023 };
        Assert.Throws<OfdInputLimitException>(() => OfdZipGuard.ReadAll(zip, tight));
    }

    [Fact]
    public void ReadAll_DefaultShouldAcceptNormalOfd()
    {
        var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><OFD />");
        var zip = MakeZip(("OFD.xml", xml));
        var map = OfdZipGuard.ReadAll(zip);
        Assert.True(map.ContainsKey("OFD.xml"));
        Assert.Equal(xml, map["OFD.xml"]);
    }

    [Fact]
    public void OfdValidator_ShouldReturnFriendlyErrorOnLimit()
    {
        var zip = MakeZip(("OFD.xml", Encoding.UTF8.GetBytes("<OFD />")));
        var opt = new OfdInputOptions { MaxInputBytes = zip.Length - 1 };
        var result = NetOfd.Sign.OfdValidator.Verify(zip, (NetOfd.Sign.SignatureValidationPolicy?)null, opt);
        Assert.False(result.AllValid);
        Assert.Contains("上限", result.Error ?? "");
    }

    [Fact]
    public void Unlimited_ShouldAllowOversizedEntry()
    {
        var zip = MakeZip(("a.txt", new byte[1024]));
        var map = OfdZipGuard.ReadAll(zip, OfdInputOptions.Unlimited);
        Assert.Equal(1024, map["a.txt"].Length);
    }

    private static byte[] WithPrefix(byte[] zip, int prefixLength)
    {
        var result = new byte[prefixLength + zip.Length];
        for (int i = 0; i < prefixLength; i++) result[i] = (byte)'X';
        Buffer.BlockCopy(zip, 0, result, prefixLength, zip.Length);
        return result;
    }

    [Fact]
    public void FindLocalHeaderOffset_LocatesPrefixAndHandlesMissing()
    {
        var zip = MakeZip(("OFD.xml", new byte[8]));
        Assert.Equal(0, OfdZipGuard.FindLocalHeaderOffset(zip));
        Assert.Equal(777, OfdZipGuard.FindLocalHeaderOffset(WithPrefix(zip, 777)));
        Assert.Equal(-1, OfdZipGuard.FindLocalHeaderOffset(new byte[] { 1, 2, 3 }));
    }

    [Fact]
    public void ReadAll_BytesWithSelfExtractingPrefix_ShouldSucceed()
    {
        var xml = Encoding.UTF8.GetBytes("<OFD />");
        var withPrefix = WithPrefix(MakeZip(("OFD.xml", xml)), 4096 + 3);
        var map = OfdZipGuard.ReadAll(withPrefix);
        Assert.Equal(xml, map["OFD.xml"]);
    }

    [Fact]
    public void ReadAll_StreamWithSelfExtractingPrefix_ShouldSucceed()
    {
        var xml = Encoding.UTF8.GetBytes("<OFD />");
        var withPrefix = WithPrefix(MakeZip(("OFD.xml", xml)), 70000);
        using var ms = new MemoryStream(withPrefix, writable: false);
        var map = OfdZipGuard.ReadAll(ms);
        Assert.Equal(xml, map["OFD.xml"]);
    }
}
