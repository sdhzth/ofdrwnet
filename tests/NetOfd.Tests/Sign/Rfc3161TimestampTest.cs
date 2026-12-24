using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NetOfd.Sign;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tsp;
using Org.BouncyCastle.X509;
using Xunit;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Tests.Sign;

/// <summary>P0-S3 回归：RFC3161 时间戳离线验证（消息摘要、CMS 签名、TSA 信任锚）。</summary>
public class Rfc3161TimestampTest
{
    private static (X509Certificate Cert, AsymmetricCipherKeyPair Kp) MakeTsaCert(string cn)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        var gen = new X509V3CertificateGenerator();
        gen.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        var dn = new X509Name($"CN={cn}");
        gen.SetSubjectDN(dn); gen.SetIssuerDN(dn);
        gen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        gen.SetNotAfter(DateTime.UtcNow.AddYears(2));
        gen.SetPublicKey(kp.Public);
        gen.AddExtension(X509Extensions.KeyUsage, true,
            new KeyUsage(KeyUsage.DigitalSignature));
        gen.AddExtension(X509Extensions.ExtendedKeyUsage, true,
            new ExtendedKeyUsage(KeyPurposeID.id_kp_timeStamping));
        gen.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(false));
        var sig = new Asn1SignatureFactory("SM3withSM2", kp.Private, new SecureRandom());
        return (gen.Generate(sig), kp);
    }

    private static byte[] MakeToken(byte[] data, X509Certificate tsaCert, AsymmetricCipherKeyPair tsaKp)
    {
        var digest = SHA256.HashData(data);
        var reqGen = new TimeStampRequestGenerator();
        reqGen.SetCertReq(true);
        var req = reqGen.Generate(NistObjectIdentifiers.IdSha256, digest);
        var tokenGen = new TimeStampTokenGenerator(tsaKp.Private, tsaCert, "2.16.840.1.101.3.4.2.1", "1.2.3.4.5");
        var respGen = new TimeStampResponseGenerator(tokenGen, new[] { "2.16.840.1.101.3.4.2.1" });
        var resp = respGen.Generate(req, BigInteger.One, DateTime.UtcNow);
        return resp.TimeStampToken!.GetEncoded();
    }

    [Fact]
    public void Verify_ValidToken_ShouldPass_AndExposeTime()
    {
        var (tsaCert, tsaKp) = MakeTsaCert("Test TSA");
        var (signerCert, _) = MakeTsaCert("OFD Signer");
        var data = System.Text.Encoding.UTF8.GetBytes("被时间戳保护的签名值");
        var token = MakeToken(data, tsaCert, tsaKp);

        // 离线场景：token 未内嵌 TSA 证书时，调用方从本地信任锚提供
        var check = Rfc3161Verifier.Verify(token, data, signerCert, [tsaCert.GetEncoded()]);
        Assert.True(check.Checked);
        Assert.True(check.Valid, check.Error);
        Assert.NotNull(check.Time);
        Assert.Contains("Test TSA", check.TsaSubject);
    }

    [Fact]
    public void Verify_TamperedData_ShouldFail()
    {
        var (tsaCert, tsaKp) = MakeTsaCert("Test TSA 2");
        var (signerCert, _) = MakeTsaCert("OFD Signer 2");
        var data = System.Text.Encoding.UTF8.GetBytes("原始数据");
        var token = MakeToken(data, tsaCert, tsaKp);

        var check = Rfc3161Verifier.Verify(token, System.Text.Encoding.UTF8.GetBytes("被篡改数据"), signerCert, []);
        Assert.True(check.Checked);
        Assert.False(check.Valid);
        Assert.Contains("摘要", check.Error);
    }

    [Fact]
    public void OfdValidator_WithTimestampPolicy_ShouldExposeTimestampFields()
    {
        var (tsaCert, tsaKp) = MakeTsaCert("TSA EndToEnd");
        var (signerCert, signerKp) = MakeTsaCert("Signer EndToEnd");

        // 构造一份用 signerCert 签名的 OFD，SignedValue.dat 即为时间戳保护数据
        var path = Path.Combine(Path.GetTempPath(), "netofd_rfc3161_e2e.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new NetOfd.Layout.OFDDoc(path))
            doc.Add(new NetOfd.Layout.Element.Paragraph().AddText("时间戳端到端").SetFontSize(10d));
        var plain = File.ReadAllBytes(path);
        var signed = OfdSigner.Sign(plain, new GBT35275DSContainer(signerCert, signerKp), "2026-12-17 10:00:00");

        // 从签名包里取出 SignedValue.dat（时间戳通常对其摘要）
        byte[] sv;
        using (var ms = new MemoryStream(signed))
        using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
        {
            var entry = za.Entries.First(e => e.FullName.Replace('\\', '/').EndsWith("/SignedValue.dat"));
            using var s = entry.Open();
            using var buf = new MemoryStream();
            s.CopyTo(buf);
            sv = buf.ToArray();
        }
        var token = MakeToken(sv, tsaCert, tsaKp);

        var policy = new SignatureValidationPolicy
        {
            TimestampTokens = [token],
            TimestampTrustAnchors = [tsaCert.GetEncoded()],
            RequireTimestamp = true
        };
        var result = OfdValidator.Verify(signed, policy);
        Assert.True(result.AllValid, result.Error);
        Assert.NotNull(result.Signatures[0].TimestampChecked);
        Assert.True(result.Signatures[0].TimestampValid);
        Assert.NotNull(result.Signatures[0].TimestampTime);

        // 用错误数据生成的 token 应失败
        var wrongToken = MakeToken(System.Text.Encoding.UTF8.GetBytes("错误数据"), tsaCert, tsaKp);
        var badPolicy = new SignatureValidationPolicy
        {
            TimestampTokens = [wrongToken],
            TimestampTrustAnchors = [tsaCert.GetEncoded()]
        };
        var badResult = OfdValidator.Verify(signed, badPolicy);
        Assert.False(badResult.Signatures[0].TimestampValid);
        Assert.Contains("摘要", badResult.Signatures[0].TimestampError);

        // P1-C：多 token 时按 messageImprint 选当前签名的 token，不能恒取 [0]
        var multi = new SignatureValidationPolicy
        {
            TimestampTokens = [wrongToken, token],
            TimestampTrustAnchors = [tsaCert.GetEncoded()],
            RequireTimestamp = true
        };
        var multiResult = OfdValidator.Verify(signed, multi);
        Assert.True(multiResult.AllValid, multiResult.Error);
        Assert.True(multiResult.Signatures[0].TimestampValid);
    }

    [Fact]
    public void Verify_WrongTsaTrustAnchor_ShouldFail()
    {
        var (tsaCert, tsaKp) = MakeTsaCert("Real TSA");
        var (other, _) = MakeTsaCert("Untrusted TSA");
        var (signerCert, _) = MakeTsaCert("OFD Signer 3");
        var data = System.Text.Encoding.UTF8.GetBytes("时间戳信任锚测试");
        var token = MakeToken(data, tsaCert, tsaKp);

        var check = Rfc3161Verifier.Verify(token, data, signerCert, [other.GetEncoded()]);
        Assert.False(check.Valid);
        Assert.Contains("TSA", check.Error);
    }

    // ── GB/T 35275 签名容器内嵌时间戳（6.3） ────────────────────────────

    /// <summary>ContentInfo(SignedData) → signerInfos[0].unauthenticatedAttributes 中的 token。</summary>
    private static byte[]? ExtractEmbeddedTimestamp(byte[] signedValueDer)
    {
        var ci = Asn1Sequence.GetInstance(Asn1Object.FromByteArray(signedValueDer));
        var sd = Asn1Sequence.GetInstance(Asn1TaggedObject.GetInstance(ci[1]).GetExplicitBaseObject());
        // SignedData: version, digestAlgorithms, contentInfo, certificates, crls?, signerInfos
        var signerInfos = Asn1Set.GetInstance(sd[sd.Count - 1]);
        var signerInfo = Asn1Sequence.GetInstance(signerInfos[0]);
        var tsOid = new DerObjectIdentifier("1.2.840.113549.1.9.16.2.14");
        foreach (Asn1Encodable item in signerInfo)
        {
            if (item is not Asn1TaggedObject tagged || tagged.TagNo != 1) continue;
            var attrs = Asn1Set.GetInstance(tagged, false);
            foreach (Asn1Encodable a in attrs)
            {
                var attr = Asn1Sequence.GetInstance(a);
                if (attr.Count < 2 || !attr[0].Equals(tsOid)) continue;
                var values = Asn1Set.GetInstance(attr[1]);
                return Asn1OctetString.GetInstance(values[0]).GetOctets();
            }
        }
        return null;
    }

    [Fact]
    public void GBT35275Container_TimeStampHook_ShouldEmbedTokenAndStillVerify()
    {
        var (signerCert, signerKp) = MakeTsaCert("OFD-H Signer TS");
        var token = System.Text.Encoding.UTF8.GetBytes("RFC3161.TOKEN.FOR.OFDH.20261025");
        byte[]? hookInput = null;

        var container = new GBT35275DSContainer(signerCert, signerKp)
        {
            TimeStampHook = sig => { hookInput = sig; return token; },
        };
        var der = container.Sign(System.Text.Encoding.UTF8.GetBytes("被签名的 OFD-H 原文"), "Sign")!;

        Assert.NotNull(hookInput);
        Assert.True(hookInput!.Length > 0);
        Assert.Equal(token, ExtractEmbeddedTimestamp(der));
    }

    [Fact]
    public void GBT35275Container_NoHook_ShouldNotEmbedTimestamp()
    {
        var (signerCert, signerKp) = MakeTsaCert("OFD-H Signer NoTS");
        var container = new GBT35275DSContainer(signerCert, signerKp);
        var der = container.Sign(System.Text.Encoding.UTF8.GetBytes("无时间戳原文"), "Sign")!;

        Assert.Null(ExtractEmbeddedTimestamp(der));
    }

    [Fact]
    public void OfdHGenerate_WithTimeStampHook_ShouldEmbedTokenAndVerify()
    {
        var root = Path.Combine(Path.GetTempPath(), "netofd-ofdh-ts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var ofdPath = Path.Combine(root, "emr.ofd");
            byte[]? hookInput = null;
            var token = System.Text.Encoding.UTF8.GetBytes("OFDH.E2E.TIMESTAMP.TOKEN");

            var result = NetOfd.Emr.OfdHDocumentGenerator.Generate(new NetOfd.Emr.OfdHOptions
            {
                OutputPath = ofdPath,
                WorkDirectory = Path.Combine(root, "work"),
                Log = TextWriter.Null,
                DocumentId = "ts0000000000000000000000000000000",
                SigningTime = new DateTime(2026, 10, 25, 10, 0, 0),
                TimeStampHook = sig => { hookInput = sig; return token; },
            });
            Assert.True(result.Success, result.Error);
            Assert.NotNull(hookInput);

            // 从 OFD 包中取出 SignedValue.dat，确认 token 已嵌入
            byte[] sv;
            using (var ms = new MemoryStream(result.OfdBytes!))
            using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Read))
            {
                var entry = za.Entries.First(e => e.FullName.Replace('\\', '/').EndsWith("/SignedValue.dat"));
                using var s = entry.Open();
                using var buf = new MemoryStream();
                s.CopyTo(buf);
                sv = buf.ToArray();
            }
            Assert.Equal(token, ExtractEmbeddedTimestamp(sv));

            // 验签仍通过（时间戳作为 unsignedAttr 不影响 SM2 签名验证）
            var check = OfdValidator.Verify(result.OfdBytes!);
            Assert.True(check.AllValid, check.Error);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
