using System;
using System.Reflection;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Oiw;
using Org.BouncyCastle.Asn1.Ocsp;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security.Certificates;
using Xunit;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Tests.Sign;

/// <summary>P1-H：OCSP CertID 必须匹配签发者 DN 哈希，不能只按序列号。</summary>
public class OcspIssuerBindingTest
{
    [Fact]
    public void CertIdWithDifferentIssuerNameHash_ShouldNotMatch()
    {
        var (cert, _) = TestCertFactory.MakeSelfSigned("OCSP Issuer Binding");
        var wrongNameHash = new DerOctetString(new byte[20]);
        var certId = new CertID(new Org.BouncyCastle.Asn1.X509.AlgorithmIdentifier(OiwObjectIdentifiers.IdSha1), wrongNameHash, new DerOctetString(Array.Empty<byte>()), new DerInteger(cert.SerialNumber));

        var method = typeof(NetOfd.Sign.CertificateTrustValidator).GetMethod("OcspCertIdMatchesIssuer",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var matched = (bool)method.Invoke(null, new object[] { certId, cert })!;
        Assert.False(matched);
    }

    [Fact]
    public void CertIdWithCorrectIssuerNameHash_ShouldMatch()
    {
        var (cert, _) = TestCertFactory.MakeSelfSigned("OCSP Issuer Binding 2");
        var expected = System.Security.Cryptography.SHA1.HashData(cert.IssuerDN.GetDerEncoded());
        var certId = new CertID(new Org.BouncyCastle.Asn1.X509.AlgorithmIdentifier(OiwObjectIdentifiers.IdSha1),
            new DerOctetString(expected), new DerOctetString(Array.Empty<byte>()), new DerInteger(cert.SerialNumber));
        var method = typeof(NetOfd.Sign.CertificateTrustValidator).GetMethod("OcspCertIdMatchesIssuer",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.True((bool)method.Invoke(null, new object[] { certId, cert })!);
    }
}
