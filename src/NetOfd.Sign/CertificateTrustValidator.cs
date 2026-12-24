using System.Security.Cryptography;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Ocsp;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Pkix;
using Org.BouncyCastle.Security.Certificates;
using Org.BouncyCastle.X509;

namespace NetOfd.Sign;

/// <summary>P0-S2 证书信任链 / 有效期 / KeyUsage 校验结果。</summary>
public sealed record CertificateTrustCheck(
    bool Checked,
    bool? Valid,
    string? Error,
    DateTime? ValidFrom = null,
    DateTime? ValidTo = null,
    string? Subject = null,
    string? Issuer = null);

/// <summary>吊销证据校验结果（Revoked=null 表示无适用证据）。</summary>
public sealed record RevocationCheck(bool Checked, bool? Revoked, string? Error, DateTime? EvidenceTime = null);

/// <summary>
/// P0-S2：纯离线 X.509 证书路径验证。
/// <para>信任锚与中间证书由调用方通过 <see cref="SignatureValidationPolicy"/> 提供；</para>
/// <para>吊销检查只使用传入的 CRL/OCSP 响应 DER，绝不发起网络请求。</para>
/// </summary>
public static class CertificateTrustValidator
{
    /// <summary>校验证书链到某个信任锚。中间证书直接放入 PKIX 路径，不依赖 BC 内部 Store 类型。</summary>
    public static CertificateTrustCheck VerifyChain(
        X509Certificate signer,
        IReadOnlyList<byte[]> trustAnchors,
        IReadOnlyList<byte[]> intermediateCertificates,
        DateTime? verificationTime,
        TimeSpan clockSkew,
        bool requireDigitalSignatureKeyUsage,
        bool checkValidityPeriod)
    {
        var from = signer.NotBefore.ToUniversalTime();
        var to = signer.NotAfter.ToUniversalTime();
        string subject = signer.SubjectDN.ToString();
        string issuer = signer.IssuerDN.ToString();
        if (trustAnchors.Count == 0)
            return new CertificateTrustCheck(false, false, "未提供信任锚，无法校验证书链", from, to, subject, issuer);

        DateTime at = verificationTime ?? DateTime.UtcNow;
        try
        {
            if (checkValidityPeriod && (at + clockSkew < from || at - clockSkew > to))
                return new CertificateTrustCheck(true, false,
                    $"签名证书不在有效期内（{from:yyyy-MM-dd HH:mm}Z ~ {to:yyyy-MM-dd HH:mm}Z，参考时间 {at:yyyy-MM-dd HH:mm}Z）",
                    from, to, subject, issuer);

            if (requireDigitalSignatureKeyUsage)
            {
                var ku = signer.GetKeyUsage();
                // KeyUsage bit0=digitalSignature，bit1=nonRepudiation；任一为真即可
                if (ku is { Length: > 1 } && !ku[0] && !ku[1])
                    return new CertificateTrustCheck(true, false, "签名证书缺少 digitalSignature/nonRepudiation KeyUsage",
                        from, to, subject, issuer);
            }

            var anchors = new HashSet<TrustAnchor>();
            foreach (var der in trustAnchors)
                anchors.Add(new TrustAnchor(ParseCertificate(der), null));
            var pkiParams = new PkixParameters(anchors)
            {
                Date = at,
                IsRevocationEnabled = false, // 吊销由离线证据单独校验
            };

            var pathCerts = new List<X509Certificate> { signer };
            foreach (var der in intermediateCertificates)
            {
                var c = ParseCertificate(der);
                if (!c.Equals(signer) && !pathCerts.Any(x => x.Equals(c))) pathCerts.Add(c);
            }
            var path = new PkixCertPath(pathCerts);
            _ = new PkixCertPathValidator().Validate(path, pkiParams);

            return new CertificateTrustCheck(true, true, null, from, to, subject, issuer);
        }
        catch (Exception ex) when (ex is PkixCertPathValidatorException or InvalidOperationException or ArgumentException
                                   or CertificateException or IOException)
        {
            return new CertificateTrustCheck(true, false, $"证书链校验失败：{ex.Message}", from, to, subject, issuer);
        }
    }

