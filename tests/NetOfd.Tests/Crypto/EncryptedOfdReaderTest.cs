using System;
using System.IO;
using NetOfd.Crypto;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Crypto;

/// <summary>
/// P1-R3 回归：加密 OFD 可通过 Reader 层直接打开（内存中解密，不落地明文副本）。
/// 修复前必须先 OfdDecryptor.Decrypt 到临时文件再 new OFDReader。
/// </summary>
public class EncryptedOfdReaderTest
{
    [Fact]
    public void Open_WithPassword_ShouldReadEncryptedDocumentInline()
    {
        var src = BuildSampleOfd();
        var enc = Path.Combine(Path.GetTempPath(), "netofd_r1_enc_" + Guid.NewGuid().ToString("N") + ".ofd");
        try
        {
            using (new OfdEncryptor(src, enc)
                       .AddUser(new UserPasswordEncryptor("张三", "12345678"))
                       .Encrypt()) { }

            // 内存直读：无需中间明文文件
            using var reader = EncryptedOfdReader.Open(enc, "张三", "12345678");
            Assert.Equal(2, reader.GetPageCount());
            Assert.NotNull(reader.GetPageByNum(2));
        }
        finally { File.Delete(src); File.Delete(enc); }
    }

    [Fact]
    public void Open_FromBytes_ShouldWork()
    {
        var src = BuildSampleOfd();
        var enc = Path.Combine(Path.GetTempPath(), "netofd_r1_enc2_" + Guid.NewGuid().ToString("N") + ".ofd");
        try
        {
            using (new OfdEncryptor(src, enc)
                       .AddUser(new UserPasswordEncryptor("张三", "12345678"))
                       .Encrypt()) { }
            byte[] bytes = File.ReadAllBytes(enc);
            using var reader = EncryptedOfdReader.Open(bytes, new UserPasswordDecryptor("张三", "12345678"));
            Assert.Equal(2, reader.GetPageCount());
        }
        finally { File.Delete(src); File.Delete(enc); }
    }

    private static string BuildSampleOfd()
    {
        var path = Path.Combine(Path.GetTempPath(), "netofd_r1_src_" + Guid.NewGuid().ToString("N") + ".ofd");
        using var doc = new OFDDoc(path);
        doc.AddPage();
        doc.Add(new Paragraph().AddText("加密测试内容").SetFontSize(10d));
        doc.AddPage();
        doc.Add(new Paragraph().AddText("第二页内容").SetFontSize(8d));
        return path;
    }
}
