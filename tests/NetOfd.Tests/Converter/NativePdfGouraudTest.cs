using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P1-P8 回归：OFD GouraudShd 必须在原生 PDF 中写出为 ShadingType 4（自由三角形网格）。
/// 修复前 OwnPdfShading 只处理轴向/径向，Gouraud 整个丢失。
/// </summary>
[Collection("PdfSerial")]
public class NativePdfGouraudTest
{
    [Fact]
    public void NativePdf_WithGouraudShd_ShouldEmitShadingType4()
    {
        byte[] pdf = ExportWithGouraud();
        var text = Encoding.ASCII.GetString(pdf);
        Assert.Contains("/ShadingType 4", text);
        Assert.Contains("/BitsPerCoordinate 16", text);
        Assert.Contains("/BitsPerComponent 8", text);
        Assert.Contains("/BitsPerFlag 8", text);
        Assert.Contains("/PatternType 2", text);
    }

    private static byte[] ExportWithGouraud()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_gouraud_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "gouraud_" + Guid.NewGuid().ToString("N") + ".ofd");
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>"),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Document><CommonData MaxUnitID=\"100\"><PageArea>0 0 100 100</PageArea>" +
                "<PublicRes>Doc_0/PublicRes.xml</PublicRes><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
                "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>"),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Res><DrawParams><DrawParam ID=\"10\">" +
                "<FillColor><GouraudShd>" +
                "<Point X=\"10\" Y=\"10\" EdgeFlag=\"0\"><Color Value=\"1 0 0\"/></Point>" +
                "<Point X=\"50\" Y=\"10\" EdgeFlag=\"0\"><Color Value=\"0 1 0\"/></Point>" +
                "<Point X=\"10\" Y=\"50\" EdgeFlag=\"0\"><Color Value=\"0 0 1\"/></Point>" +
                "</GouraudShd></FillColor>" +
                "</DrawParam></DrawParams></Res>"),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>"),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                "<Page><Area><PhysicalBox>0 0 100 100</PhysicalBox></Area><Content><Layer ID=\"2\">" +
                "<PathObject ID=\"3\" Boundary=\"10 10 50 50\" DrawParam=\"10\" Fill=\"true\" Stroke=\"false\">" +
                "<AbbreviatedData>M 10 10 L 50 10 L 10 50 C</AbbreviatedData></PathObject>" +
                "</Layer></Content></Page>"),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        using var ms = new MemoryStream();
        using var exporter = new NativePdfExporter(path);
        exporter.Export(ms);
        return ms.ToArray();
    }
}
