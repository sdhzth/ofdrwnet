using System.Security.Cryptography.X509Certificates;

namespace NetOfd.Sign;

/// <summary>
/// P0-S2/S3：验签时的证书链、吊销与 RFC3161 时间戳策略（纯离线证据）。
/// <para>
/// 本类型只描述"用什么证据校验"，不发起任何网络请求：信任锚、中间证书、CRL/OCSP 响应、
/// 时间戳 token 都必须由调用方从本地文件或内部系统读入后传入（适配纯内网离线部署）。
/// 未传入策略时 <see cref="OfdValidator"/> 行为与旧版完全一致，不新增任何检查。
/// </para>
/// </summary>
public sealed class SignatureValidationPolicy
{
    /// <summary>受信任的 CA 证书（DER 或 PEM，可多张）。至少一张才能构建信任链。</summary>
    public IReadOnlyList<byte[]> TrustAnchors { get; init; } = Array.Empty<byte[]>();

    /// <summary>中间 CA 证书（DER 或 PEM，可多张），用于补齐证书路径。</summary>
    public IReadOnlyList<byte[]> IntermediateCertificates { get; init; } = Array.Empty<byte[]>();

    /// <summary>校验证书路径时的参考时间。null = 使用当前系统时间。</summary>
    public DateTime? VerificationTime { get; init; }

    /// <summary>允许的时间偏差（默认 5 分钟，覆盖时钟漂移与时间戳生成延迟）。</summary>
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>是否要求签名证书具备数字签名 KeyUsage（默认 true）。</summary>
    public bool RequireDigitalSignatureKeyUsage { get; init; } = true;
    /// <summary>是否校验证书有效期（默认 true）。</summary>
    public bool CheckValidityPeriod { get; init; } = true;

    /// <summary>离线 CRL 响应（DER，可多张）。可来自内部 CRL 分发点的本地缓存。</summary>
    public IReadOnlyList<byte[]> CrlResponses { get; init; } = Array.Empty<byte[]>();
    /// <summary>离线 OCSP 响应（DER，可多张）。可来自内部 OCSP 的本地缓存。</summary>
    public IReadOnlyList<byte[]> OcspResponses { get; init; } = Array.Empty<byte[]>();
    /// <summary>吊销证据最大有效期（null = 不检查新鲜度）。</summary>
    public TimeSpan? RevocationMaxAge { get; init; }

    /// <summary>吊销证据缺失时是否判失败（默认 false：只有明确查到吊销才失败）。</summary>
    public bool FailOnMissingRevocationEvidence { get; init; }

    /// <summary>是否要求提供吊销证据（默认 false）。</summary>
    public bool RequireRevocationEvidence { get; init; }

    /// <summary>是否要求每个签名都有 RFC3161 时间戳（默认 false）。</summary>
    public bool RequireTimestamp { get; init; }

    /// <summary>外部提供的 RFC3161 TimeStampToken（DER，可多张），按签名证书绑定匹配。</summary>
    public IReadOnlyList<byte[]> TimestampTokens { get; init; } = Array.Empty<byte[]>();
    /// <summary>时间戳 TSA 证书信任锚（缺省复用 <see cref="TrustAnchors"/>）。</summary>
    public IReadOnlyList<byte[]> TimestampTrustAnchors { get; init; } = Array.Empty<byte[]>();
    /// <summary>
    /// 是否额外要求 RFC3161 ESSCertID 绑定 OFD 签名证书（行业扩展，默认 false）。
    /// <para>标准 RFC3161 中 ESSCertID 绑定的是 TSA 自身证书，数据绑定由 messageImprint 完成；
    /// 打开此开关会额外要求 token 的 ESSCertID 同时匹配签名证书，可能误杀合规 token，仅供特定行业规范要求时使用。</para>
    /// </summary>
    public bool RequireTimestampBindsSignerCertificate { get; init; }

    // ── P2-合规：摘要算法门槛（对标 Go SignaturePolicy）──────────────
    /// <summary>
    /// 明确拒绝的摘要算法（标准名，大小写不敏感）。默认拒绝 MD5 与 SHA1。
    /// 设为 null 表示不拒绝任何算法。
    /// </summary>
    public IReadOnlySet<string>? RejectedDigestAlgorithms { get; init; }
        = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SignatureDigest.Md5, "SHA1" };

    /// <summary>
    /// 允许的摘要算法白名单（标准名，大小写不敏感）。null = 不限制；
    /// 非空时声明的算法必须命中，否则判失败。
    /// </summary>
    public IReadOnlySet<string>? AllowedDigestAlgorithms { get; init; }

        = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            SignatureDigest.Sm3, "SHA256", "SHA384", "SHA512", "SHA224", "SHA512-224", "SHA512-256",
        };

    // ── P0-S1/S4：电子印章自身签名与有效期（仅在传入策略时执行）──────
    /// <summary>是否校验电子印章（SESeal）自身的 SM2 签名（默认 true）。</summary>
    public bool CheckSealSelfSignature { get; init; } = true;

    /// <summary>是否校验电子印章有效期（ValidStart/ValidEnd，默认 true）。</summary>
    public bool CheckSealValidityPeriod { get; init; } = true;

    /// <summary>是否要求印章证书出现在 eSealInfo.property 的证书列表中（默认 true）。</summary>
    public bool RequireSealCertInCertList { get; init; } = true;

    /// <summary>电子印章结构无法解析为 SESeal 时是否判失败（默认 false：跳过检查）。</summary>
    public bool FailOnUnparseableSeal { get; init; }

        = false;

    /// <summary>
    /// 检查单个摘要算法是否违反本策略；返回 null 表示允许（P0-3：按实际命中算法调用）。
    /// </summary>
    public string? CheckDigestAlgorithm(string method)
    {
        if (RejectedDigestAlgorithms is { Count: > 0 } rejected && rejected.Contains(method))
            return $"签名摘要算法 {method} 被策略拒绝";
        if (AllowedDigestAlgorithms is { Count: > 0 } allowed && !allowed.Contains(method))
            return $"签名摘要算法 {method} 不在允许列表中";
        return null;
    }

    /// <summary>是否启用全部检查（只要有任一项证据/开关即视为启用）。</summary>
    public bool IsEnabled =>
        TrustAnchors.Count > 0 || CrlResponses.Count > 0 || OcspResponses.Count > 0 ||
        TimestampTokens.Count > 0 || RequireTimestamp || RequireRevocationEvidence ||
        RejectedDigestAlgorithms is { Count: > 0 } || AllowedDigestAlgorithms is { Count: > 0 };
}
