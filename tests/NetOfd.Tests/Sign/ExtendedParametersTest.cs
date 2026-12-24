using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core.Crypto;
using NetOfd.Core.Signatures;
using NetOfd.Layout;
using NetOfd.Layout.Element;
using NetOfd.Sign;
using Xunit;

namespace NetOfd.Tests.Sign;

/// <summary>
/// 对齐 Java OFDSigner.setParameters / OFDEncryptor.setParameters：
/// 签名描述与加密描述均须把 Parameters 扩展属性写入 XML。
/// </summary>
public class ExtendedParametersTest
{
    private static readonly XNamespace Ns = "http://www.ofdspec.org/2016";

    private static Parameters MakeParameters() => new Parameters()
        .AddParameter("SignaturePolicy", "GB/T 35275-2017")
        .AddParameter("BusinessType", "string", "EMR");

    [Fact]
    public void BuildSignatureDescription_WritesParameters()
    {
        var bytes = SignatureModels.BuildSignatureDescriptionBytes(
            "NetOfd.Sign", "netofd", "1.0.0",
            OfdSigner.SignatureMethod, "2026-12-19 10:00:00",
            new[] { new SignatureModels.ReferenceItem { FileRef = "/OFD.xml", CheckValue = "AAAA" } },
            "/Doc_0/Signs/Sign_1/SignedValue.dat",
            parameters: MakeParameters());

        var root = XDocument.Parse(Encoding.UTF8.GetString(bytes)).Root!;
        var signedInfo = root.Element(Ns + "SignedInfo")!;
        var p = signedInfo.Element(Ns + "Parameters");
        Assert.NotNull(p);
        var items = p!.Elements(Ns + "Parameter").ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal("SignaturePolicy", items[0].Attribute("Name")?.Value);
        Assert.Equal("GB/T 35275-2017", items[0].Value);
        Assert.Equal("EMR", items[1].Value);
        Assert.Equal("string", items[1].Attribute("Type")?.Value);
        // 未传时不得出现空 Parameters 节点
        var plain = XDocument.Parse(Encoding.UTF8.GetString(SignatureModels.BuildSignatureDescriptionBytes(
            "NetOfd.Sign", "netofd", "1.0.0", OfdSigner.SignatureMethod, "2026-12-19 10:00:00",
            new[] { new SignatureModels.ReferenceItem { FileRef = "/OFD.xml", CheckValue = "AAAA" } },
            "/Doc_0/Signs/Sign_1/SignedValue.dat"))).Root!;
        Assert.Null(plain.Element(Ns + "SignedInfo")!.Element(Ns + "Parameters"));
    }

    [Fact]
    public void Sign_WritesParameters_AndStillVerifies()
    {
        string path = Path.Combine(Path.GetTempPath(), "netofd_ext_params.ofd");
        if (File.Exists(path)) File.Delete(path);
        using (var doc = new OFDDoc(path))
            doc.Add(new Paragraph().AddText("扩展属性签名验证"));

        var kp = GmCrypto.GenerateSm2KeyPair();
        var cert = CertUtil.GenerateSelfSignedSm2("ExtParams Signer", kp);
        byte[] signed = OfdSigner.Sign(File.ReadAllBytes(path), kp, cert,
            "2026-12-19 10:00:00", parameters: MakeParameters());

        using var ms = new MemoryStream(signed);
        using var za = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = za.Entries.First(e => e.FullName.Replace('\\', '/') == "Doc_0/Signs/Sign_1/Signature.xml");
        using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
        var root = XDocument.Parse(sr.ReadToEnd()).Root!;
        Assert.NotNull(root.Element(Ns + "SignedInfo")!.Element(Ns + "Parameters"));
        Assert.True(OfdValidator.Verify(signed).AllValid, "含 Parameters 的签名应仍可验签通过");
    }

    [Fact]
    public void EncryptInfo_Parameters_RoundTrip()
    {
        var info = new CT_EncryptInfo().SetID("1").SetParameters(MakeParameters());
        var xml = info.Element.ToString();
        Assert.Contains("<Parameters", xml);
        var parsed = new CT_EncryptInfo(XElement.Parse(xml));
        var p = parsed.GetParameters();
        Assert.NotNull(p);
        Assert.Equal(2, p!.GetParameters().Count);
        Assert.Equal("EMR", p.GetParameter("BusinessType")?.Value);

        parsed.SetParameters(null);
        Assert.Null(parsed.GetParameters());
    }
}
