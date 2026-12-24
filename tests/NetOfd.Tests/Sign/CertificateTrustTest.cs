using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Xunit;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Tests.Sign;

/// <summary>
/// P0-S2 回归：离线信任锚证书链、有效期、KeyUsage 与离线 CRL 吊销证据。
/// </summary>
public class CertificateTrustTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_cert_trust_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static (X509Certificate Cert, Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair Kp) MakeCert(string cn, DateTime? notAfter = null)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        // 用 X509V3CertificateGenerator 直接构造可控有效期的自签名 SM2 证书
        var gen = new Org.BouncyCastle.X509.X509V3CertificateGenerator();
        gen.SetSerialNumber(Org.BouncyCastle.Math.BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        var dn = new Org.BouncyCastle.Asn1.X509.X509Name($"CN={cn}");
        gen.SetSubjectDN(dn); gen.SetIssuerDN(dn);
        gen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        gen.SetNotAfter(notAfter ?? DateTime.UtcNow.AddYears(2));
        gen.SetPublicKey(kp.Public);
        gen.AddExtension(Org.BouncyCastle.Asn1.X509.X509Extensions.KeyUsage, true,
            new Org.BouncyCastle.Asn1.X509.KeyUsage(Org.BouncyCastle.Asn1.X509.KeyUsage.DigitalSignature));
        gen.AddExtension(Org.BouncyCastle.Asn1.X509.X509Extensions.BasicConstraints, true,
            new Org.BouncyCastle.Asn1.X509.BasicConstraints(false));
        var sig = new Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SM3withSM2", kp.Private, new Org.BouncyCastle.Security.SecureRandom());
        return (gen.Generate(sig), kp);
    }

    private static byte[] BuildSampleOfd()
    {
        var path = Path.Combine(OutDir(), "Sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("证书信任链测试").SetFontSize(10d));
        return File.ReadAllBytes(path);
    }

    private static byte[] SignWith(byte[] ofd, X509Certificate cert, Org.BouncyCastle.Crypto.AsymmetricCipherKeyPair kp)
    {
        var container = new GBT35275DSContainer(cert, kp);
        return OfdSigner.Sign(ofd, container, "2026-12-17 10:00:00");
    }

    [Fact]
    public void VerifyChain_WithMatchingSelfSignedAnchor_ShouldPass()
    {
        var (cert, _) = MakeCert("Trust Anchor Unit");
        var check = CertificateTrustValidator.VerifyChain(cert, [cert.GetEncoded()], [],
            DateTime.UtcNow, TimeSpan.FromMinutes(5), true, true);
        Assert.True(check.Checked);
        Assert.True(check.Valid, check.Error);
    }

    [Fact]
    public void VerifyChain_WithWrongAnchor_ShouldFail()
    {
        var (cert, _) = MakeCert("Signer Wrong Anchor");
        var (other, _) = MakeCert("Unrelated CA");
        var check = CertificateTrustValidator.VerifyChain(cert, [other.GetEncoded()], [],
            DateTime.UtcNow, TimeSpan.FromMinutes(5), true, true);
        Assert.True(check.Checked);
        Assert.False(check.Valid);
        Assert.Contains("证书链", check.Error);
    }

    [Fact]
    public void VerifyChain_ExpiredCertificate_ShouldFail()
    {
        var (cert, _) = MakeCert("Expired Unit", DateTime.UtcNow.AddDays(-10));
        var check = CertificateTrustValidator.VerifyChain(cert, [cert.GetEncoded()], [],
            DateTime.UtcNow, TimeSpan.FromMinutes(5), true, true);
        Assert.False(check.Valid);
        Assert.Contains("有效期", check.Error);
    }

    [Fact]
    public void OfdValidator_WithPolicy_ShouldExposeTrustFields_AndKeepLegacyFields()
    {
        var (cert, kp) = MakeCert("Policy Signer");
        var signed = SignWith(BuildSampleOfd(), cert, kp);

        // 未传策略：旧行为零变更，新增字段全部为 null
        var legacy = OfdValidator.Verify(signed);
        Assert.True(legacy.AllValid);
        Assert.All(legacy.Signatures, s =>
        {
            Assert.Null(s.CertTrustChecked);
            Assert.Null(s.TimestampChecked);
        });

        // 传入错误信任锚：检查已执行且失败，Valid=false
        var (other, _) = MakeCert("Unrelated CA 2");
        var policy = new SignatureValidationPolicy { TrustAnchors = [other.GetEncoded()] };
        var withPolicy = OfdValidator.Verify(signed, policy);
        Assert.False(withPolicy.AllValid);
        var sigResult = withPolicy.Signatures[0];
        Assert.True(sigResult.CertTrustChecked);
        Assert.False(sigResult.CertTrustValid);
        Assert.NotNull(sigResult.CertTrustError);
        Assert.Equal(0, sigResult.ReferenceMismatch); // 原有字段仍正确
    }

    [Fact]
    public void CheckRevocation_WithoutEvidence_ShouldNotFailByDefault()
    {
        var (cert, _) = MakeCert("Revocation Unit");
        var check = CertificateTrustValidator.CheckRevocation(cert, [], [], DateTime.UtcNow, null, false, false);
        Assert.True(check.Checked);
        Assert.False(check.Revoked);
    }

    [Fact]
    public void CheckRevocation_RequireEvidence_ShouldReportMissing()
    {
        var (cert, _) = MakeCert("Revocation Required Unit");
        var check = CertificateTrustValidator.CheckRevocation(cert, [], [], DateTime.UtcNow, null, true, false);
        Assert.True(check.Checked);
        Assert.Null(check.Revoked);
        Assert.Contains("吊销证据", check.Error);
    }
}
