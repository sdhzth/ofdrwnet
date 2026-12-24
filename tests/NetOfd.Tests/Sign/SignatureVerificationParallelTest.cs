using System;
using System.IO;
using System.Linq;
using System.Text;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using NetOfd.Sign.Sm2Strut;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>
/// P1-PERF4 回归：验签多签名并行与摘要缓存。
/// <para>
/// 并行验签必须保持与串行完全一致的结果；摘要缓存只能按 (算法, 内容) 命中，
/// 不能因算法不同或内容不同而误复用，也不能因缓存导致内容变更后的结果失真。
/// </para>
/// </summary>
public class SignatureVerificationParallelTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_verify_parallel_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static byte[] BuildSampleOfd()
    {
        var path = Path.Combine(OutDir(), "Sample.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("验签并行测试文档").SetFontSize(10d));
        return File.ReadAllBytes(path);
    }

    private static byte[] BuildTwoSignatureOfd()
    {
        var ofdBytes = BuildSampleOfd();
        var kp1 = GmCrypto.GenerateSm2KeyPair();
        var kp2 = GmCrypto.GenerateSm2KeyPair();
        var c1 = new GBT35275DSContainer(CertUtil.GenerateSelfSignedSm2("Signer One", kp1), kp1);
        var c2 = new GBT35275DSContainer(CertUtil.GenerateSelfSignedSm2("Signer Two", kp2), kp2);
        var signed1 = OfdSigner.Sign(ofdBytes, c1, "2026-12-17 09:00:00", signMode: SignMode.ContinueSign);
        return OfdSigner.Sign(signed1, c2, "2026-12-17 10:00:00", signMode: SignMode.ContinueSign);
    }

    [Fact]
    public void ComputeCached_ShouldMatchCompute_AndIsolateAlgorithmAndContent()
    {
        SignatureDigest.ClearCache();
        try
        {
            var data = Encoding.UTF8.GetBytes("摘要缓存一致性测试");
            var other = Encoding.UTF8.GetBytes("摘要缓存一致性测试!");

            // 同算法同内容：缓存命中，字节完全一致
            var first = SignatureDigest.ComputeCached("SHA256", data);
            var cached = SignatureDigest.ComputeCached("SHA256", data);
            Assert.Equal(SignatureDigest.Compute("SHA256", data), first);
            Assert.Equal(first, cached);

            // 不同算法：不得误复用
            Assert.Equal(SignatureDigest.Compute("SM3", data), SignatureDigest.ComputeCached("SM3", data));
            Assert.NotEqual(first, SignatureDigest.ComputeCached("SM3", data));

            // 不同内容：不得误复用
            Assert.Equal(SignatureDigest.Compute("SHA256", other), SignatureDigest.ComputeCached("SHA256", other));
            Assert.NotEqual(first, SignatureDigest.ComputeCached("SHA256", other));

            // 清空缓存后重算仍一致
            SignatureDigest.ClearCache();
            Assert.Equal(first, SignatureDigest.ComputeCached("SHA256", data));
        }
        finally
        {
            SignatureDigest.ClearCache();
        }
    }

    [Fact]
    public void Verify_TwoSignatures_ParallelShouldMatchSerial()
    {
        var signed = BuildTwoSignatureOfd();

        var oldParallel = SignatureVerificationOptions.ParallelEnabled;
        var oldMax = SignatureVerificationOptions.MaxDegreeOfParallelism;
        try
        {
            SignatureVerificationOptions.ParallelEnabled = false;
            var serial = OfdValidator.Verify(signed);

            SignatureVerificationOptions.ParallelEnabled = true;
            SignatureVerificationOptions.MaxDegreeOfParallelism = 2;
            var parallel = OfdValidator.Verify(signed);

            Assert.True(parallel.AllValid,
                parallel.Error ?? string.Join(" | ", parallel.Signatures.Select(s => s.Error)));
            Assert.Equal(serial.SignatureCount, parallel.SignatureCount);
            Assert.Equal(2, parallel.SignatureCount);
            Assert.Equal(serial.Signatures.Count, parallel.Signatures.Count);
            for (var i = 0; i < serial.Signatures.Count; i++)
            {
                Assert.Equal(serial.Signatures[i].SignId, parallel.Signatures[i].SignId);
                Assert.Equal(serial.Signatures[i].Valid, parallel.Signatures[i].Valid);
                Assert.Equal(serial.Signatures[i].ReferenceMismatch, parallel.Signatures[i].ReferenceMismatch);
            }
        }
        finally
        {
            SignatureVerificationOptions.ParallelEnabled = oldParallel;
            SignatureVerificationOptions.MaxDegreeOfParallelism = oldMax;
            SignatureDigest.ClearCache();
        }
    }
}
