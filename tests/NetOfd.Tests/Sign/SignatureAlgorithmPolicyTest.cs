using NetOfd.Core;
using NetOfd.Emr;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>
/// P2-合规：验签摘要算法策略门槛（对标 Go SignaturePolicy）。
/// </summary>
public class SignatureAlgorithmPolicyTest
{
    private static byte[] BuildSampleOfd()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_algpolicy_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "Sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("算法策略测试").SetFontSize(8d));
        return File.ReadAllBytes(path);
    }

    private static byte[] SignWith(string method)
    {
        var kp = GmCrypto.GenerateSm2KeyPair();
        var cert = CertUtil.GenerateSelfSignedSm2("NetOfd Algorithm Policy Test", kp);
        return OfdSigner.Sign(BuildSampleOfd(), kp, cert, "2026-12-17 10:00:00", checkMethod: method);
    }

    [Theory]
    [InlineData(SignatureDigest.Md5)]
    [InlineData("SHA1")]
    public void DefaultPolicy_ShouldRejectWeakDigests(string method)
    {
        var signed = SignWith(method);
        Assert.True(OfdValidator.Verify(signed).AllValid, "无策略时旧行为必须通过");

        var result = OfdValidator.Verify(signed, new SignatureValidationPolicy());
        Assert.False(result.AllValid, $"{method} 应被默认策略拒绝");
        Assert.Contains("被策略拒绝", result.Signatures[0].Error ?? "");
    }

    [Fact]
    public void DefaultPolicy_ShouldAcceptStrongDigest()
    {
        var signed = SignWith("SHA256");
        var result = OfdValidator.Verify(signed, new SignatureValidationPolicy());
        Assert.True(result.AllValid, result.Error);
    }

    [Fact]
    public void MissingCheckMethod_ShouldStillCheckActuallyMatchedAlgorithm()
    {
        // P0-3：CheckMethod 空时 Candidates 仍含 MD5；策略必须按"实际命中"的算法执行，
        // 不能因为 Canonical(null)==null 就整段跳过（否则 MD5 签名可绕过默认策略）。
        Assert.Contains(SignatureDigest.Md5, SignatureDigest.Candidates(null));
        Assert.Null(SignatureDigest.Canonical(null));

        var policy = new SignatureValidationPolicy();
        Assert.Contains("被策略拒绝", policy.CheckDigestAlgorithm(SignatureDigest.Md5)!);
        Assert.Null(policy.CheckDigestAlgorithm(SignatureDigest.Sm3));
        Assert.Null(policy.CheckDigestAlgorithm("SHA256"));
    }

    [Fact]
    public void CustomWhitelist_ShouldRejectDigestNotInList()
    {
        var signed = SignWith("SHA256");
        var policy = new SignatureValidationPolicy
        {
            AllowedDigestAlgorithms = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SignatureDigest.Sm3 },
            RejectedDigestAlgorithms = null,
        };
        var result = OfdValidator.Verify(signed, policy);
        Assert.False(result.AllValid);
        Assert.Contains("不在允许列表", result.Signatures[0].Error ?? "");
    }
}
