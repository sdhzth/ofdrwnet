using System.Security.Cryptography;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Cms;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.Oiw;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.Security.Certificates;
using Org.BouncyCastle.Tsp;
using Org.BouncyCastle.X509;
using Org.BouncyCastle.X509.Store;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Sign;

/// <summary>P0-S3 RFC3161 时间戳离线验证结果。</summary>
public sealed record TimestampCheck(
    bool Checked,
    bool? Valid,
    string? Error,
    DateTime? Time = null,
    string? TsaSubject = null);

/// <summary>
/// P0-S3：RFC3161 时间戳离线验证（不联网）。
/// <para>
/// 验证内容：TSTInfo 消息摘要与受保护数据一致（这是真正的数据绑定）、
/// TimeStampToken 的 CMS 签名与 TSA 证书链、RFC3161 标准要求的 ESSCertID 绑定 TSA 签名证书。
/// <para>
/// 注意：ESSCertID 按 RFC3161 标准绑定的是 TSA 自身证书，**不是**被时间戳数据的签名证书；
/// 数据绑定由 messageImprint 完成。要求"ESS 额外绑定 OFD 签名证书"属于行业扩展，
/// 用 <c>requireSignerBinding</c> 显式开启（P0-2：此前 OR 写法使该检查从未真正生效）。
/// </para>
/// </para>
/// </summary>
public static class Rfc3161Verifier
{
    /// <summary>
    /// P1-C：判断 token 的 messageImprint 是否绑定给定的被保护数据（签名值）。
    /// 用于多签名场景下从 <c>TimestampTokens</c> 中挑出属于当前签名的 token；
    /// 解析失败的 token 一律不匹配（后续仍会由 <see cref="Verify"/> 给出具体错误）。
    /// </summary>
    public static bool MatchesData(byte[] tokenDer, byte[] protectedData)
    {
        try
        {
            var token = new TimeStampToken(ContentInfo.GetInstance(Asn1Object.FromByteArray(tokenDer)));
            var claimed = token.TimeStampInfo.GetMessageImprintDigest();
            var actual = HashData(protectedData, token.TimeStampInfo.MessageImprintAlgOid);
            return actual is not null && CryptographicOperations.FixedTimeEquals(actual, claimed);
        }
        catch { return false; }
    }

    private static readonly DerObjectIdentifier s_signingCertificate = new("1.2.840.113549.1.9.16.2.12");
    private static readonly DerObjectIdentifier s_signingCertificateV2 = new("1.2.840.113549.1.9.16.2.47");

