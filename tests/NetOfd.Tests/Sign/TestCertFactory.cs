using System;
using NetOfd.Sign;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Tests.Sign;

/// <summary>测试用自签名 SM2 证书工厂（签名/信任策略测试共用）。</summary>
internal static class TestCertFactory
{
    internal static (X509Certificate Cert, AsymmetricCipherKeyPair Kp) MakeSelfSigned(string cn)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        var gen = new X509V3CertificateGenerator();
        gen.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        var dn = new X509Name($"CN={cn}");
        gen.SetSubjectDN(dn); gen.SetIssuerDN(dn);
        gen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        gen.SetNotAfter(DateTime.UtcNow.AddYears(2));
        gen.SetPublicKey(kp.Public);
        gen.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.DigitalSignature));
        gen.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(false));
        var sig = new Asn1SignatureFactory("SM3withSM2", kp.Private, new SecureRandom());
        return (gen.Generate(sig), kp);
    }
}
