using NetOfd.Core.Rendering;
using NetOfd.Converter;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Pkg.Container;
using NetOfd.Reader;
using NetOfd.Converter.ManagedSkia;
using System;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P0-B 回归：Clip 的 CTM / 归一化 / TransFlag / 多 Area 布尔并集。
/// 直接构造 PageObject + CTPath 走 OfdPageRenderer.Render，按像素断言裁剪窗口位置。
/// 图元 Boundary=(0,0,100,60)，PPM=10 → 1000×600 px，坐标 1mm=10px。
/// </summary>
public class ClipTransformTest
{
    private const double Ppm = 10;

    private static SKBitmap Render(CTPath path, CT_Clips clips)
    {
        path.SetClips(clips);
        var page = new PageObject();
        page.ObtainContent().ObtainBodyLayer().AddPathObject(path);
        using var docDir = new DocDir("Doc_0", null);
        var res = new ResourceManage(docDir, new Document());
        var bmp = OfdPageRenderer.Render(page, res, 100, 60,
            new ConverterOptions { PPM = Ppm, Background = new RasterColor(255, 255, 255, 255) });
        Assert.NotNull(bmp);
        return bmp!;
    }

    /// <summary>覆盖整页 (0..100 × 0..60 mm) 的红色填充带。</summary>
    private static CTPath RedBand(double tx = 0)
    {
        var p = new CTPath
        {
            Boundary = new STBox(0, 0, 100, 60),
            Fill = true,
            Stroke = false,
            AbbreviatedData = "M 0 0 L 100 0 L 100 60 L 0 60 C ",
            FillColor = new CT_Color { Value = "255 0 0" },
        };
        if (tx != 0) p.CTM = new STArray([1, 0, 0, 1, tx, 0]);
        return p;
    }

    /// <summary>构造标准 Area/Path 裁剪区（子节点 PathObject，对象空间坐标）。</summary>
    private static CT_Clips StandardClips(string data1, string? data2 = null)
    {
        var clip = new CT_Clip();
        var a1 = new ClipArea();
        var p1 = new CTPath { Boundary = new STBox(0, 0, 40, 60), AbbreviatedData = data1 };
        a1.Element.Add(p1.Element);
        clip.AddArea(a1);
        if (data2 is not null)
        {
            var a2 = new ClipArea();
            var p2 = new CTPath { Boundary = new STBox(50, 0, 40, 60), AbbreviatedData = data2 };
            a2.Element.Add(p2.Element);
            clip.AddArea(a2);
        }
        return new CT_Clips().AddClip(clip);
    }

    private static void AssertRed(SKBitmap b, int x, int y)
    {
        var c = b.GetPixel(x, y);
        Assert.True(c.Red > 150 && c.Green < 100, $"({x},{y}) 应为红色，实际 {c}");
    }

    private static void AssertWhite(SKBitmap b, int x, int y)
    {
        var c = b.GetPixel(x, y);
        Assert.True(c.Red > 240 && c.Green > 240, $"({x},{y}) 应为白色，实际 {c}");
    }

    [Fact]
    public void StandardAreaPath_ShouldApplyObjectBoundaryOrigin()
    {
        // 标准写法：Area/Path 坐标 10..30mm（对象空间），Boundary 原点 (0,0) → 窗口 x=100..300px。
        using var bmp = Render(RedBand(), StandardClips("M 10 10 L 30 10 L 30 50 L 10 50 C "));
        AssertRed(bmp, 150, 300);   // x=15mm ∈ 窗口
        AssertWhite(bmp, 50, 300);   // x=5mm  ∉
        AssertWhite(bmp, 350, 300);  // x=35mm ∉
    }

    [Fact]
    public void AreaCTM_ShouldBeApplied_BeforeBoundaryOrigin()
    {
        // Area CTM = 缩放 2×：对象空间路径 5..15mm → 10..30mm，窗口 x=100..300px。
        var clips = StandardClips("M 5 5 L 15 5 L 15 30 L 5 30 C ");
        clips.Clips[0].Areas[0].CTM = new STArray([2, 0, 0, 2, 0, 0]);
        using var bmp = Render(RedBand(), clips);
        AssertRed(bmp, 150, 300);
        AssertWhite(bmp, 50, 300);
        AssertWhite(bmp, 350, 300);
    }

    [Fact]
    public void TwoAreas_ShouldBothContributeToClip()
    {
        // 两个 Area（Area/Path 的 AbbreviatedData 相对自身 Boundary 左上角）：
        // A: Boundary=(0,0) + 局部 [10,30] → [10,30]；
        // B: Boundary=(50,0) + 局部 [0,20] → [50,70]，故并集为 [10,30] ∪ [50,70]。
        // 断言点取各 Area 内部（15mm / 55mm）与并集之外（5mm / 45mm / 75mm）。
        var clips = StandardClips("M 10 10 L 30 10 L 30 50 L 10 50 C ",
                                 "M 0 10 L 20 10 L 20 50 L 0 50 C ");
        using var bmp = Render(RedBand(), clips);
        AssertRed(bmp, 150, 300);   // 15mm ∈ A
        AssertRed(bmp, 550, 300);   // 55mm ∈ B
        AssertWhite(bmp, 450, 300);  // 45mm ∉ 并集
        AssertWhite(bmp, 50, 300);   // 5mm  ∉ 并集
        AssertWhite(bmp, 750, 300);  // 75mm ∉ 并集
    }

