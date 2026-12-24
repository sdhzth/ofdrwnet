using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Reader;

/// <summary>
/// P1-R1 回归：跨 TextCode 拼接必须具备几何相邻性。
/// 同行紧邻的两段（「中华」+「人民」）应能命中「华人民」；
/// 同页但距离很远的两段不应被误拼成假命中。
/// </summary>
public class KeywordGeometryAdjacencyTest
{
    [Fact]
    public void AdjacentRuns_ShouldMerge()
    {
        using var reader = BuildReader(y2: 0, x2: 12);
        var list = KeywordExtractor.GetKeywordPositionList(reader, "华人民");
        Assert.Single(list);
        Assert.Equal("华人民", list[0].Keyword);
    }

    [Fact]
    public void FarApartRuns_ShouldNotMerge()
    {
        // 第二个 TextCode 在另一行（Y=80，相距 70mm ≫ 字高）→ 不应拼接
        using var reader = BuildReader(y2: 70, x2: 12);
        var list = KeywordExtractor.GetKeywordPositionList(reader, "华人民");
        Assert.Empty(list);
    }

    private static OFDReader BuildReader(double y2, double x2)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_keyword_geometry_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "kw_" + Guid.NewGuid().ToString("N") + ".ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 200 200</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 200 200</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<TextObject ID=\"3\" Boundary=\"10 10 100 20\">" +
                "<TextCode X=\"0\" Y=\"0\" DeltaX=\"5 5\">中华</TextCode>" +
                "<TextCode X=\"" + x2.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "\" Y=\"" + y2.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                "\" DeltaX=\"5 5\">人民</TextCode>" +
                "</TextObject></Layer></Content></Page>"),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return new OFDReader(path);
    }
}
