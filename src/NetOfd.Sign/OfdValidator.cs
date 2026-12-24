using System.IO.Compression;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.X509;
using NetOfd.Sign.Sm2Strut;
using NetOfd.Sign.Verify;
using X509Certificate = Org.BouncyCastle.X509.X509Certificate;

namespace NetOfd.Sign;

/// <summary>
/// OFD 数字签名验证引擎。
/// 参考 ofdrw-sign 的 OFDValidator：校验每个签名的 References 杂凑、印章匹配（Seal.esl 与签章数据内嵌印章）、
/// 依据签名类型与版本选择验证容器（GB/T 35275 / SES_V1 / SES_V4 / SES_V5），
/// 验证 SM2 签名与原文杂凑，并提取签章人/时间等信息。
/// </summary>
public sealed class OfdValidator
{
    /// <summary>单个签名的验证结果。</summary>
    public sealed class SignatureVerifyResult
    {
        public string SignId { get; init; } = "";
        public string Type { get; init; } = "Sign";
        public bool Valid { get; init; }
        public string? Error { get; init; }
        public string CertSubject { get; init; } = "";
        public DateTime? SignTime { get; init; }
        public int ReferenceCount { get; init; }
        public int ReferenceMismatch { get; init; }
        public string PropertyInfo { get; init; } = "";

        /// <summary>P0-S2：证书链/有效期/KeyUsage 是否已检查（未传策略时为 null）。</summary>
        public bool? CertTrustChecked { get; init; }
        public bool? CertTrustValid { get; init; }
        public string? CertTrustError { get; init; }
        /// <summary>P0-S2：离线吊销证据是否已检查。</summary>
        public bool? RevocationChecked { get; init; }
        public bool? CertRevoked { get; init; }
        public string? RevocationError { get; init; }
        /// <summary>P0-S3：RFC3161 时间戳是否已检查（无 token 时为 null）。</summary>
        public bool? TimestampChecked { get; init; }
        public bool? TimestampValid { get; init; }
        public string? TimestampError { get; init; }
        public DateTime? TimestampTime { get; init; }
    }

    /// <summary>整篇文档的验证结果。</summary>
    public sealed class VerifyResult
    {
        public bool AllValid { get; init; }
        public int SignatureCount { get; init; }
        public IReadOnlyList<SignatureVerifyResult> Signatures { get; init; } = Array.Empty<SignatureVerifyResult>();
        public string? Error { get; init; }
    }

    /// <summary>验证 OFD 文件中的所有签名。</summary>
    public static VerifyResult Verify(string ofdPath) => Verify(ofdPath, (NetOfd.Core.OfdInputOptions?)null);

