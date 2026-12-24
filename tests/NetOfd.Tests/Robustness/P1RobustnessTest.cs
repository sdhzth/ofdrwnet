using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Crypto;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Pkg.Container;
using Xunit;

namespace NetOfd.Tests.Robustness;

/// <summary>第六轮 P1-G/H/I：解密失败不吞、ZipUtil 实际解压有界化与 CRC 不吞。</summary>
public class P1RobustnessTest
{
    [Fact]
    public void P1G_CorruptedEntriesMap_ShouldThrowInsteadOfSilentPlaintext()
    {
        var src = Path.Combine(Path.GetTempPath(), "netofd_p1g_src.ofd");
        var enc = Path.Combine(Path.GetTempPath(), "netofd_p1g_enc.ofd");
        if (File.Exists(src)) File.Delete(src);
        if (File.Exists(enc)) File.Delete(enc);
        using (var doc = new OFDDoc(src)) doc.Add(new Paragraph().AddText("P1-G 加密").SetFontSize(8d));
        using (new OfdEncryptor(src, enc).AddUser(new UserPasswordEncryptor("u1", "12345678")).Encrypt()) { }

        // 把 entriesmap.dat 换成一段非 XML 的随机密文：FEK 能正确恢复，但映射表解密/解析应失败。
        var tampered = Path.Combine(Path.GetTempPath(), "netofd_p1g_bad.ofd");
        using (var input = new MemoryStream(File.ReadAllBytes(enc)))
        using (var output = new MemoryStream())
        {
            using (var za = new ZipArchive(input, ZipArchiveMode.Read))
            using (var zb = new ZipArchive(output, ZipArchiveMode.Create, true))
                foreach (var e in za.Entries)
                {
                    var ne = zb.CreateEntry(e.FullName);
                    using var s = e.Open(); using var d = ne.Open();
                    if (e.FullName == "entriesmap.dat")
                    {
                        var junk = new byte[256]; new Random(1).NextBytes(junk);
                        d.Write(junk, 0, junk.Length);
                    }
                    else s.CopyTo(d);
                }
            File.WriteAllBytes(tampered, output.ToArray());
        }
        var dec = Path.Combine(Path.GetTempPath(), "netofd_p1g_dec.ofd");
        var ex = Assert.ThrowsAny<Exception>(() =>
        {
            using var d = new OfdDecryptor(tampered, dec).AddUser(new UserPasswordDecryptor("u1", "12345678"));
            d.Decrypt();
        });
        Assert.DoesNotContain("Object reference", ex.Message);
    }

    [Fact]
    public void P1I_UnZipFiles_ShouldEnforceActualEntryLimit()
    {
        // 造一个声明长度与实际解压一致的 zip，单条目上限设小，验证实际字节也受限。
        using var ms = new MemoryStream();
        using (var za = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            var e = za.CreateEntry("a.txt", CompressionLevel.NoCompression);
            using var s = e.Open();
            var data = new byte[2048]; s.Write(data, 0, data.Length);
        }
        var dir = Path.Combine(Path.GetTempPath(), "netofd_p1i_" + Guid.NewGuid().ToString("N"));
        var opt = new NetOfd.Core.OfdInputOptions { MaxEntryBytes = 1024 };
        Assert.Throws<NetOfd.Core.OfdInputLimitException>(() =>
        {
            using var src = new MemoryStream(ms.ToArray());
            ZipUtil.UnZipFiles(src, dir, opt);
        });
    }

    [Fact]
    public void P1I_CrcErrorIsNotTreatedAsTruncatedTail()
    {
        // P1-I：CRC 错误必须冒泡；"结尾不完整"才允许容错。
        var method = typeof(ZipUtil).GetMethod("IsTruncatedTailOnly",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        Assert.False((bool)method.Invoke(null, new object[] { new InvalidDataException("CRC checksum mismatch") })!);
        Assert.True((bool)method.Invoke(null, new object[] { new InvalidDataException("end of central directory record could not be found") })!);
        Assert.True((bool)method.Invoke(null, new object[] { new EndOfStreamException() })!);
    }
}
