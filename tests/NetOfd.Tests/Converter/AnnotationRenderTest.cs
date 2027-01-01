using NetOfd.Converter;
using NetOfd.Core.Annotation.PageAnnot;
using NetOfd.Core.Rendering;
using NetOfd.Layout;
using NetOfd.Layout.Edit;
using NetOfd.Layout.Element.Canvas;
using NetOfd.Converter.ManagedSkia;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 注释层 / 复合对象渲染测试（2026-10-23 补齐）：
/// 对齐 Java ofdrw-converter AWTMaker.writePage 的「绘制注解对象」与 writeComposite。
/// 覆盖：①Annot.Appearance 外观渲染（电子印章/批注路径）；②Content 层 CompositeObject
/// 经 CompositeGraphicUnit 资源解引用渲染（此前 CTLayer.Wrap 丢弃该图元，为真实缺口）。
/// </summary>
public class AnnotationRenderTest
{
    private static string OutDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_annot_render_tests");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>构建单页文档并返回字节（页 1 含一行正文）。</summary>
    private static byte[] BuildSampleOfdBytes(string name)
    {
        var path = Path.Combine(OutDir(), name);
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            doc.Add(new NetOfd.Layout.Element.Paragraph()
                .AddText("注释渲染测试样本").SetFontSize(5d));
        }
        return File.ReadAllBytes(path);
    }

    /// <summary>文字 + 矩形绘制器（与 Java 侧批注一致：蓝字 + 红框）。</summary>
    private class TextDrawer : IDrawer
    {
        public string Text { get; set; } = "批注内容";
        public bool DrawRect { get; set; }

        public void Draw(DrawContext ctx)
        {
            if (DrawRect)
            {
                ctx.StrokeStyle = "#FF0000";
                ctx.LineWidth = 0.353;
                ctx.StrokeRect(1, 1, 38, 18);
            }
            ctx.FillStyle = "#0000CC";
            ctx.Font = "4mm SimSun";
            ctx.FillText(Text, 3, 10);
        }
    }

    /// <summary>
    /// 注释外观应被渲染：在注释 Boundary 区域内检测到批注文字的蓝色像素。
    /// 修复前渲染器完全跳过注释层，该区域为纯白。
    /// </summary>
    [Fact]
    public void Render_AnnotationAppearance_ShouldPaintBlueTextInZone()
    {
        var ofd = BuildSampleOfdBytes("AnnRender_Basic.ofd");
        var annotated = OfdAnnotator.AddAnnotation(ofd, 1,
            new Annotation(10, 60, 40, 20, AnnotType.Path, new TextDrawer { Text = "批注渲染", DrawRect = true })
                .SetCreator("张医生"));

        var path = Path.Combine(OutDir(), "AnnRender_Basic_annotated.ofd");
        File.WriteAllBytes(path, annotated);

        using var maker = new OfdImageMaker(path);
        using var bmp = maker.MakePage(0, new ConverterOptions { PPM = 10 });
        Assert.NotNull(bmp);

        // 注释 Boundary(10,60,40,20)mm @PPM=10 → 像素 (100,600)-(500,800)
        int blue = 0;
        for (int y = 600; y < 800; y++)
        {
            for (int x = 100; x < 500; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Blue > 150 && c.Red < 100 && c.Green < 100) blue++;
            }
        }
        Assert.True(blue > 20, $"注释区域应渲染出批注文字（蓝色像素），实际 {blue}");
    }

    /// <summary>
    /// 对照：未加注释的同一样本，同一区域应为纯白（证明蓝像素确实来自注释层）。
    /// </summary>
    [Fact]
    public void Render_PlainSample_AnnotationZoneIsBlank()
    {
        var ofd = BuildSampleOfdBytes("AnnRender_Plain.ofd");
        var path = Path.Combine(OutDir(), "AnnRender_Plain.ofd");
        File.WriteAllBytes(path, ofd);

        using var maker = new OfdImageMaker(path);
        using var bmp = maker.MakePage(0, new ConverterOptions { PPM = 10 });
        Assert.NotNull(bmp);

        int blue = 0;
        for (int y = 600; y < 800; y++)
        {
            for (int x = 100; x < 500; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Blue > 150 && c.Red < 100 && c.Green < 100) blue++;
            }
        }
        Assert.Equal(0, blue);
    }

    /// <summary>
    /// Content 层 CompositeObject 应经 CompositeGraphicUnit 资源解引用渲染：
    /// 手工构造最小 OFD（图层内 CompositeObject → 矢量图资源 → 红色 ImageObject），
    /// 断言 Boundary 区域出现红色像素。修复前 CTLayer.Wrap 丢弃该图元（区域纯白）。
    /// </summary>
    [Fact]
    public void Render_CompositeObject_ShouldDrawVectorGContent()
    {
        var path = Path.Combine(OutDir(), "CompositeRender.ofd");
        BuildMinimalCompositeOfd(path);

        using var maker = new OfdImageMaker(path);
        using var bmp = maker.MakePage(0, new ConverterOptions { PPM = 10 });
        Assert.NotNull(bmp);

        // CompositeObject Boundary(10,10,40,30)mm @PPM=10 → 像素 (100,100)-(500,400)
        int red = 0;
        for (int y = 110; y < 390; y++)
        {
            for (int x = 110; x < 490; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red > 150 && c.Green < 120 && c.Blue < 120) red++;
            }
        }
        Assert.True(red > 100, $"复合对象区域应渲染出红色图像，实际 {red}");
    }

    /// <summary>
    /// P0-1 回归：复合对象自身带 Alpha 时，内部图元应继承该透明度。
    /// 修复前 RenderBlockChildren 硬编码 alpha=1.0，内部图元被画成不透明纯红；
    /// 修复后 alpha 穿透到内部图元，红色被稀释（Red 显著下降）。
    /// </summary>
    [Fact]
    public void Render_CompositeObject_WithAlpha_ShouldInheritAlphaToChildren()
    {
        // 对照：不透明复合对象（内部为纯红）
        var opaquePath = Path.Combine(OutDir(), "CompositeAlpha_Opaque.ofd");
        BuildMinimalCompositeOfd(opaquePath, compositeAlpha: null);
        // 半透明复合对象：Alpha=64/255 ≈ 0.25
        var alphaPath = Path.Combine(OutDir(), "CompositeAlpha_025.ofd");
        BuildMinimalCompositeOfd(alphaPath, compositeAlpha: 64);

        using var opaqueMaker = new OfdImageMaker(opaquePath);
        using var opaqueBmp = opaqueMaker.MakePage(0, new ConverterOptions { PPM = 10 });
        using var alphaMaker = new OfdImageMaker(alphaPath);
        using var alphaBmp = alphaMaker.MakePage(0, new ConverterOptions { PPM = 10 });
        Assert.NotNull(opaqueBmp);
        Assert.NotNull(alphaBmp);

        // 取复合对象区域中心点（Boundary 10,10,40,30mm @PPM=10 → 像素 100..500,100..400）
        var opaque = opaqueBmp.GetPixel(300, 250);
        var semi = alphaBmp.GetPixel(300, 250);

        // 不透明对照区域应为纯红
        Assert.True(opaque.Red > 200 && opaque.Green < 60 && opaque.Blue < 60,
            $"对照应为不透明纯红，实际 {opaque}");
        // 白底上 25% 红 ≈ (255,191,191)：红通道不变，绿/蓝通道显著上升。
        // 证明内部图元继承了复合对象 alpha（修复前硬编码 1.0 → 纯红，G/B≈0）。
        Assert.True(semi.Green > opaque.Green + 60 && semi.Blue > opaque.Blue + 60,
            $"内部图元应继承复合对象 alpha 而变淡，实际不透明={opaque} 半透明={semi}");
    }

    /// <summary>
    /// P0-1 SVG 路径回归：带 Alpha 的图元必须在 SVG 输出中体现为 fill-opacity / stroke-opacity，
    /// 否则半透明遮罩会变成不透明纯色块（intro 第 17 页 CompositeObject Alpha=102 整页变黑）。
    /// </summary>
    [Fact]
    public void ManagedSvgWriter_SemiTransparentPaint_ShouldEmitOpacity()
    {
        static RasterPage Page(byte alpha)
        {
            // SkCanvas.DrawPath 会把 FillAndStroke 拆成 fill-only + stroke-only 两条命令，
            // 后端约定 Stroke != null 即纯描边（SVG 必须 fill="none"）；此处按同一语义构造。
            var segs = new[]
            {
                new RasterSegment(RasterVerb.Move, new RasterPoint(1, 1)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(9, 1)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(9, 9)),
                new RasterSegment(RasterVerb.Close, default),
            };
            return new RasterPage
            {
                Width = 10, Height = 10, Dpi = 25.4,
                Commands = new[]
                {
                    new RasterCommand
                    {
                        Path = segs,
                        Paint = new RasterPaint(new RasterColor(255, 0, 0, alpha)),
                    },
                    new RasterCommand
                    {
                        Path = segs,
                        Paint = new RasterPaint(new RasterColor(0, 0, 255, alpha)),
                        Stroke = new StrokeOptions(1, new RasterPaint(new RasterColor(0, 0, 255, alpha))),
                    },
                }
            };
        }

        var opaque = ManagedSvgWriter.Write(Page(255));
        var semi = ManagedSvgWriter.Write(Page(102));
        Assert.DoesNotContain("opacity", opaque);
        Assert.Contains("fill=\"#ff0000\" fill-opacity=\"0.4\"", semi);
        Assert.Contains("stroke=\"#0000ff\"", semi);
        Assert.Contains("stroke-opacity=\"0.4\"", semi);
    }

    /// <summary>构造含 CompositeObject 的最小 OFD：图层引用矢量图资源（红色 100x100 图）。</summary>
    private static void BuildMinimalCompositeOfd(string path, int? compositeAlpha = null)
    {
        // 红色 100x100 PNG
        byte[] pngBytes;
        using (var bmp = new SKBitmap(100, 100))
        {
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(SKColors.Red);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            pngBytes = data.ToArray();
        }

        const string ofdXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        const string documentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document>" +
            "<CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 210 297</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes>" +
            "</CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages>" +
            "</Document>";
        const string publicResXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        // 矢量图资源 20：内含红色 ImageObject（引用多媒体 10）
        const string documentResXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Res>" +
            "<MultiMedias><MultiMedia ID=\"10\" Type=\"Image\"><MediaFile>Res/img.png</MediaFile></MultiMedia></MultiMedias>" +
            "<CompositeGraphicUnits>" +
            "<CompositeGraphicUnit ID=\"20\" Width=\"40\" Height=\"30\">" +
            "<Content ID=\"21\">" +
            "<ImageObject ID=\"22\" Boundary=\"0 0 40 30\" ResourceID=\"10\"/>" +
            "</Content>" +
            "</CompositeGraphicUnit>" +
            "</CompositeGraphicUnits>" +
            "</Res>";
        // 图层内 CompositeObject 引用矢量图资源 20
        // P0-1：可选 Alpha 属性，用于验证复合对象透明度向内部图元继承
        string alphaAttr = compositeAlpha is null ? "" : $" Alpha=\"{compositeAlpha.Value}\"";
        string contentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page>" +
            "<Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" +
            $"<CompositeObject ID=\"30\" Boundary=\"10 10 40 30\" ResourceID=\"20\"{alphaAttr}/>" +
            "</Layer></Content>" +
            "</Page>";

        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        void Add(string entry, byte[] bytes)
        {
            using var s = zip.CreateEntry(entry).Open();
            s.Write(bytes, 0, bytes.Length);
        }
        Add("OFD.xml", Encoding.UTF8.GetBytes(ofdXml));
        Add("Doc_0/Document.xml", Encoding.UTF8.GetBytes(documentXml));
        Add("Doc_0/PublicRes.xml", Encoding.UTF8.GetBytes(publicResXml));
        Add("Doc_0/DocumentRes.xml", Encoding.UTF8.GetBytes(documentResXml));
        Add("Doc_0/Pages/Page_0/Content.xml", Encoding.UTF8.GetBytes(contentXml));
        Add("Doc_0/Res/img.png", pngBytes);
    }
}

