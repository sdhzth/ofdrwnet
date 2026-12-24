using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core.Rendering;
using NetOfd.Emr;
using Xunit;

namespace NetOfd.Tests.Emr;

/// <summary>
/// GB/T 48666—2026 3.11 / 5.3.1b / 7.3e 双层版式：影像层可见 + OCR 文本层不可见。
/// <para>用假 OCR 服务返回固定文本框，测试不依赖本机 OnnxOcrIpc 引擎。</para>
/// </summary>
public class DoubleLayerBuilderTest
{
    private static XNamespace OfdNs => XNamespace.Get("http://www.ofdspec.org/2016");

    private sealed class FakeOcr : IOcrBoxProvider
    {
        public IReadOnlyList<OcrTextLine> Lines { get; init; } = Array.Empty<OcrTextLine>();
        public int CallCount { get; private set; }

        public IReadOnlyList<OcrTextLine> RecognizeWithBoxes(string imagePath)
        {
            CallCount++;
            return Lines;
        }
    }

    private static string MakePng(string dir, int w = 800, int h = 600)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "scan.png");
        using var bmp = new RasterBitmap(w, h);
        File.WriteAllBytes(path, NetOfd.Core.Imaging.ManagedPngEncoder.Encode(bmp));
        return path;
    }

    private static XDocument ReadEntry(byte[] ofd, string name)
    {
        using var za = new ZipArchive(new MemoryStream(ofd), ZipArchiveMode.Read);
        var entry = za.GetEntry(name);
        Assert.NotNull(entry);
        using var s = entry!.Open();
        using var sr = new StreamReader(s, Encoding.UTF8);
        return XDocument.Parse(sr.ReadToEnd());
    }

    [Fact]
    public void 双层版式_影像层可见且文本层不可见()
    {
        var root = Path.Combine(Path.GetTempPath(), "netofd-doublelayer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var image = MakePng(root);
            var ocr = new FakeOcr
            {
                Lines = new[]
                {
                    new OcrTextLine
                    {
                        Text = "住院病案首页",
                        Box = new[] { (100, 50), (300, 50), (300, 80), (100, 80) },
                        Score = 0.98,
                    },
                    new OcrTextLine
                    {
                        Text = "张建国",
                        Box = new[] { (120, 120), (240, 120), (240, 150), (120, 150) },
                    },
                }
            };
            var outPath = Path.Combine(root, "double.ofd");
            var result = DoubleLayerBuilder.Build(new DoubleLayerOptions
            {
                ImagePath = image,
                OutputPath = outPath,
                Ocr = ocr,
                Dpi = 300,
                DocumentId = "0123456789abcdef0123456789abcdef",
                Log = TextWriter.Null,
            });

            Assert.True(result.Success, result.Error);
            Assert.Equal(2, result.TextLineCount);
            Assert.Equal(1, ocr.CallCount);
            Assert.Equal(800 * 25.4 / 300, result.PageWidthMm, 3);
            Assert.Equal(600 * 25.4 / 300, result.PageHeightMm, 3);

            var content = ReadEntry(result.OfdBytes!, "Doc_0/Pages/Page_0/Content.xml");
            var layers = content.Descendants(OfdNs + "Layer").ToList();
            Assert.Equal(2, layers.Count);

            var bg = layers.First(l => (string?)l.Attribute("Type") == "Background");
            var body = layers.First(l => (string?)l.Attribute("Type") == "Body");

            // 影像层：图元可见（不设 Stroke=false / Fill=false）
            var img = bg.Element(OfdNs + "ImageObject");
            Assert.NotNull(img);
            Assert.Null(img!.Attribute("Stroke"));
            Assert.Null(img.Attribute("Fill"));
            Assert.Equal("3", (string?)img.Attribute("ResourceID"));

            // 文本层：图元不可见（标准 3.11 注 2）
            var texts = body.Elements(OfdNs + "TextObject").ToList();
            Assert.Equal(2, texts.Count);
            foreach (var t in texts)
            {
                Assert.Equal("false", (string?)t.Attribute("Stroke"));
                Assert.Equal("false", (string?)t.Attribute("Fill"));
            }
            Assert.Contains("住院病案首页", texts.Select(t => t.Element(OfdNs + "TextCode")?.Value));
            Assert.Contains("张建国", texts.Select(t => t.Element(OfdNs + "TextCode")?.Value));

            // 文本位置与 OCR 框一致：x=100px, y=50px → mm
            var first = texts.First(t => t.Element(OfdNs + "TextCode")?.Value == "住院病案首页");
            var boundary = ((string?)first.Attribute("Boundary"))!
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(double.Parse).ToArray();
            double expectX = 100 * result.PageWidthMm / 800;
            double expectY = 50 * result.PageHeightMm / 600;
            double expectW = 200 * result.PageWidthMm / 800;
            double expectH = 30 * result.PageHeightMm / 600;
            Assert.Equal(expectX, boundary[0], 2);
            Assert.Equal(expectY, boundary[1], 2);
            Assert.Equal(expectW, boundary[2], 2);
            Assert.Equal(expectH, boundary[3], 2);

            // 文档类型与图像资源
            var ofd = ReadEntry(result.OfdBytes!, "OFD.xml");
            Assert.Equal("OFD-H", (string?)ofd.Root?.Attribute("DocType"));

            using var za = new ZipArchive(new MemoryStream(result.OfdBytes!), ZipArchiveMode.Read);
            Assert.NotNull(za.GetEntry("Doc_0/Res/scan.png"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void 双层版式_真实OnnxOcrIpc端到端()
    {
        // 手动验证用：设置 NETOFD_OCR_DIR 指向含 OnnxOcrIpc.exe + 模型的目录后运行。
        var ocrDir = Environment.GetEnvironmentVariable("NETOFD_OCR_DIR");
        if (string.IsNullOrWhiteSpace(ocrDir) || !File.Exists(Path.Combine(ocrDir, "OnnxOcrIpc.exe")))
            return;   // 未配置 OCR 引擎时跳过，不影响常规回归

        var image = @"E:\电子病历\c++ocr\CSharpExample\2345.jpg";
        if (!File.Exists(image)) return;

        var root = Path.Combine(Path.GetTempPath(), "netofd-doublelayer-real", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var provider = new OnnxOcrIpcBoxProvider(ocrDir);
            var result = DoubleLayerBuilder.Build(new DoubleLayerOptions
            {
                ImagePath = image,
                OutputPath = Path.Combine(root, "real.ofd"),
                Ocr = provider,
                Dpi = 300,
                Log = TextWriter.Null,
            });

            Assert.True(result.Success, result.Error);
            Assert.True(result.TextLineCount > 10, $"OCR 文本框过少：{result.TextLineCount}");

            var content = ReadEntry(result.OfdBytes!, "Doc_0/Pages/Page_0/Content.xml");
            var body = content.Descendants(OfdNs + "Layer")
                .First(l => (string?)l.Attribute("Type") == "Body");
            var texts = body.Elements(OfdNs + "TextObject").ToList();
            Assert.Equal(result.TextLineCount, texts.Count);
            Assert.Contains(texts, t => t.Element(OfdNs + "TextCode")?.Value?.Contains("济南市机关医院") == true);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void 双层版式_无OCR文本时仍生成影像层()
    {
        var root = Path.Combine(Path.GetTempPath(), "netofd-doublelayer-empty", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var image = MakePng(root, 400, 300);
            var result = DoubleLayerBuilder.Build(new DoubleLayerOptions
            {
                ImagePath = image,
                OutputPath = Path.Combine(root, "empty.ofd"),
                Ocr = new FakeOcr(),
                Dpi = 200,
                Log = TextWriter.Null,
            });
            Assert.True(result.Success, result.Error);
            Assert.Equal(0, result.TextLineCount);

            var content = ReadEntry(result.OfdBytes!, "Doc_0/Pages/Page_0/Content.xml");
            var layers = content.Descendants(OfdNs + "Layer").ToList();
            Assert.Equal(2, layers.Count);  // 两层仍在，文本层为空
            Assert.NotNull(layers.First(l => (string?)l.Attribute("Type") == "Background").Element(OfdNs + "ImageObject"));
            Assert.Empty(layers.First(l => (string?)l.Attribute("Type") == "Body").Elements(OfdNs + "TextObject"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
