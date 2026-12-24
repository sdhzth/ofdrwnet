using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Layout.Edit;
using Xunit;

namespace NetOfd.Tests.Edit;

/// <summary>K2：重复大底纹颜色提取为共享 DrawParam（对齐 Go compressPatternPaints）。</summary>
public class PatternPaintExtractorTest
{
    private static byte[] Build(bool withSignature)
    {
        var bigColor = new string('A', 4200);
        var fill = $"<FillColor Value=\"{bigColor}\"/>";
        var page = $"<Page><Content><Layer ID=\"2\">" +
                   $"<PathObject ID=\"3\" Boundary=\"0 0 10 10\">{fill}</PathObject>" +
                   $"<PathObject ID=\"4\" Boundary=\"0 0 10 10\">{fill}</PathObject>" +
                   "</Layer></Content></Page>";
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<Document><CommonData><MaxUnitID>10</MaxUnitID></CommonData><Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(page),
        };
        if (withSignature)
            map["Doc_0/Signatures.xml"] = Encoding.UTF8.GetBytes("<Signatures><Signature><References/></Signature></Signatures>");
        return ZipMapIO.WriteZipToBytes(map);
    }

    private static Dictionary<string, byte[]> Read(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
        {
            using var s = e.Open();
            using var buf = new MemoryStream();
            s.CopyTo(buf);
            result[e.FullName] = buf.ToArray();
        }
        return result;
    }

    [Fact]
    public void Lossless_ExtractsRepeatedLargePaintIntoDrawParam()
    {
        var bytes = OfdEditSession.Open(Build(false)).Save(new CompressionOptions { Mode = OfdCompressionMode.Lossless });
        var map = Read(bytes);
        var page = XElement.Parse(Encoding.UTF8.GetString(map["Doc_0/Pages/Page_0/Content.xml"]));
        var objects = page.Descendants().Where(e => e.Name.LocalName == "PathObject").ToList();
        Assert.Equal(2, objects.Count);
        Assert.All(objects, o =>
        {
            Assert.NotNull(o.Attribute("DrawParam"));
            Assert.DoesNotContain(o.Elements(), e => e.Name.LocalName == "FillColor");
        });
        Assert.Equal(objects[0].Attribute("DrawParam")!.Value, objects[1].Attribute("DrawParam")!.Value);
        Assert.True(map.TryGetValue("Doc_0/DocumentRes.xml", out var resBytes));
        var res = XElement.Parse(Encoding.UTF8.GetString(resBytes));
        var dp = Assert.Single(res.Descendants(), e => e.Name.LocalName == "DrawParam");
        Assert.Equal(objects[0].Attribute("DrawParam")!.Value, dp.Attribute("ID")!.Value);
        Assert.Single(dp.Elements(), e => e.Name.LocalName == "FillColor");
    }

    [Fact]
    public void Unchanged_LeavesPaintUntouched()
    {
        var bytes = OfdEditSession.Open(Build(false)).Save();
        var page = XElement.Parse(Encoding.UTF8.GetString(Read(bytes)["Doc_0/Pages/Page_0/Content.xml"]));
        Assert.DoesNotContain(page.Descendants().Attributes(), a => a.Name.LocalName == "DrawParam");
        Assert.Equal(2, page.Descendants().Count(e => e.Name.LocalName == "FillColor"));
    }

    [Fact]
    public void SignaturePresent_SkipsExtraction()
    {
        var bytes = OfdEditSession.Open(Build(true)).Save(new CompressionOptions { Mode = OfdCompressionMode.Lossless });
        var page = XElement.Parse(Encoding.UTF8.GetString(Read(bytes)["Doc_0/Pages/Page_0/Content.xml"]));
        Assert.DoesNotContain(page.Descendants().Attributes(), a => a.Name.LocalName == "DrawParam");
    }
}