    /// <summary>验证外部提供的时间戳 token。</summary>
    /// <param name="tokenDer">RFC3161 TimeStampToken DER。</param>
    /// <param name="protectedData">被时间戳绑定的数据（通常是签名值 SignedValue.dat 的原始字节）。</param>
    /// <param name="signerCert">OFD 签名证书，用于 ESSCertID 绑定检查。</param>
    /// <param name="tsaTrustAnchors">TSA 信任锚；为空时只做 token 内嵌证书的自洽性验证。</param>
    /// <param name="requireSignerBinding">是否额外要求 ESSCertID 绑定 OFD 签名证书（行业扩展，默认 false）。</param>
    public static TimestampCheck Verify(
        byte[] tokenDer,
        byte[] protectedData,
        X509Certificate signerCert,
        IReadOnlyList<byte[]> tsaTrustAnchors,
        bool requireSignerBinding = false)
    {
        try
        {
            var token = new TimeStampToken(ContentInfo.GetInstance(Asn1Object.FromByteArray(tokenDer)));
            var info = token.TimeStampInfo;
            var genTime = info.GenTime.ToUniversalTime();

            // 1. 消息摘要比对
            var claimedDigest = info.GetMessageImprintDigest();
            var actualDigest = HashData(protectedData, info.MessageImprintAlgOid);
            if (actualDigest is null || !CryptographicOperations.FixedTimeEquals(actualDigest, claimedDigest))
                return new TimestampCheck(true, false, "时间戳消息摘要与被保护数据不一致", genTime);

            // 2. TSA 证书与 CMS 签名验证
            var certs = token.GetCertificates().EnumerateMatches(new X509CertStoreSelector()).OfType<X509Certificate>().ToList();
            var signerInfos = token.ToCmsSignedData().GetSignerInfos().GetSigners();
            if (signerInfos.Count == 0)
                return new TimestampCheck(true, false, "时间戳 token 不含签名者信息", genTime);
            // token 未内嵌 TSA 证书时，从调用方离线提供的 TSA 信任锚中按 SignerID 匹配
            if (!certs.Any(c => signerInfos.Cast<SignerInformation>().Any(s => s.SignerID.Match(c))))
            {
                foreach (var der in tsaTrustAnchors)
                {
                    try { certs.Add(new X509Certificate(der)); }
                    catch { /* 忽略无法解析的信任锚，后面按 SignerID 匹配自然失败 */ }
                }
            }
            var tsa = certs.FirstOrDefault(c => signerInfos.Cast<SignerInformation>().Any(s => s.SignerID.Match(c)));
            if (tsa is null)
                return new TimestampCheck(true, false, "时间戳 TSA 证书缺失（token 未内嵌且信任锚中未找到）", genTime);

            if (tsaTrustAnchors.Count > 0)
            {
                var intermediates = certs.Where(c => !c.Equals(tsa)).Select(c => c.GetEncoded()).ToList();
                var chain = CertificateTrustValidator.VerifyChain(tsa, tsaTrustAnchors, intermediates,
                    genTime, TimeSpan.FromMinutes(5),
                    requireDigitalSignatureKeyUsage: false, checkValidityPeriod: true);
                if (chain.Valid != true)
                    return new TimestampCheck(true, false, $"TSA 证书链校验失败：{chain.Error}", genTime, tsa.SubjectDN.ToString());
            }
            foreach (SignerInformation signerInfo in signerInfos)
            {
                if (!signerInfo.Verify(tsa))
                    return new TimestampCheck(true, false, "时间戳 CMS 签名验证失败", genTime, tsa.SubjectDN.ToString());
            }

            // 3. ESSCertID / ESSCertIDv2 绑定（P0-2）：
            //    RFC3161 标准绑定 TSA 签名证书，必须命中；数据绑定已在步骤 1 由 messageImprint 完成。
            if (!CheckEssBinding(token, tsa))
                return new TimestampCheck(true, false, "时间戳 ESSCertID 未绑定 TSA 签名证书", genTime, tsa.SubjectDN.ToString());
            //    行业扩展：额外要求绑定 OFD 签名证书时，单独强制检查（不能用 OR 短路）。
            if (requireSignerBinding && !CheckEssBinding(token, signerCert))
                return new TimestampCheck(true, false, "时间戳 ESSCertID 未绑定 OFD 签名证书", genTime, tsa.SubjectDN.ToString());

            return new TimestampCheck(true, true, null, genTime, tsa.SubjectDN.ToString());
        }
        catch (Exception ex) when (ex is CmsException or TspException or CertificateException
                                   or IOException or ArgumentException or NullReferenceException
                                   or Org.BouncyCastle.Security.Certificates.CertificateException)
        {
            return new TimestampCheck(true, false, $"时间戳解析失败：{ex.Message}");
        }
    }

    private static byte[]? HashData(byte[] data, string? hashOid)
    {
        try
        {
            if (hashOid == OiwObjectIdentifiers.IdSha1.Id) return SHA1.HashData(data);
            if (hashOid == NistObjectIdentifiers.IdSha256.Id) return SHA256.HashData(data);
            if (hashOid == NistObjectIdentifiers.IdSha384.Id) return SHA384.HashData(data);
            if (hashOid == NistObjectIdentifiers.IdSha512.Id) return SHA512.HashData(data);
            if (hashOid == "1.2.156.10197.1.401") return GmCrypto.Sm3(data);
            return null; // 不支持的摘要算法
        }
        catch { return null; }
    }

    private static bool CheckEssBinding(TimeStampToken token, X509Certificate signerCert)
    {
        var certBytes = signerCert.GetEncoded();
        var sha1 = SHA1.HashData(certBytes);
        var sha256 = SHA256.HashData(certBytes);
        var table = token.SignedAttributes;
        if (table is not null)
        {
            foreach (var oid in new[] { s_signingCertificate, s_signingCertificateV2 })
            {
                var values = table[oid]?.AttrValues;
                if (values is null) continue;
                foreach (Asn1Encodable v in values)
                {
                    var seq = Asn1Sequence.GetInstance(v);
                    if (seq.Count == 0 || seq[0] is not Asn1Sequence essSeq || essSeq.Count == 0 || essSeq[0] is not DerOctetString hash)
                        continue;
                    if (oid.Equals(s_signingCertificate))
                    {
                        if (hash.GetOctets().AsSpan().SequenceEqual(sha1)) return true;
                    }
                    else
                    {
                        var alg = essSeq.Count > 1 ? AlgorithmIdentifier.GetInstance(essSeq[1]) : null;
                        var target = alg?.Algorithm.Id == NistObjectIdentifiers.IdSha256.Id ? sha256 : sha1;
                        if (hash.GetOctets().AsSpan().SequenceEqual(target)) return true;
                    }
                }
            }
        }
        // 历史 token 无 ESSCertID：退回 SignerID 匹配
        var signerId = token.SignerID;
        if (signerId is null) return false;
        if (signerId.Match(signerCert)) return true;
        if (signerId.SubjectKeyIdentifier is byte[] ski &&
            signerCert.GetExtensionValue(X509Extensions.SubjectKeyIdentifier) is DerOctetString certSki &&
            ski.AsSpan().SequenceEqual(certSki.GetOctets())) return true;
        return false;
    }
}
