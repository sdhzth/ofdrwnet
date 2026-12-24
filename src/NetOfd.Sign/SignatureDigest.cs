using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Digests;

namespace NetOfd.Sign;

/// <summary>
/// OFD 签名描述文件 <c>References/@CheckMethod</c> 对应的摘要算法解析与计算。
/// <para>
/// Java ofdrw 用 <c>MessageDigest.getInstance(checkMethod, provider)</c> 严格按声明选择摘要，
/// Go ofdgo 支持 SM3/MD5/SHA1/SHA2 全系列并兼容 OID 与别名。此前 NetOfd 读写两侧都写死 SM3，
/// 导致第三方以 SHA256 等算法签发的 OFD 被误判为篡改（P1-S5）。
/// </para>
/// </summary>
public static class SignatureDigest
{
    /// <summary>SM3 算法名（NetOfd 写侧缺省）。</summary>
    public const string Sm3 = "SM3";

    /// <summary>MD5 算法名（Java CheckMethod 枚举缺省 / Go 空值缺省）。</summary>
    public const string Md5 = "MD5";

    /// <summary>
    /// 把算法名/OID/别名归一为标准名；返回 null 表示不支持。
    /// </summary>
    public static string? Canonical(string? method)
    {
        if (string.IsNullOrWhiteSpace(method)) return null;
        var s = method.Trim().ToUpperInvariant().Replace("-", "").Replace("_", "");
        return s switch
        {
            "SM3" or "1.2.156.10197.1.401" => Sm3,
            "MD5" or "1.2.840.113549.2.5" => Md5,
            "SHA1" or "SHA" or "1.3.14.3.2.26" => "SHA1",
            "SHA224" or "2.16.840.1.101.3.4.2.4" => "SHA224",
            "SHA256" or "2.16.840.1.101.3.4.2.1" => "SHA256",
            "SHA384" or "2.16.840.1.101.3.4.2.2" => "SHA384",
            "SHA512" or "2.16.840.1.101.3.4.2.3" => "SHA512",
            "SHA512224" or "SHA512/224" or "2.16.840.1.101.3.4.2.5" => "SHA512-224",
            "SHA512256" or "SHA512/256" or "2.16.840.1.101.3.4.2.6" => "SHA512-256",
            _ => null,
        };
    }

    /// <summary>
    /// 按 <paramref name="method"/> 计算摘要；不支持或为空时回退 SM3（兼容 NetOfd 既有行为）。
    /// </summary>
    public static byte[] Compute(string? method, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var name = Canonical(method) ?? Sm3;
        if (name == Sm3) return GmCrypto.Sm3(data);
        switch (name)
        {
            case Md5: return MD5.HashData(data);
            case "SHA1": return SHA1.HashData(data);
            // P0-1：SHA-224 不是 SHA-256 截断；SHA-512/224 与 SHA-512/256 同理。
            // 此前用 SHA256.HashData(data, new byte[28]) 必抛 ArgumentException（目标缓冲区过短），
            // 改用 BC 的 FIPS 摘要实现（与 SM3 同样走 BC，跨平台一致）。
            case "SHA224": return Digest(new Sha224Digest(), data);
            case "SHA256": return SHA256.HashData(data);
            case "SHA384": return SHA384.HashData(data);
            case "SHA512": return SHA512.HashData(data);
            case "SHA512-224": return Digest(new Sha512tDigest(224), data);
            case "SHA512-256": return Digest(new Sha512tDigest(256), data);
            default: return GmCrypto.Sm3(data);
        }
    }

    /// <summary>
    /// 验签候选摘要算法列表。声明了 CheckMethod 时只返回该算法；
    /// 未声明时同时尝试 MD5（Go/Java 缺省）与 SM3（历史 NetOfd/OFD 常见做法），避免误判。
    /// </summary>
    public static IReadOnlyList<string> Candidates(string? method)
    {
        var canonical = Canonical(method);
        if (canonical is not null) return [canonical];
        return [Md5, Sm3];
    }

    /// <summary>用 BC 摘要实现计算摘要（P0-1）。</summary>
    private static byte[] Digest(IDigest digest, byte[] data)
    {
        digest.BlockUpdate(data, 0, data.Length);
        var result = new byte[digest.GetDigestSize()];
        digest.DoFinal(result, 0);
        return result;
    }

    /// <summary>摘要值字节长度（用于快速预筛）。</summary>
    public static int DigestSize(string? method) => Canonical(method) switch
    {
        Md5 => 16,
        "SHA1" => 20,
        "SHA224" or "SHA512-224" => 28,        "SHA256" or "SHA512-256" => 32,
        "SHA384" => 48,
        "SHA512" => 64,
        _ => 32,
    };

    // P1-PERF4：摘要结果缓存。key = (算法, 内容 SHA256 前 16 字节)，
    // 多签名引用同一文件时避免重复计算 SM3/SHA256；只缓存定长摘要值，不缓存大文件内容。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string), byte[]> s_cache = new();

    /// <summary>带缓存的摘要计算（语义与 <see cref="Compute"/> 一致）。</summary>
    public static byte[] ComputeCached(string? method, byte[] data)
    {
        var name = Canonical(method) ?? Sm3;
        var contentKey = System.Convert.ToHexString(SHA256.HashData(data))[..32];
        return s_cache.GetOrAdd((name, contentKey), _ => Compute(method, data));
    }

    /// <summary>清空摘要缓存（文档内容变更后调用）。</summary>
    public static void ClearCache() => s_cache.Clear();
}