    [Fact]
    public void TransFlagFalse_ShouldIgnoreObjectCTM()
    {
        // 图元 CTM 平移 30mm；TransFlag=false（缺省）→ 裁剪区仍在 10..30mm 对象空间。
        // 红带被平移到 30..130mm，与裁剪窗口 10..30mm 仅在边界 x=30mm 接触 → 整页应无红色。
        using var bmp = Render(RedBand(30), StandardClips("M 10 10 L 30 10 L 30 50 L 10 50 C "));
        AssertWhite(bmp, 150, 300);   // 15mm：裁剪窗口内但红带未覆盖
        AssertWhite(bmp, 450, 300);   // 45mm：红带覆盖但裁剪窗口外
    }

    [Fact]
    public void TransFlagTrue_ShouldApplyObjectCTMToClip()
    {
        // 图元 CTM 平移 30mm；TransFlag=true → 裁剪区同步右移 → 窗口 40..60mm（px 400..600）。
        var clips = StandardClips("M 10 10 L 30 10 L 30 50 L 10 50 C ");
        clips.TransFlag = true;
        using var bmp = Render(RedBand(30), clips);
        AssertWhite(bmp, 350, 300);   // 35mm < 窗口
        AssertRed(bmp, 450, 300);   // 45mm ∈ 窗口
        AssertWhite(bmp, 650, 300);  // 65mm > 窗口
    }

    /// <summary>
    /// 图元 Boundary 顶边略超出页面（负 TopLeftY）时，Object 空间裁剪路径仍须按 Boundary
    /// 原点平移；否则被当作页绝对坐标，裁剪窗口落到页首导致目标区域被裁空。
    /// Apple 报告第 7/37/59 页图片 Boundary.Y=-0.4588 实证。
    /// </summary>
    [Fact]
    public void ClipOnNegativeBoundaryOrigin_ShouldStillTranslateClipToObjectSpace()
    {
        var p = new CTPath
        {
            Boundary = new STBox(20, -0.5, 80, 61),
            Fill = true,
            Stroke = false,
            AbbreviatedData = "M 0 0 L 80 0 L 80 61 L 0 61 C ",
            FillColor = new CT_Color { Value = "255 0 0" },
        };
        var clip = new CT_Clip();
        var area = new ClipArea();
        var cp = new CTPath
        {
            Boundary = new STBox(0, 0, 20, 60),
            AbbreviatedData = "M 0 0 L 20 0 L 20 60 L 0 60 C ",
        };
        area.Element.Add(cp.Element);
        clip.AddArea(area);
        var clips = new CT_Clips().AddClip(clip);

        using var bmp = Render(p, clips);
        AssertRed(bmp, 250, 300);    // x=25mm ∈ 窗口 20..40mm（对象空间 0..20 平移 Boundary.X=20）
        AssertWhite(bmp, 450, 300);  // x=45mm ∉ 窗口
    }

    /// <summary>
    /// Apple 报告第 42 页实证：Area/Path 的 Boundary 非零时，其 AbbreviatedData 相对
    /// 该 Boundary 左上角，必须叠加 obj.Boundary.TopLeft + clipObj.Boundary.TopLeft。
    /// 若漏掉后者，圆形裁剪错位到对象左上角，斜线虚线溢出成大片绿色斜纹。
    /// </summary>
    [Fact]
    public void NonZeroClipBoundaryOrigin_ShouldTranslateClipRelativeToObject()
    {
        var p = new CTPath
        {
            Boundary = new STBox(10, 10, 80, 40),
            Fill = true,
            Stroke = false,
            AbbreviatedData = "M 0 0 L 80 0 L 80 40 L 0 40 C ",
            FillColor = new CT_Color { Value = "255 0 0" },
        };
        var clip = new CT_Clip();
        var area = new ClipArea();
        // obj.TopLeft(10,10) + clipBox.TopLeft(30,10) + 局部 [0,10] → 页 [40,50]mm
        var cp = new CTPath
        {
            Boundary = new STBox(30, 10, 10, 10),
            AbbreviatedData = "M 0 0 L 10 0 L 10 10 L 0 10 C ",
        };
        area.Element.Add(cp.Element);
        clip.AddArea(area);
        var clips = new CT_Clips().AddClip(clip);

        using var bmp = Render(p, clips);
        AssertRed(bmp, 450, 250);    // (45,25)mm ∈ 窗口 [40,50]×[20,30]
        AssertWhite(bmp, 150, 250);  // x=15mm ∉（漏加 clipBox.TopLeft 会误落在此处）
        AssertWhite(bmp, 550, 250);  // x=55mm ∉
    }

    [Fact]
    public void NormalizedClipCtm_ShouldScaleBackByBoundarySize()
    {
        // 页面坐标路径 20..60mm 经归一化 CTM(a=1/100,e=-0.2; d=1/60,f=-10/60) → [0,0.4]×[0,0.666]，
        // 再按 Boundary 宽高(100,60) 乘回 → 0..40mm 窗口（Boundary 原点为 0，不再平移）。
        // 注意：路径点已由 CTM 平移到 0..40 区间，因此断言窗口应为 0..40mm，
        // 而输入路径 20..60 只是被变换的源坐标，不能同时按 20..60 断言。
        var clips = StandardClips("M 0 0 L 40 0 L 40 60 L 0 60 C ");
        clips.Clips[0].Areas[0].CTM = new STArray([1.0 / 100, 0, 0, 1.0 / 60, 0, 0]);
        using var bmp = Render(RedBand(), clips);
        AssertRed(bmp, 150, 300);   // 15mm ∈ 0..40 窗口
        AssertWhite(bmp, 450, 300);  // 45mm ∉
    }
}
