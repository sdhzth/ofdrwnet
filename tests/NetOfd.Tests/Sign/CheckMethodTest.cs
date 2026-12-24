using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>
/// P1-S5 回归：References/@CheckMethod 摘要算法读写两侧互操作。
/// <para>此前 NetOfd 写侧固定 SM3、验签固定 SM3，导致以 SHA256 等算法签发的 OFD 被误判篡改。</para>
/// </summary>
public class CheckMethodTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_checkmethod_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] BuildSampleOfd()
    {
        var path = Path.Combine(OutDir(), "Sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("CheckMethod 摘要互操作测试").SetFontSize(8d));
        return File.ReadAllBytes(path);
    }

    private static (Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair Kp, Org.BouncyCastle.X509.X509Certificate Cert) MakeKeys()
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        return (kp, CertUtil.GenerateSelfSignedSm2("NetOfd CheckMethod Test", kp));
    }

    private static string? ReadCheckMethod(byte[] signedOfd)
    {
        using var ms = new MemoryStream(signedOfd);
        using var za = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = za.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/') == "Doc_0/Signs/Sign_1/Signature.xml");
        Assert.NotNull(entry);
        using var s = entry!.Open();
        var doc = XDocument.Load(s);
        return doc.Root?.Element(SignatureModels.Ns + "SignedInfo")?
            .Element(SignatureModels.Ns + "References")?.Attribute("CheckMethod")?.Value;
    }

    [Theory]
    [InlineData(SignatureDigest.Sm3)]
    [InlineData("SHA256")]
    [InlineData("SHA1")]
    [InlineData(SignatureDigest.Md5)]
    public void Sign_WithCheckMethod_VerifyShouldUseSameDigest(string method)
    {
        var ofd = BuildSampleOfd();
        var (kp, cert) = MakeKeys();
        var signed = OfdSigner.Sign(ofd, kp, cert, "2026-12-17 10:00:00", checkMethod: method);

        Assert.Equal(method, ReadCheckMethod(signed));
        var result = OfdValidator.Verify(signed);
        Assert.True(result.AllValid, $"{method}: {result.Error} / " +
            string.Join(" | ", result.Signatures.Select(s => s.Error)));
        Assert.Equal(0, result.Signatures[0].ReferenceMismatch);
    }

    [Theory]
    [InlineData("SHA224", "23097d223405d8228642a477bda255b32aadbce4bda0b3f7e36c9da7")]
    [InlineData("SHA512-224", "4634270f707b6a54daae7530460842e20e37ed265ceee9a43e8924aa")]
    [InlineData("SHA512-256", "53048e2681941ef99b2e29b76b4c7dabe4c2d0c634fc6d46e0e2f13107e7af23")]
    public void TruncatedShaAlgorithms_ShouldUseRealDigestNotTruncation(string method, string expectedHex)
    {
        // P0-1：这些算法此前用 SHA256/SHA512 + 短缓冲区实现，必抛 ArgumentException。
        var actual = SignatureDigest.Compute(method, System.Text.Encoding.ASCII.GetBytes("abc"));
        Assert.Equal(Convert.FromHexString(expectedHex), actual);
        Assert.Equal(expectedHex.Length / 2, SignatureDigest.DigestSize(method));
    }

    [Fact]
    public void SignatureDigest_ShouldResolveAliasesAndMatchBcl()
    {
        var data = System.Text.Encoding.UTF8.GetBytes("摘要算法互操作");
        Assert.Equal(SignatureDigest.Sm3, SignatureDigest.Canonical("1.2.156.10197.1.401"));
        Assert.Equal("SHA256", SignatureDigest.Canonical("sha-256"));
        Assert.Equal(SignatureDigest.Md5, SignatureDigest.Canonical("1.2.840.113549.2.5"));
        Assert.Null(SignatureDigest.Canonical("UNKNOWN-ALG"));

        Assert.Equal(System.Security.Cryptography.SHA256.HashData(data),
            SignatureDigest.Compute("SHA256", data));
        Assert.Equal(System.Security.Cryptography.MD5.HashData(data),
            SignatureDigest.Compute("MD5", data));
        Assert.Equal(32, SignatureDigest.DigestSize("SHA256"));
        Assert.Equal(16, SignatureDigest.DigestSize("MD5"));

        // 未声明 CheckMethod 时同时尝试 MD5（Java/Go 缺省）与 SM3（历史 NetOfd）
        var candidates = SignatureDigest.Candidates(null);
        Assert.Contains(SignatureDigest.Md5, candidates);
        Assert.Contains(SignatureDigest.Sm3, candidates);
        Assert.Equal(["SHA256"], SignatureDigest.Candidates("SHA256"));
    }
}
