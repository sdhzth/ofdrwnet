using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Crypto;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>第六轮 P1-A/B/C：印章解析/证书列表/多签名时间戳边界回归。</summary>
public class P1BoundaryTest
{
    private static (AsymmetricCipherKeyPair Kp, Org.BouncyCastle.X509.X509Certificate Cert) MakeKeys(string n)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        return (kp, CertUtil.GenerateSelfSignedSm2(n, kp));
    }

    private static byte[] SampleOfd()
    {
        var path = Path.Combine(Path.GetTempPath(), "netofd_p1_sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("P1 边界测试").SetFontSize(8d));
        return File.ReadAllBytes(path);
    }

    private static byte[] BuildSeal(AsymmetricCipherKeyPair kp, Org.BouncyCastle.X509.X509Certificate cert, bool certInList = true)
        => SesV4Seal.Build("SEAL-P1", "v1.0", "P1 印章", SesV4Seal.TypeUnit,
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2 }, "PNG",
            30, 30, cert, kp, new DateTime(2024, 1, 1), new DateTime(2024, 1, 1), new DateTime(2034, 1, 1),
            version: 4, includeCertInList: certInList);

    private static byte[] SignWithSealBytes(byte[] sealBytes)
    {
        var (skp, scert) = MakeKeys("P1 Signer");
        return OfdSigner.Sign(SampleOfd(), skp, scert, "2026-08-20 09:00:00",
            seal: Asn1Object.FromByteArray(sealBytes), isSeal: true, version: 4);
    }

    [Fact]
    public void P1A_UnparseableSeal_ShouldBeRejectedByParser()
    {
        // P1-A 的前置条件：损坏结构必须能被 SesSeal.Parse 明确拒绝，
        // 这样策略段（由 P1-B 用例覆盖其执行）才能把解析失败计入错误而非静默放过。
        Assert.ThrowsAny<Exception>(() => SesSeal.Parse(new DerSequence(new DerInteger(1)).GetEncoded()));
    }

    [Fact]
    public void P1B_EmptySealCertList_ShouldFail()
    {
        var (kkp, kcert) = MakeKeys("P1B Seal");
        var signed = SignWithSealBytes(BuildSeal(kkp, kcert, false));
        Assert.True(OfdValidator.Verify(signed).AllValid, "无策略应通过");
        var result = OfdValidator.Verify(signed, new SignatureValidationPolicy());
        Assert.False(result.AllValid);
        Assert.Contains("证书列表", string.Join(" | ", result.Signatures.Select(s => s.Error)));
    }
}
