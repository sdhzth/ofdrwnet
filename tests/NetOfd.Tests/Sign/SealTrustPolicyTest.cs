using System.IO.Compression;
using System.Xml.Linq;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Crypto;
using NetOfd.Emr;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>
/// P0-S1/S4：电子印章自身签名、证书列表与有效期策略校验。
/// </summary>
public class SealTrustPolicyTest
{
    private static byte[] BuildSampleOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_sealtrust_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("印章信任策略测试").SetFontSize(8d));
        return File.ReadAllBytes(path);
    }

    private static (AsymmetricCipherKeyPair Kp, Org.BouncyCastle.X509.X509Certificate Cert) MakeKeys(string name)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        return (kp, CertUtil.GenerateSelfSignedSm2(name, kp));
    }

    private static byte[] BuildSeal(AsymmetricCipherKeyPair kp, Org.BouncyCastle.X509.X509Certificate cert)
        => SesV4Seal.Build(
            esId: "SEAL-TRUST", vid: "v1.0", sealName: "信任策略测试单位", sealType: SesV4Seal.TypeUnit,
            pictureData: new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 },
            pictureType: "PNG", widthMm: 30, heightMm: 30,
            sealCert: cert, sealKeyPair: kp,
            createDate: new DateTime(2024, 1, 1),
            validStart: new DateTime(2024, 1, 1),
            validEnd: new DateTime(2034, 1, 1),
            version: 4);

    private static byte[] BuildSignedSealOfd()
    {
        var (signerKp, signerCert) = MakeKeys("Seal Signer");
        var (sealKp, sealCert) = MakeKeys("Seal Maker");
        var seal = Asn1Object.FromByteArray(BuildSeal(sealKp, sealCert));
        return OfdSigner.Sign(BuildSampleOfd(), signerKp, signerCert,
            "2026-08-20 09:00:00", seal: seal, isSeal: true, version: 4);
    }

    [Fact]
    public void NormalSeal_WithPolicy_ShouldPass()
    {
        var signed = BuildSignedSealOfd();
        Assert.True(OfdValidator.Verify(signed).AllValid, "无策略应通过");
        var result = OfdValidator.Verify(signed, new SignatureValidationPolicy());
        Assert.True(result.AllValid, string.Join(" | ", result.Signatures.Select(s => s.Error)));
    }

    [Fact]
    public void ExpiredSeal_WithPolicy_ShouldFail()
    {
        var signed = BuildSignedSealOfd();
        var policy = new SignatureValidationPolicy { VerificationTime = new DateTime(2040, 1, 1) };
        var result = OfdValidator.Verify(signed, policy);
        Assert.False(result.AllValid);
        Assert.Contains("已过期", string.Join(" | ", result.Signatures.Select(s => s.Error)));
    }

    [Fact]
    public void SealSelfSignatureOption_CanBeDisabled()
    {
        var signed = BuildSignedSealOfd();
        var policy = new SignatureValidationPolicy
        {
            CheckSealSelfSignature = false,
            CheckSealValidityPeriod = false,
            RequireSealCertInCertList = false,
            VerificationTime = new DateTime(2040, 1, 1),
        };
        var result = OfdValidator.Verify(signed, policy);
        Assert.True(result.AllValid, string.Join(" | ", result.Signatures.Select(s => s.Error)));
    }
}