    /// <summary>按输入资源上限验证 OFD 文件中的所有签名。</summary>
    public static VerifyResult Verify(string ofdPath, NetOfd.Core.OfdInputOptions? inputOptions)
    {
        Dictionary<string, byte[]> map;
        try
        {
            map = OfdSigner.ReadZip(ofdPath, inputOptions);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
        {
            return new VerifyResult { AllValid = false, Error = $"无法读取 OFD 文件：{ex.Message}" };
        }
        return VerifyCore(map);
    }

    /// <summary>验证 OFD 字节中的所有签名。</summary>
    public static VerifyResult Verify(byte[] ofdBytes) => Verify(ofdBytes, (NetOfd.Core.OfdInputOptions?)null);

    /// <summary>按输入资源上限验证 OFD 字节中的所有签名。</summary>
    public static VerifyResult Verify(byte[] ofdBytes, NetOfd.Core.OfdInputOptions? inputOptions)
    {
        Dictionary<string, byte[]> map;
        try
        {
            map = OfdSigner.ReadZip(ofdBytes, inputOptions);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
        {
            return new VerifyResult { AllValid = false, Error = $"无法读取 OFD 数据：{ex.Message}" };
        }
        return VerifyCore(map);
    }

    /// <summary>
    /// P0-S2/S3：按策略验证 OFD 文件中的所有签名。
    /// <para>未传 <paramref name="policy"/> 或策略未启用时，行为与 <see cref="Verify(string)"/> 完全一致。</para>
    /// </summary>
    public static VerifyResult Verify(string ofdPath, SignatureValidationPolicy? policy)
        => Verify(ofdPath, policy, null);

    /// <summary>同时指定验签策略与输入资源上限。</summary>
    public static VerifyResult Verify(string ofdPath, SignatureValidationPolicy? policy, NetOfd.Core.OfdInputOptions? inputOptions)
    {
        Dictionary<string, byte[]> map;
        try { map = OfdSigner.ReadZip(ofdPath, inputOptions); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
        { return new VerifyResult { AllValid = false, Error = $"无法读取 OFD 文件：{ex.Message}" }; }
        return VerifyCore(map, policy);
    }

    /// <summary>P0-S2/S3：按策略验证 OFD 字节中的所有签名。</summary>
    public static VerifyResult Verify(byte[] ofdBytes, SignatureValidationPolicy? policy)
        => Verify(ofdBytes, policy, null);

    /// <summary>同时指定验签策略与输入资源上限。</summary>
    public static VerifyResult Verify(byte[] ofdBytes, SignatureValidationPolicy? policy, NetOfd.Core.OfdInputOptions? inputOptions)
    {
        Dictionary<string, byte[]> map;
        try { map = OfdSigner.ReadZip(ofdBytes, inputOptions); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException)
        { return new VerifyResult { AllValid = false, Error = $"无法读取 OFD 数据：{ex.Message}" }; }
        return VerifyCore(map, policy);
    }

    private static VerifyResult VerifyCore(Dictionary<string, byte[]> map, SignatureValidationPolicy? policy = null)
    {
        // 定位签名列表文件：优先 OFD.xml 中的 DocBody/Signatures@Loc，否则扫描
        string? listFile = null;
        if (map.TryGetValue("OFD.xml", out var ofdBytes))
            listFile = SignatureModels.ParseSignaturesLoc(ofdBytes);
        listFile ??= map.Keys.FirstOrDefault(k => k.Replace('\\', '/').EndsWith("/Signs/Signatures.xml"));

        if (listFile == null || !map.TryGetValue(listFile, out var listBytes))
            return new VerifyResult { AllValid = false, Error = "未找到签名列表文件（Signatures.xml）" };

        var records = SignatureModels.ParseSignatureRecords(listBytes);
        if (records.Count == 0)
            return new VerifyResult { AllValid = false, Error = "签名列表为空" };

        // P1-PERF4：多签名并行验签（各签名校验相互独立），默认开启；
        // 单签名或显式关闭时保持原串行语义。摘要结果经 ComputeCached 跨签名复用。
        List<SignatureVerifyResult> results;
        if (SignatureVerificationOptions.ParallelEnabled && records.Count > 1)
        {
            var arr = new SignatureVerifyResult[records.Count];
            Parallel.For(0, records.Count, new ParallelOptions
            {
                MaxDegreeOfParallelism = SignatureVerificationOptions.MaxDegreeOfParallelism > 0
                    ? SignatureVerificationOptions.MaxDegreeOfParallelism
                    : -1
            }, i =>
            {
                var (id, type, baseLoc, _) = records[i];
                arr[i] = VerifyOne(map, id, type, baseLoc, policy);
            });
            results = arr.ToList();
        }
        else
        {
            results = new List<SignatureVerifyResult>();
            foreach (var (id, type, baseLoc, _) in records)
                results.Add(VerifyOne(map, id, type, baseLoc, policy));
        }

        return new VerifyResult
        {
            AllValid = results.All(r => r.Valid),
            SignatureCount = results.Count,
            Signatures = results
        };
    }

    private static SignatureVerifyResult VerifyOne(
        Dictionary<string, byte[]> map, string id, string type, string baseLoc,
        SignatureValidationPolicy? policy)
    {
        try
        {
            var normBaseLoc = baseLoc.TrimStart('/').Replace('\\', '/');
            if (!map.TryGetValue(normBaseLoc, out var descBytes))
                return Fail(id, type, $"签名描述文件缺失：{normBaseLoc}");

            // 1. References 杂凑校验（P1-S5：严格按 References/@CheckMethod 选择摘要；
            //    未声明时同时尝试 MD5（Java/Go 缺省）与 SM3（历史 NetOfd 行为），避免跨实现误判）
            var refs = SignatureModels.ParseReferences(descBytes);
            var checkMethod = SignatureModels.ParseCheckMethod(descBytes);
            var candidates = SignatureDigest.Candidates(checkMethod);
            // P0-3：记录实际命中的摘要算法。CheckMethod 缺失时候选含 MD5+SM3，
            // 策略门槛必须按"实际命中"执行，否则声明空的 MD5 签名可绕过拒绝弱算法策略。
            var usedMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int mismatch = 0;
            foreach (var r in refs)
            {
                var entryName = r.FileRef.TrimStart('/').Replace('\\', '/');
                if (!map.TryGetValue(entryName, out var content))
                {
                    mismatch++;
                    continue;
                }
                byte[]? expected;
                try { expected = Convert.FromBase64String(r.CheckValue); }
                catch (FormatException) { mismatch++; continue; }
                bool anyMatch = false;
                foreach (var method in candidates)
                {
                    if (expected.Length != SignatureDigest.DigestSize(method)) continue;
                    if (SignatureDigest.ComputeCached(method, content).AsSpan().SequenceEqual(expected))
                    { anyMatch = true; usedMethods.Add(method); break; }
                }
                if (!anyMatch) mismatch++;
            }

            // 2. 读取签名值文件
            var signedValueLoc = SignatureModels.ParseSignedValueLoc(descBytes);
            var normSvl = signedValueLoc?.TrimStart('/').Replace('\\', '/');
            if (normSvl == null || !map.TryGetValue(normSvl, out var svBytes))
                return Fail(id, type, "签名值文件缺失");

            // 3. 印章匹配检查（对齐 Java OFDValidator.checkSealMatch）：
            //    电子签章时若 SignedInfo 中声明了 <Seal BaseLoc>，则比对 Seal.esl 与签章数据内嵌印章
            byte[]? sealForPolicy = null;
            if (!string.Equals(type, "Sign", StringComparison.OrdinalIgnoreCase))
            {
                var sealLoc = SignatureModels.ParseSealBaseLoc(descBytes);
                if (!string.IsNullOrEmpty(sealLoc))
                {
                    var normSeal = sealLoc.TrimStart('/').Replace('\\', '/');
                    if (!map.TryGetValue(normSeal, out var sealBytes))
                        return Fail(id, type, $"电子印章文件缺失：{normSeal}");
                    if (!CheckSealMatch(sealBytes, svBytes))
                        return Fail(id, type, "印章(Seal.esl)与电子签章数据(SignedValue.dat)中的印章不匹配");
                    sealForPolicy = sealBytes;
                }
            }

            // 4. 解析 SignedValue 并 SM2 验签（自动识别 SES_V1 / SES_V4 / SES_V5 / GB/T 35275）
            var verify = VerifySignedValue(svBytes, descBytes, type);
            var parsed = verify.Parsed;

            // 5. 提取签章信息
            var cert2 = CertUtil.ToDotNet(parsed.Cert);
            var subject = cert2.Subject;
            DateTime? signTime = null;
            var timeStr = verify.TimeInfoText;
            if (TryParseTimeText(timeStr, out var dt2)) signTime = dt2;

            // 6. P0-S2/S3：证书链 / 有效期 / 离线吊销 / RFC3161 时间戳（可选策略）
            CertificateTrustCheck? trust = null;
            RevocationCheck? revocation = null;
            TimestampCheck? timestamp = null;
            if (policy is { IsEnabled: true })
            {
                if (policy.TrustAnchors.Count > 0)
                {
                    trust = CertificateTrustValidator.VerifyChain(parsed.Cert, policy.TrustAnchors,
                        policy.IntermediateCertificates, policy.VerificationTime, policy.ClockSkew,
                        policy.RequireDigitalSignatureKeyUsage, policy.CheckValidityPeriod);
                }
                revocation = CertificateTrustValidator.CheckRevocation(parsed.Cert,
                    policy.CrlResponses, policy.OcspResponses, policy.VerificationTime,
                    policy.RevocationMaxAge, policy.RequireRevocationEvidence, policy.FailOnMissingRevocationEvidence);
                if (policy.TimestampTokens.Count > 0)
                {
                    var anchors = policy.TimestampTrustAnchors.Count > 0
                        ? policy.TimestampTrustAnchors : policy.TrustAnchors;
                    // P1-C：按 messageImprint 选出绑定当前签名值的 token；无匹配时保留 [0] 兼容旧行为。
                    var token = policy.TimestampTokens.FirstOrDefault(t => Rfc3161Verifier.MatchesData(t, svBytes))
                                 ?? policy.TimestampTokens[0];
                    timestamp = Rfc3161Verifier.Verify(
                        token, svBytes, parsed.Cert, anchors,
                        policy.RequireTimestampBindsSignerCertificate);
                }
            }

            // P0-S2/S3：任一已执行的检查明确失败 → 整体无效（策略未启用时不改变结果）
            var policyErrors = new List<string>();
            if (trust is { Valid: false }) policyErrors.Add(trust.Error ?? "证书链校验失败");
            if (revocation is { Revoked: true }) policyErrors.Add(revocation.Error ?? "证书已吊销");
            if (revocation is { Checked: true, Revoked: null } && policy is { FailOnMissingRevocationEvidence: true })
                policyErrors.Add(revocation.Error ?? "缺少吊销证据");
            if (timestamp is { Valid: false }) policyErrors.Add(timestamp.Error ?? "时间戳验证失败");
            if (policy is { RequireTimestamp: true } && timestamp is null)
                policyErrors.Add("策略要求 RFC3161 时间戳，但未提供 token");

            // P2-合规：摘要算法门槛（拒绝弱算法 / 白名单校验）。
            // P0-3：未声明 CheckMethod 时按实际命中的算法检查（Candidates 含 MD5+SM3），
            //       任一命中算法违规即失败；不再因 Canonical(null)==null 而整段跳过。
            if (policy is not null)
            {
                var declared = SignatureDigest.Canonical(checkMethod);
                var methodsToCheck = declared is not null
                    ? new[] { declared }
                    : usedMethods.ToArray();
                foreach (var method in methodsToCheck)
                {
                    var violation = policy.CheckDigestAlgorithm(method);
                    if (violation is not null) policyErrors.Add(violation);
                }
            }

            // P0-S1/S4：电子印章自身签名、证书列表与有效期（仅在传入策略时执行）。
            if (policy is not null && sealForPolicy is not null)
            {
                SealInfo? sealInfo = null;
                try { sealInfo = SesSeal.Parse(sealForPolicy); }
                catch (Exception ex) when (ex is SignException or ArgumentException or InvalidOperationException)
                {
                    // P1-A：只要启用了任一印章检查，解析失败就不能静默放过；
                    //       显式开关 FailOnUnparseableSeal 可让"完全不检查印章"的场景也失败。
                    var sealChecksEnabled = policy.FailOnUnparseableSeal ||
                        policy.CheckSealSelfSignature || policy.RequireSealCertInCertList || policy.CheckSealValidityPeriod;
                    if (sealChecksEnabled)
                        policyErrors.Add($"电子印章结构无法解析为 SESeal：{ex.Message}");
                }
                if (sealInfo is not null)
                {
                    if (policy.CheckSealSelfSignature)
                    {
                        bool selfOk;
                        try { selfOk = sealInfo.Verify(); }
                        catch (Exception ex) when (ex is SignException or ArgumentException) { selfOk = false; }
                        if (!selfOk) policyErrors.Add("电子印章自身签名验证失败");
                    }
                    // P1-B：空证书列表不再自动放行 —— 列表为空说明印章证书链证据缺失。
                    if (policy.RequireSealCertInCertList &&
                        !sealInfo.Certs.Any(c => c.AsSpan().SequenceEqual(sealInfo.CertDer)))
                        policyErrors.Add("印章证书未出现在 eSealInfo 的证书列表中");
                    if (policy.CheckSealValidityPeriod)
                    {
                        var now = (policy.VerificationTime ?? DateTime.UtcNow).ToUniversalTime();
                        var skew = policy.ClockSkew;
                        if (sealInfo.ValidStart is DateTime start && now < start - skew)
                            policyErrors.Add("电子印章尚未生效");
                        if (sealInfo.ValidEnd is DateTime end && now > end + skew)
                            policyErrors.Add("电子印章已过期");
                    }
                }
            }

            var valid = mismatch == 0 && policyErrors.Count == 0;
            var error = mismatch > 0
                ? $"{mismatch} 个受保护文件杂凑不一致（可能被篡改）"
                : policyErrors.Count > 0 ? string.Join("；", policyErrors) : null;

            return new SignatureVerifyResult
            {
                SignId = id,
                Type = type,
                Valid = valid,
                Error = error,
                CertSubject = subject,
                SignTime = timestamp is { Valid: true } ? timestamp.Time : signTime,
                ReferenceCount = refs.Count,
                ReferenceMismatch = mismatch,
                PropertyInfo = parsed.PropertyInfo,
                CertTrustChecked = trust?.Checked,
                CertTrustValid = trust?.Valid,
                CertTrustError = trust?.Error,
                RevocationChecked = revocation?.Checked,
                CertRevoked = revocation?.Revoked,
                RevocationError = revocation?.Error,
                TimestampChecked = timestamp?.Checked,
                TimestampValid = timestamp?.Valid,
                TimestampError = timestamp?.Error,
                TimestampTime = timestamp?.Time
            };
        }
        catch (Exception ex)
        {
            return Fail(id, type, ex.Message);
        }
    }

    private static SignatureVerifyResult Fail(string id, string type, string error)
        => new SignatureVerifyResult { SignId = id, Type = type, Valid = false, Error = error };

    // 宽容解析签章时间（支持 "yyyy-MM-dd HH:mm:ss" 与 GeneralizedTime 形式）
    private static bool TryParseTimeText(string s, out DateTime dt)
    {
        dt = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        // 去掉尾部时区（Z / +0800 / +08:00 等），避免误伤日期中的 '-' 分隔符
        var clean = System.Text.RegularExpressions.Regex.Replace(
            s.Trim(), @"(Z|z|[+-]\d{2}:?\d{2})\s*$", "");
        clean = clean.Replace("T", " ").Trim();
        if (DateTime.TryParse(clean, out dt)) return true;
        var compact = clean.Replace(" ", "").Replace("-", "").Replace(":", "").Trim();
        if (compact.Length == 14 &&
            DateTime.TryParseExact(compact, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out dt))
            return true;
        return false;
    }

    // 签章值验证结果（兼容 SES_V1 / SES_V4 / GB/T 35275）
    private sealed record SignedValueVerify
    {
        public required SesV1.ParsedSignedValue Parsed { get; init; }
        public required string TimeInfoText { get; init; }
    }

    /// <summary>解析签章值并做 SM2 验签，依据签名类型自动识别 SES_V1 / SES_V4 / SES_V5 / GB/T 35275 结构。</summary>
    /// <remarks>
    /// 与 Java OFDValidator 一致：按 Signatures.xml 中的 Type 选择验证容器，
    /// "Sign"（数字签名）→ <see cref="Gbt35275ValidateContainer"/>；
    /// "Seal"（电子签章）→ <see cref="SesV1ValidateContainer"/> / <see cref="SesV4ValidateContainer"/> /
    /// <see cref="SesV5ValidateContainer"/>（版本由 <see cref="SesVersionParser"/> 自动识别）。
    /// </remarks>
    private static SignedValueVerify VerifySignedValue(byte[] svBytes, byte[] descBytes, string type)
    {
        try
        {
            var seq = Asn1Sequence.GetInstance(Asn1Object.FromByteArray(svBytes));

            bool isGbt = seq.Count > 0 &&
                seq[0] is DerObjectIdentifier oid &&
                OIDs.SignedData.Equals(oid);

            if (string.Equals(type, "Sign", StringComparison.OrdinalIgnoreCase))
            {
                if (!isGbt)
                    throw new InvalidSignedValueException("数字签名值不符合 GB/T 35275 格式（旧版裸 SM2 签名需外部公钥验证，已废弃）");
                new Gbt35275ValidateContainer().Validate("Sign", "", descBytes, svBytes);
                return VerifyGbt35275(seq, descBytes);
            }

            // Seal（电子签章）：GB/T 35275 结构（少见）或 SES_V1/V4/V5
            if (isGbt)
            {
                new Gbt35275ValidateContainer().Validate("Sign", "", descBytes, svBytes);
                return VerifyGbt35275(seq, descBytes);
            }

            // 依据版本解析结果选择验证容器
            var holder = SesVersionParser.ParseSesSignatureVersion(svBytes);
            switch (holder.Version)
            {
                case SesVersion.V1:
                    new SesV1ValidateContainer().Validate(type, "", descBytes, svBytes);
                    break;
                case SesVersion.V4:
                    new SesV4ValidateContainer().Validate(type, "", descBytes, svBytes);
                    break;
                case SesVersion.V5:
                    new SesV5ValidateContainer().Validate(type, "", descBytes, svBytes);
                    break;
                default:
                    throw new InvalidSignedValueException($"不支持的电子签章数据版本：{holder.Version}");
            }

            if (holder.Version == SesVersion.V1)
            {
                var v1 = SesV1.ParseAndVerify(svBytes, descBytes);
                return new SignedValueVerify
                {
                    Parsed = v1,
                    TimeInfoText = System.Text.Encoding.UTF8.GetString(v1.TimeInfo)
                };
            }

            var v4 = SesV4.ParseAndVerify(svBytes, descBytes);
            return new SignedValueVerify
            {
                Parsed = new SesV1.ParsedSignedValue
                {
                    Version = v4.Version,
                    DataHash = v4.DataHash,
                    TimeInfo = System.Text.Encoding.UTF8.GetBytes(v4.TimeInfo),
                    PropertyInfo = v4.PropertyInfo,
                    Cert = v4.Cert,
                    TbsDer = v4.TbsDer,
                    Signature = v4.Signature
                },
                TimeInfoText = v4.TimeInfo
            };
        }
        catch (OfdVerifyException)
        {
            throw;
        }
        catch (ArgumentException ex)
        {
            throw new InvalidSignedValueException(ex.Message, ex);
        }
        catch (SignException ex)
        {
            throw new InvalidSignedValueException(ex.Message, ex);
        }
        catch (Exception ex)
        {
            throw new SignException($"SES_Signature 结构解析失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 印章匹配检查：比对 Seal.esl 文件内容与电子签章数据（SES_Signature）中内嵌的印章是否一致。
    /// 对应 Java OFDValidator.checkSealMatch。
    /// </summary>
    private static bool CheckSealMatch(byte[] sealBytes, byte[] signedValueBytes)
    {
        Asn1Encodable esealObj;
        try
        {
            var holder = SesVersionParser.ParseSesSignatureVersion(signedValueBytes);
            var tbs = Asn1Sequence.GetInstance(holder.ObjSeq[0]);
            // TBS_Sign[1] 为电子印章（SES_V1 中可能为 [0] EXPLICIT 标记或 NULL）
            esealObj = tbs[1] is DerTaggedObject tagged ? tagged.GetBaseObject() : tbs[1];
        }
        catch (Exception)
        {
            return false;
        }

        if (esealObj is DerNull) return false;

        // DER 编码后与 Seal.esl 文件内容比对
        byte[] expect = esealObj.GetEncoded();
        return expect.AsSpan().SequenceEqual(sealBytes);
    }

    /// <summary>提取 GB/T 35275 SignedData 结构中的签章信息（验证已由容器完成）。</summary>
    private static SignedValueVerify VerifyGbt35275(Asn1Sequence seq, byte[] descBytes)
    {
        var contentInfo = ContentInfo.GetInstance(seq);
        var signedData = SignedData.GetInstance(contentInfo.Content);
        var cert = FindFirstSignCert(signedData);
        if (cert == null)
            throw new SignException("GBT35275 签名值中没有找到签名证书");
        return new SignedValueVerify
        {
            Parsed = new SesV1.ParsedSignedValue
            {
                Version = 0,
                DataHash = Array.Empty<byte>(),
                TimeInfo = Array.Empty<byte>(),
                PropertyInfo = string.Empty,
                Cert = cert,
                TbsDer = descBytes,
                Signature = Array.Empty<byte>()
            },
            TimeInfoText = string.Empty
        };
    }

    /// <summary>在 SignedData 中查找第一个签名者对应的证书。</summary>
    private static Org.BouncyCastle.X509.X509Certificate? FindFirstSignCert(SignedData signedData)
    {
        if (signedData.SignerInfos == null) return null;
        foreach (var item in signedData.SignerInfos)
        {
            var si = SignerInfo.GetInstance(item);
            var asn1Cert = signedData.GetSignCert(si.IssuerAndSerialNumber);
            if (asn1Cert != null)
                return new Org.BouncyCastle.X509.X509Certificate(asn1Cert.GetEncoded());
        }
        return null;
    }
}