    /// <summary>用离线 CRL / OCSP 响应检查证书是否吊销。</summary>
    public static RevocationCheck CheckRevocation(
        X509Certificate signer,
        IReadOnlyList<byte[]> crlResponses,
        IReadOnlyList<byte[]> ocspResponses,
        DateTime? verificationTime,
        TimeSpan? maxAge,
        bool requireEvidence,
        bool failOnMissingEvidence)
    {
        DateTime at = verificationTime ?? DateTime.UtcNow;
        int checkedCount = 0;
        string? error = null;

        foreach (var der in crlResponses)
        {
            try
            {
                var crl = new X509Crl(der);
                DateTime? next = crl.NextUpdate.HasValue ? crl.NextUpdate.Value.ToUniversalTime() : null;
                if (!EvidenceFresh(null, next, at, maxAge, out var freshError))
                {
                    error ??= freshError;
                    continue;
                }
                checkedCount++;
                if (crl.IsRevoked(signer))
                    return new RevocationCheck(true, true, "证书已被 CRL 吊销", crl.ThisUpdate);
            }
            catch (Exception ex) when (ex is CertificateException or IOException or ArgumentException)
            {
                error ??= $"CRL 解析失败：{ex.Message}";
            }
        }

        foreach (var der in ocspResponses)
        {
            try
            {
                var resp = OcspResponse.GetInstance(Asn1Object.FromByteArray(der));
                if (resp.ResponseStatus.IntValueExact != 0)
                {
                    error ??= $"OCSP 响应状态非 successful：{resp.ResponseStatus.IntValueExact}";
                    continue;
                }
                var basic = BasicOcspResponse.GetInstance(resp.ResponseBytes.Response);
                var data = basic.TbsResponseData;
                var producedAt = data.ProducedAt.ToDateTime().ToUniversalTime();
                if (!EvidenceFresh(null, producedAt, at, maxAge, out var freshError))
                {
                    error ??= freshError;
                    continue;
                }
                checkedCount++;
                foreach (var obj in data.Responses)
                {
                    var single = SingleResponse.GetInstance(obj);
                    // P1-H：不能只按序列号匹配 —— 不同 CA 可能签出相同序列号。
                    // 响应带了 issuer / issuerKeyHash 时必须同时匹配，防止跨 CA 误判吊销状态。
                    if (single.CertId.SerialNumber.Value.Equals(signer.SerialNumber) &&
                        OcspCertIdMatchesIssuer(single.CertId, signer))
                        {
                            if (single.CertStatus.Status is DerInteger status && status.IntValueExact != 0)
                                return new RevocationCheck(true, true,
                                    $"证书已被 OCSP 标记为状态 {status.IntValueExact}", producedAt);
                            return new RevocationCheck(true, false, null, producedAt);
                        }
                }
            }
            catch (Exception ex) when (ex is CertificateException or IOException or ArgumentException or NullReferenceException)
            {
                error ??= $"OCSP 响应解析失败：{ex.Message}";
            }
        }

        if (checkedCount == 0 && (requireEvidence || failOnMissingEvidence))
            return new RevocationCheck(true, null, error ?? "未找到适用于该证书的离线吊销证据（CRL/OCSP）");
        return new RevocationCheck(true, false, error);
    }

    /// <summary>
    /// P1-H：OCSP CertID 的签发者绑定校验。
    /// <para>issuer / issuerKeyHash 任一存在则必须匹配；两者都缺失（非标准响应）时退回仅序列号匹配以保持兼容。</para>
    /// </summary>
    private static bool OcspCertIdMatchesIssuer(CertID certId, X509Certificate signer)
    {
        try
        {
            // CertID: hashAlgorithm + issuerNameHash + issuerKeyHash + serialNumber。
            // 两者任一存在即须匹配；都缺失时不额外限制（非标准响应兼容）。
            if (certId.IssuerNameHash is not null)
            {
                var hashAlg = certId.HashAlgorithm?.Algorithm?.Id;
                var issuerDer = signer.IssuerDN.GetDerEncoded();
                var expected = hashAlg == NistObjectIdentifiers.IdSha256.Id
                    ? System.Security.Cryptography.SHA256.HashData(issuerDer)
                    : System.Security.Cryptography.SHA1.HashData(issuerDer);
                if (!certId.IssuerNameHash.GetOctets().AsSpan().SequenceEqual(expected))
                    return false;
            }
            if (certId.IssuerKeyHash is not null &&
                signer.GetExtensionValue(Org.BouncyCastle.Asn1.X509.X509Extensions.AuthorityKeyIdentifier) is Asn1OctetString akiOctets &&
                Org.BouncyCastle.Asn1.X509.AuthorityKeyIdentifier.GetInstance(akiOctets).GetKeyIdentifier() is byte[] kid &&
                !certId.IssuerKeyHash.GetOctets().AsSpan().SequenceEqual(kid))
                return false;
            return true;
        }
        catch { return false; }
    }

    private static bool EvidenceFresh(DateTime? thisUpdate, DateTime? nextUpdate, DateTime at,
        TimeSpan? maxAge, out string? error)
    {
        error = null;
        if (nextUpdate.HasValue && nextUpdate.Value < at)
        {
            error = $"吊销证据已过期（nextUpdate={nextUpdate.Value:yyyy-MM-dd HH:mm}Z）";
            return false;
        }
        if (maxAge.HasValue && thisUpdate.HasValue && at - thisUpdate.Value > maxAge.Value)
        {
            error = $"吊销证据超过最大有效期（thisUpdate={thisUpdate.Value:yyyy-MM-dd HH:mm}Z）";
            return false;
        }
        return true;
    }

    private static X509Certificate ParseCertificate(byte[] der)
        => der.Length > 0 && der[0] == 0x30
            ? new X509Certificate(der)
            : new X509CertificateParser().ReadCertificate(der)
              ?? throw new CryptographicException("无法解析证书（既非 DER 也非 PEM）");
}
