using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Tool;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Tool;

/// <summary>K3：未用资源裁剪（安全子集）。</summary>
public class OfdResourcePrunerTest
{
    private static byte[] Png()
    {
        using var bmp = new SKBitmap(2, 2);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Red);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] Build(bool withSignature)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<OFD><DocBody><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<Document><Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<Res><MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/main.png</MediaFile></MultiMedia></Res>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<Page><ImageObject ID=\"2\" Boundary=\"0 0 10 10\" ResourceID=\"10\"/></Page>"),
            ["Doc_0/Res/main.png"] = Png(),
            ["Doc_0/Res/orphan.png"] = Png(),
        };
        if (withSignature)
            map["Doc_0/Signatures.xml"] = Encoding.UTF8.GetBytes("<Signatures><Signature><References><Reference FileRef=\"Res/main.png\" CheckValue=\"x\"/></References></Signature></Signatures>");
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return ms.ToArray();
    }

    private static HashSet<string> Names(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        return new HashSet<string>(zip.Entries.Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prune_RemovesOrphanOnly()
    {
        var bytes = OfdResourcePruner.Prune(Build(false));
        var names = Names(bytes);
        Assert.Contains("Doc_0/Res/main.png", names);
        Assert.DoesNotContain("Doc_0/Res/orphan.png", names);
    }

    [Fact]
    public void Prune_SignaturePresent_ReturnsUntouched()
    {
        var src = Build(true);
        var result = OfdResourcePruner.Prune(src);
        Assert.Same(src, result); // 签名存在时不应重写包
    }
}
