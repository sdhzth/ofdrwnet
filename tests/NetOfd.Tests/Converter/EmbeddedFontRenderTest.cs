using System.IO.Compression;
using System.Reflection;
using System.Text;
using NetOfd.Converter;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P0-A 回归：OFD 包内嵌字体（CT_Font.FontFile）必须进入位图渲染字体链。
/// 对齐 Go Reader.MatchFontFiles / Java AWTMaker 对 FontFile 的消费。
/// </summary>
public class EmbeddedFontRenderTest
{
    private static byte[] BuiltinFontBytes()
    {
        var asm = typeof(NetOfd.Font.EmbeddedFonts).Assembly;
        using var res = asm.GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf");
        Assert.NotNull(res);
        using var ms = new MemoryStream();
        res!.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void GetTypeface_WithFontBytes_UsesEmbeddedFontNotSystemFont()
    {
        var bytes = BuiltinFontBytes();
        var font = new CT_Font { FontName = "__netofd_embedded_font_test__", FamilyName = "__netofd_embedded_font_test__" };

        // 不传字节：系统无此字体 → 回退内置思源/默认字体
        var without = OfdFontCache.GetTypeface(font, false, false);
        // 传字节：必须来自内嵌字节（思源黑体 OTF），FamilyName 与系统回退路径不同
        var with = OfdFontCache.GetTypeface(font, false, false, bytes);

        Assert.NotNull(with);
        Assert.NotEqual(without.FamilyName, with.FamilyName);
        Assert.Contains("Noto", with.FamilyName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GetTypeface_DifferentFontBytes_ProduceDifferentTypefaces()
    {
        var sans = BuiltinFontBytes();
        var serifAsm = typeof(NetOfd.Font.EmbeddedFonts).Assembly;
        using var res = serifAsm.GetManifestResourceStream("NetOfd.Font.Resources.fonts.NotoSerifCJKsc-Regular.otf");
        Assert.NotNull(res);
        using var ms = new MemoryStream();
        res!.CopyTo(ms);
        var serif = ms.ToArray();

        Assert.NotEqual(sans, serif);
        var font = new CT_Font { FontName = "__netofd_font_a__", FamilyName = "__netofd_font_a__" };
        var tfSans = OfdFontCache.GetTypeface(font, false, false, sans);
        // 用不同 CT_Font 名避免 resolvedCache key 相同；字节 hash 不同必然走不同 SKData
        var font2 = new CT_Font { FontName = "__netofd_font_b__", FamilyName = "__netofd_font_b__" };
        var tfSerif = OfdFontCache.GetTypeface(font2, false, false, serif);
        Assert.NotEqual(tfSans.FamilyName, tfSerif.FamilyName);
    }

    [Fact]
    public void GetTypeface_InvalidFontBytes_FallsBackToSystemFont()
    {
        var font = new CT_Font { FontName = "__netofd_bad_font__", FamilyName = "__netofd_bad_font__" };
        var tf = OfdFontCache.GetTypeface(font, false, false, new byte[] { 1, 2, 3, 4 } as byte[]);
        Assert.NotNull(tf); // 不抛异常，回退到系统字体链
    }

    [Fact]
    public void ResourceManage_GetFontFileBytes_ReadsEmbeddedFontFromPackage()
    {
        var bytes = BuiltinFontBytes();
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes("""
                <ofd:OFD xmlns:ofd="http://www.ofdspec.org/2016"><ofd:DocBody>
                <ofd:DocInfo><ofd:DocID>embedded-font-test</ofd:DocID></ofd:DocInfo>
                <ofd:DocRoot>Doc_0/Document.xml</ofd:DocRoot></ofd:DocBody></ofd:OFD>
                """),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes("""
                <ofd:Document xmlns:ofd="http://www.ofdspec.org/2016"><ofd:CommonData>
                <ofd:PageArea><ofd:PhysicalBox>0 0 200 200</ofd:PhysicalBox></ofd:PageArea>
                <ofd:PublicRes>PublicRes.xml</ofd:PublicRes><ofd:MaxUnitID>5</ofd:MaxUnitID>
                </ofd:CommonData><ofd:Pages><ofd:Page ID="1" BaseLoc="Pages/Page_0/Content.xml"/></ofd:Pages></ofd:Document>
                """),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes("""
                <ofd:Res xmlns:ofd="http://www.ofdspec.org/2016" BaseLoc="Res">
                <ofd:Fonts><ofd:Font ID="1" FontName="TestFont" FamilyName="TestFont">
                <ofd:FontFile>TestFont.otf</ofd:FontFile></ofd:Font></ofd:Fonts></ofd:Res>
                """),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes("""
                <ofd:Page xmlns:ofd="http://www.ofdspec.org/2016"><ofd:Content>
                <ofd:Layer Type="Body"><ofd:TextObject Boundary="0 0 200 200" Font="1" Size="12">
                <ofd:TextCode X="10" Y="100">A</ofd:TextCode></ofd:TextObject></ofd:Layer>
                </ofd:Content></ofd:Page>
                """),
            ["Doc_0/Res/TestFont.otf"] = bytes,
        };
        var path = Path.Combine(Path.GetTempPath(), "netofd_embedded_font.ofd");
        using (var ms = new MemoryStream())
        {
            using (var za = new ZipArchive(ms, ZipArchiveMode.Create, true))
                foreach (var kv in map)
                {
                    var e = za.CreateEntry(kv.Key);
                    using var s = e.Open();
                    s.Write(kv.Value, 0, kv.Value.Length);
                }
            File.WriteAllBytes(path, ms.ToArray());
        }

        var reader = new OFDReader(path);
        var rm = reader.GetResourceManager();
        var font = rm.GetFont(1);
        Assert.NotNull(font);
        var read = rm.GetFontFileBytes(font!);
        Assert.NotNull(read);
        Assert.Equal(bytes.Length, read!.Length);
        Assert.Equal(bytes, read);
    }
}
