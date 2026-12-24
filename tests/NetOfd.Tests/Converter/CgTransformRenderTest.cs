using NetOfd.Core.Rendering;
using NetOfd.Converter;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Core.PageDescription.Text;
using NetOfd.Pkg.Container;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// CGTransform 显式字形映射端到端：CT_Text 上的 CGTransform 必须改变实际渲染出的字形，
/// 而不是被忽略（模型有、渲染零消费的回归测试）。
/// </summary>
public class CgTransformRenderTest
{
    private static (SKBitmap Bmp, ushort[] Ids, ushort[] Expected) Render(string content, ushort[] gids)
    {
        var page = new PageObject();
        var layer = page.ObtainContent().ObtainBodyLayer();
        var text = new CTText
        {
            Boundary = new STBox(0, 0, 120, 30),
            Size = 14,
        };
        text.AddTextCode(new TextCode { X = 10, Y = 22, Text = content });
        // 一条变换覆盖整段（CodeCount = 字符数，Glyphs = 显式 GID 序列）
        var cg = CT_CGTransform.Create(0, new STArray(gids.Select(g => (double)g).ToArray()), content.Length);
        text.AddCGTransform(cg);
        layer.AddTextObject(text);

        using var docDir = new DocDir("Doc_0", null);
        var resMgt = new ResourceManage(docDir, new Document());
        var opts = new ConverterOptions { PPM = 8, Background = new RasterColor(255, 255, 255, 255) };
        var bmp = OfdPageRenderer.Render(page, resMgt, 120, 30, opts)!;

        using var font = new SKFont(OfdFontCache.GetTypeface((CT_Font?)null), 14f);
        var expected = new ushort[content.Length];
        font.GetGlyphs(content, expected);
        return (bmp, gids, expected);
    }

    /// <summary>统计位图中非白像素数量（Drawing 有字形才有墨迹）。</summary>
    private static int InkCount(SKBitmap bmp)
    {
        int n = 0;
        using var pix = bmp.PeekPixels();
        for (int y = 0; y < pix.Height; y += 2)
            for (int x = 0; x < pix.Width; x += 2)
            {
                var c = pix.GetPixelColor(x, y);
                if (c.Red < 240 || c.Green < 240 || c.Blue < 240) n++;
            }
        return n;
    }

    [Fact]
    public void CGTransform_ExplicitGids_AreUsedInsteadOfUnicodeCmap()
    {
        // 用 3 个 ASCII 字符，显式 GID 指向 Latin 段落中完全不同的字形（0 通常为 .notdef）。
        // 若渲染器忽略 CGTransform，字形仍是 Unicode cmap 的 a/b/c，墨迹分布/数量会不同。
        var normal = Render("abc", new ushort[] { 0, 0, 0 }); // 全 .notdef（若生效应为空白/方框）
        var explicitRender = Render("abc", new ushort[] { 36, 37, 38 }); // Arial/SimSun 中 A/B/C 常见 GID 段
        Assert.True(explicitRender.Ids[0] != normal.Ids[0] || explicitRender.Ids[1] != normal.Ids[1]);
        Assert.True(normal.Expected.Length == 3);

        // 关键断言：显式 GID 与 Unicode GID 不同时，产物必须不同（字节级）。
        using var normalStream = new MemoryStream();
        using var explicitStream = new MemoryStream();
        normal.Bmp.Encode(normalStream, SKEncodedImageFormat.Png, 100);
        explicitRender.Bmp.Encode(explicitStream, SKEncodedImageFormat.Png, 100);
        Assert.NotEqual(normalStream.ToArray(), explicitStream.ToArray());
        normal.Bmp.Dispose();
        explicitRender.Bmp.Dispose();
    }

    [Fact]
    public void CGTransform_InvalidMapping_FallsBackToUnicode_WithoutThrow()
    {
        // GID 数大于字体字形数 → 校验失败 → 回退 Unicode 路径，渲染仍应成功且非空。
        var bad = Render("abc", new ushort[] { ushort.MaxValue, ushort.MaxValue, ushort.MaxValue });
        Assert.True(InkCount(bad.Bmp) > 0);
        bad.Bmp.Dispose();
    }

    [Fact]
    public void CGTransform_CrossTextCodeMapping_IsRejected_AndRendersNormally()
    {
        var page = new PageObject();
        var layer = page.ObtainContent().ObtainBodyLayer();
        var text = new CTText { Boundary = new STBox(0, 0, 120, 30), Size = 14 };
        text.AddTextCode(new TextCode { X = 10, Y = 22, Text = "ab" });
        text.AddTextCode(new TextCode { X = 50, Y = 22, Text = "cd" });
        // 跨越两个 TextCode 的映射（start=1,count=3,ends=[2,4]）→ Go validateTextGlyphs 拒绝
        text.AddCGTransform(CT_CGTransform.Create(1, new STArray(new double[] { 1, 2, 3 }), 3));
        layer.AddTextObject(text);
        using var docDir = new DocDir("Doc_0", null);
        var resMgt = new ResourceManage(docDir, new Document());
        using var bmp = OfdPageRenderer.Render(page, resMgt, 120, 30,
            new ConverterOptions { PPM = 8, Background = new RasterColor(255, 255, 255, 255) });
        Assert.NotNull(bmp);
        Assert.True(InkCount(bmp!) > 0);
    }
}
