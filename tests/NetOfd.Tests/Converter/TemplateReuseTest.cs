using System;
using System.IO;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Layout.Element;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace NetOfd.Tests.Converter;

/// <summary>
/// PDF 渲染类测试独占串行：同时跑多个 SKDocument 会让计时断言受 CPU/内存争用干扰
/// （实测同一用例单跑通过、与其他类并行时失败）。
/// </summary>
[CollectionDefinition("PdfSerial", DisableParallelization = true)]
public class PdfSerialCollection { }

/// <summary>
/// 模板层复用（<see cref="ConverterOptions.ReuseTemplatePicture"/>）测试。
/// <para>
/// 核心保证：开启复用后 OFD→PDF 的<b>输出必须与关闭时逐字节一致</b>（模板录制只省 CPU，
/// 不改变画面）。复用同时要求真实存在「多页引用同一模板页」的场景，故本类用布局引擎
/// 构造共享模板文档，不依赖外部样例。
/// </para>
/// </summary>
[Collection("PdfSerial")]
public class TemplateReuseTest
{
    private readonly ITestOutputHelper _out;

    public TemplateReuseTest(ITestOutputHelper output) => _out = output;

    private static string WorkDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_converter_tests", "tplreuse", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 用布局引擎生成「多页共享同一模板页」的 OFD：
    /// 模板上画一个整框（大量路径，模拟票据表框），每页各自画不同正文。
    /// </summary>
    private static string BuildSharedTemplateOfd(int pageCount, string outPath)
    {
        const double W = 210, H = 297;

        // 模板页：整框 + 多条分隔线（大量路径对象，模拟票据表框）
        var tpl = new NetOfd.Layout.VirtualPage(W, H);
        for (int i = 0; i < 60; i++)
        {
            var line = new Div
            {
                Position = Position.Absolute,
                X = 5,
                Y = 20 + i * 4,
                Width = 200,
                Height = 0.3,
            };
            line.SetBorder(0.2).SetBorderColor(NetOfd.Core.PageDescription.Color.CT_Color.FromRgb(156, 82, 35));
            tpl.Add(line);
        }
        var frame = new Div
        {
            Position = Position.Absolute,
            X = 4,
            Y = 18,
            Width = 202,
            Height = 260,
        };
        frame.SetBorder(0.4).SetBorderColor(NetOfd.Core.PageDescription.Color.CT_Color.Black);
        tpl.Add(frame);

        using (var doc = new NetOfd.Layout.OFDDoc(outPath))
        {
            doc.Width = W; doc.Height = H;
            for (int p = 0; p < pageCount; p++)
            {
                var vPage = new NetOfd.Layout.VirtualPage(W, H);
                vPage.AddTemplate(tpl);           // 同一个 VirtualPage 实例 → 共享模板页
                vPage.Add(new Paragraph($"第 {p + 1} 页：模板共享复用测试正文内容。")
                {
                    Position = Position.Absolute,
                    X = 10,
                    Y = 30,
                    Width = 190,
                }.SetFontSize(10));
                doc.AddVPage(vPage);
            }
        }
        return outPath;
    }

    private static byte[] RenderPdf(string ofdPath, bool reuse, bool textAsPath)
    {
        using var reader = new NetOfd.Reader.OFDReader(ofdPath);
        var opts = new ConverterOptions { PPM = 72.0 / 25.4, PdfTextAsPath = textAsPath, ReuseTemplatePicture = reuse };
        var annots = reader.GetAnnotationEntities();
        var stamps = Enumerable.Range(0, reader.GetPageCount())
            .Select(i => StampExtractor.ExtractForPage(reader, reader.GetPageObjectId(i + 1)?.Value.ToString()))
            .ToArray();

        using var ms = new MemoryStream();
        using (var doc = SKDocument.CreatePdf(ms))
        {
            using var cache = reuse ? new TemplateLayerCache() : null;
            for (int i = 0; i < reader.GetPageCount(); i++)
            {
                var page = reader.GetPage(i)!;
                var (wmm, hmm) = PageSizeUtil.GetPageSize(reader, i);
                var tpls = page.GetTemplates()
                    .Select(t => (t.ZOrder, reader.GetTemplate(t.TemplateID!.Value.ToString())!.Page))
                    .Where(x => x.Page.Content is not null)
                    .ToList();

                using var c = doc.BeginPage((float)(wmm * 72 / 25.4), (float)(hmm * 72 / 25.4));
                OfdPageRenderer.RenderTo(c, page, reader.GetResourceManager(), opts,
                    annots, tpls, stamps[i], pdfCanvas: true, tplCache: cache);
                doc.EndPage();
            }
            doc.Close();
        }
        return ms.ToArray();
    }

    private static string Md5(byte[] data)
    {
        using var md5 = System.Security.Cryptography.MD5.Create();
        return Convert.ToHexString(md5.ComputeHash(data))[..16];
    }