/// <summary>
/// 注释外观组透明度：同一 Appearance 内多个共享 Alpha 的图元应先在不透明层绘制，
/// 再按组 Alpha 一次性合成（对齐参考 PDF 的 Form XObject + /ca 语义），
/// 避免斜向水印交叠处 alpha 重复相乘而整体偏深（ano.ofd 实测 0.3418→0.8109 F1）。
/// </summary>
public class AnnotationGroupAlphaTest
{
    [Fact]
    public void OverlappingAlphaUnits_ShouldCompositeOnceAsGroup()
    {
        string path = Path.Combine(Path.GetTempPath(), "netofd_annot_group_alpha.ofd");
        const string ofdXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        const string documentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<ofd:Document xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
            "<ofd:CommonData><ofd:MaxUnitID>100</ofd:MaxUnitID><ofd:PageArea><ofd:PhysicalBox>0 0 210 297</ofd:PhysicalBox></ofd:PageArea>" +
            "<ofd:PublicRes>PublicRes.xml</ofd:PublicRes>" +
            "<ofd:DocumentRes>DocumentRes.xml</ofd:DocumentRes>" +
            "</ofd:CommonData><ofd:Pages><ofd:Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></ofd:Pages>" +
            "<ofd:Annotations>Annotations.xml</ofd:Annotations></ofd:Document>";
        const string resXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        const string contentXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\"/></Content></Page>";
        const string annotationsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<ofd:Annotations xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
            "<ofd:Page PageID=\"1\"><ofd:FileLoc>/Doc_0/Pages/Page_0/Annotation.xml</ofd:FileLoc></ofd:Page>" +
            "</ofd:Annotations>";
        const string annotXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<ofd:PageAnnot xmlns:ofd=\"http://www.ofdspec.org/2016\">" +
            "<ofd:Annot Type=\"Stamp\" ID=\"10\"><ofd:Appearance Boundary=\"0 0 210 297\">" +
            "<ofd:PathObject ID=\"11\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\" Alpha=\"51\">" +
            "<ofd:FillColor Value=\"170 160 165\"/>" +
            "<ofd:AbbreviatedData>M 40 40 L 120 40 L 120 120 L 40 120 C</ofd:AbbreviatedData></ofd:PathObject>" +
            "<ofd:PathObject ID=\"12\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\" Alpha=\"51\">" +
            "<ofd:FillColor Value=\"170 160 165\"/>" +
            "<ofd:AbbreviatedData>M 40 40 L 120 40 L 120 120 L 40 120 C</ofd:AbbreviatedData></ofd:PathObject>" +
            "</ofd:Appearance></ofd:Annot></ofd:PageAnnot>";

        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string entry, string xml)
            {
                using var s = zip.CreateEntry(entry).Open();
                var b = Encoding.UTF8.GetBytes(xml);
                s.Write(b, 0, b.Length);
            }
            Add("OFD.xml", ofdXml);
            Add("Doc_0/Document.xml", documentXml);
            Add("Doc_0/PublicRes.xml", resXml);
            Add("Doc_0/DocumentRes.xml", resXml);
            Add("Doc_0/Annotations.xml", annotationsXml);
            Add("Doc_0/Pages/Page_0/Content.xml", contentXml);
            Add("Doc_0/Pages/Page_0/Annotation.xml", annotXml);
        }

        using var maker = new OfdImageMaker(path);
        using var bmp = maker.MakePage(0, new ConverterOptions { PPM = 96.0 / 25.4 });
        Assert.NotNull(bmp);
        // 取非白像素的主灰度（两个Alpha=51图元重叠区域的填充色）：
        // 组透明度：170*0.2 + 255*0.8 ≈ 238；若逐图元叠乘则 α=0.36 → ≈224
        int best = -1, bestCount = 0;
        var hist = new int[256];
        for (int y = 0; y < bmp!.Height; y++)
            for (int x = 0; x < bmp.Width; x++)
            {
                var c = bmp.GetPixel(x, y);
                if (c.Red < 250 && c.Red > 100) hist[c.Red]++;
            }
        for (int v = 0; v < 256; v++) if (hist[v] > bestCount) { bestCount = hist[v]; best = v; }
        Assert.True(bestCount > 100, $"未渲染出水印填充像素（best={best}, count={bestCount}）");
        Assert.InRange(best, 232, 244);
    }
}
