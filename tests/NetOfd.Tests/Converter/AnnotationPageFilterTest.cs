using NetOfd.Converter;
using NetOfd.Converter.ManagedSkia;
using System.IO;
using System.IO.Compression;
using System.Text;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 注释按页过滤回归（2027-01-01）：OFDReader.GetAnnotationEntities 返回全文档所有页的注释实体，
/// 渲染器必须只取当前页 PageID 匹配的那一项——否则每页会把其他页的水印/签章也画上
/// （ano.ofd 第 1 页曾因此叠画第 0/2 页两组水印、水印灰度 236→222，ano PNG F1 0.81→0.34）。
/// </summary>
public class AnnotationPageFilterTest
{
    private const string OfdXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";

    private const string DocumentXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:CommonData><ofd:MaxUnitID>100</ofd:MaxUnitID><ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea>" +
        "<ofd:PublicRes>PublicRes.xml</ofd:PublicRes>" +
        "<ofd:DocumentRes>DocumentRes.xml</ofd:DocumentRes>" +
        "</ofd:CommonData><ofd:Pages>" +
        "<ofd:Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/>" +
        "<ofd:Page ID=\"2\" BaseLoc=\"Pages/Page_1/Content.xml\"/>" +
        "</ofd:Pages>" +
        "<ofd:Annotations>Annotations.xml</ofd:Annotations></ofd:Document>";

    private const string PageContentXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
        "<Content><Layer ID=\"2\"/></Content></Page>";

    private const string AnnotationsXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:Annotations xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:Page PageID=\"1\"><ofd:FileLoc>/Doc_0/Pages/Page_0/Annotation.xml</ofd:FileLoc></ofd:Page>" +
        "</ofd:Annotations>";

    private const string AnnotXml =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<ofd:PageAnnot xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
        "<ofd:Annot Type=\"Stamp\" ID=\"10\"><ofd:Appearance Boundary=\"0 0 210 297\">" +
        "<ofd:PathObject ID=\"11\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\" Alpha=\"51\">" +
        "<ofd:FillColor Value=\"170 160 165\"/>" +
        "<ofd:AbbreviatedData>M 40 40 L 120 40 L 120 120 L 40 120 C</ofd:AbbreviatedData></ofd:PathObject>" +
        "</ofd:Appearance></ofd:Annot></ofd:PageAnnot>";

    [Fact]
    public void Annotations_ShouldRenderOnlyOnTheirOwnPage()
    {
        string path = Path.Combine(Path.GetTempPath(), "netofd_annot_page_filter.ofd");
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string entry, string xml)
            {
                using var s = zip.CreateEntry(entry).Open();
                var b = Encoding.UTF8.GetBytes(xml);
                s.Write(b, 0, b.Length);
            }
            Add("OFD.xml", OfdXml);
            Add("Doc_0/Document.xml", DocumentXml);
            Add("Doc_0/PublicRes.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>");
            Add("Doc_0/DocumentRes.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>");
            Add("Doc_0/Annotations.xml", AnnotationsXml);
            Add("Doc_0/Pages/Page_0/Content.xml", PageContentXml);
            Add("Doc_0/Pages/Page_1/Content.xml", PageContentXml);
            Add("Doc_0/Pages/Page_0/Annotation.xml", AnnotXml);
        }

        using var maker = new OfdImageMaker(path);

        int CountWatermark(int pageIndex)
        {
            using var bmp = maker.MakePage(pageIndex, new ConverterOptions { PPM = 96.0 / 25.4 });
            Assert.NotNull(bmp);
            int n = 0;
            for (int y = 0; y < bmp!.Height; y++)
                for (int x = 0; x < bmp.Width; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    if (c.Red < 250 && c.Red > 220) n++;
                }
            return n;
        }

        // 注释挂 Page_0：第 0 页应见水印（Alpha=51 合成后灰度 ≈236-240）
        Assert.True(CountWatermark(0) > 100, "第 0 页未渲染出注释水印");
        // 第 1 页无注释：绝不能把第 0 页的水印画上来
        Assert.Equal(0, CountWatermark(1));
    }
}