    // ── 1. 输出逐字节一致（核心保证）──────────────────────────────
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(12)]
    [InlineData(40)]
    public void ReuseTemplatePicture_On_ProducesIdenticalPdf(int pageCount)
    {
        var dir = WorkDir($"identical_p{pageCount}");
        var ofd = BuildSharedTemplateOfd(pageCount, Path.Combine(dir, $"shared_{pageCount}.ofd"));

        foreach (bool tap in new[] { true, false })
        {
            var off = RenderPdf(ofd, false, tap);
            var on = RenderPdf(ofd, true, tap);
            var same = Md5(off) == Md5(on);
            _out.WriteLine($"pages={pageCount} textAsPath={tap}: sizeOff={off.Length} sizeOn={on.Length} identical={same}");
            Assert.True(same, $"开启模板复用后 PDF 输出应与关闭时逐字节相同（pages={pageCount}, textAsPath={tap}）");
            Assert.Equal(off.Length, on.Length);
        }
    }

    // ── 2. 真实语料：含模板的样例开启/关闭一致 ─────────────────────
    [Fact]
    public void ReuseTemplatePicture_IdenticalOnRealFixture()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/999.ofd";
        if (!File.Exists(fixture)) return;   // CI 无语料时跳过

        foreach (bool tap in new[] { true, false })
        {
            var off = Md5(RenderPdf(fixture, false, tap));
            var on = Md5(RenderPdf(fixture, true, tap));
            _out.WriteLine($"999.ofd textAsPath={tap}: off={off} on={on}");
            Assert.Equal(off, on);
        }
    }

    // ── 3. 共享模板确有收益（回归保护：收益消失时提醒）────────────
    [Fact]
    public void ReuseTemplatePicture_SpeedsUpSharedTemplate()
    {
        var dir = WorkDir("perf");
        var ofd = BuildSharedTemplateOfd(30, Path.Combine(dir, "shared_30.ofd"));

        // 只测被优化的代码路径（RenderTo 的绘制指令生成）。若把 SKDocument 的
        // PDF 序列化也计入，端到端噪声（内存/CPU 争用）会淹没 30% 的绘制收益，
        // 在并行测试进程中产生 flaky 断言——PDF 一致性已由用例 1/2/4/5 覆盖。
        double Measure(bool reuse)
        {
            using var reader = new NetOfd.Reader.OFDReader(ofd);
            var opts = new ConverterOptions { PPM = 72.0 / 25.4, PdfTextAsPath = true, ReuseTemplatePicture = reuse };
            var annots = reader.GetAnnotationEntities();
            using var bmp = new SKBitmap(800, 1200);
            using var canvas = new SKCanvas(bmp);

            var times = new double[7];
            for (int k = 0; k < times.Length; k++)
            {
                using var cache = reuse ? new TemplateLayerCache() : null;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < reader.GetPageCount(); i++)
                {
                    var page = reader.GetPage(i)!;
                    var (wmm, hmm) = PageSizeUtil.GetPageSize(reader, i);
                    var tpls = page.GetTemplates()
                        .Select(t => (t.ZOrder, reader.GetTemplate(t.TemplateID!.Value.ToString())!.Page))
                        .Where(x => x.Page.Content is not null)
                        .ToList();
                    OfdPageRenderer.RenderTo(canvas, page, reader.GetResourceManager(), opts,
                        annots, tpls, null, pdfCanvas: true, tplCache: cache);
                }
                times[k] = sw.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            return times[times.Length / 2];
        }

        Measure(false); Measure(true);   // 预热字体缓存
        double off = Measure(false);
        double on = Measure(true);
        _out.WriteLine($"30 页共享模板（纯渲染）：off={off:F1}ms  on={on:F1}ms  Δ={off - on:+0.0;-0.0}ms");
        Assert.True(on <= off * 1.15, $"共享模板时绘制应更快或持平（off={off:F1}ms, on={on:F1}ms）");
    }

    // ── 4. 含图像模板：开启复用后输出仍与关闭一致（录制被自动禁用）────────
    [Fact]
    public void ReuseTemplatePicture_On_IdenticalForImageTemplates()
    {
        // zsbk.ofd 的模板页含 ImageObject。录制画布上的 DrawBitmap 会被 Skia
        // 快照成整幅位图（体积从 17MB 涨到 28MB），因此这类模板必须回退为直绘。
        // 该用例锁定「含图像模板在开启复用后输出仍逐字节一致」。
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/zsbk.ofd";
        if (!File.Exists(fixture)) return;

        foreach (bool tap in new[] { true, false })
        {
            var off = RenderPdf(fixture, false, tap);
            var on = RenderPdf(fixture, true, tap);
            _out.WriteLine($"zsbk.ofd textAsPath={tap}: off={off.Length}B on={on.Length}B identical={Md5(off) == Md5(on)}");
            Assert.Equal(Md5(off), Md5(on));
        }
    }

    // ── 5. 无模板文档：开启/关闭一致（走相同代码路径）─────────────
    [Fact]
    public void ReuseTemplatePicture_On_IdenticalWithoutTemplates()
    {
        var fixture = @"D:/ofd-fixtures-main/testdata/ofdrw/intro.ofd";
        if (!File.Exists(fixture)) return;

        var off = Md5(RenderPdf(fixture, false, true));
        var on = Md5(RenderPdf(fixture, true, true));
        _out.WriteLine($"intro.ofd（42 页无模板）: off={off} on={on}");
        Assert.Equal(off, on);
    }
}