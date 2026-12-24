using System.Text;
using System.Xml.Linq;

namespace NetOfd.Emr;

/// <summary>双层版式生成参数（GB/T 48666—2026 5.3.1b / 7.3e）。</summary>
public sealed class DoubleLayerOptions
{
    /// <summary>扫描或拍摄得到的影像文件（PNG/JPEG/BMP）。</summary>
    public required string ImagePath { get; init; }

    /// <summary>输出 OFD 路径。</summary>
    public required string OutputPath { get; init; }

    /// <summary>带坐标的 OCR 识别服务。</summary>
    public required IOcrBoxProvider Ocr { get; init; }

    /// <summary>扫描 DPI，用于把像素换算为毫米；默认 300。</summary>
    public int Dpi { get; init; } = 300;

    /// <summary>页面宽（mm）；为 null 时按图像像素与 DPI 计算。</summary>
    public double? PageWidthMm { get; init; }

    /// <summary>页面高（mm）；为 null 时按图像像素与 DPI 计算。</summary>
    public double? PageHeightMm { get; init; }

    /// <summary>文档标识（32 位十六进制）；为 null 时自动生成。</summary>
    public string? DocumentId { get; init; }

    /// <summary>文本层使用的字型名（因文本不可见，仅影响选中/复制）。</summary>
    public string FontName { get; init; } = "宋体";

    /// <summary>
    /// 文本层最小字号（mm）。OCR 框高度过小时按此值兜底，避免不可见文本无法选中。
    /// </summary>
    public double MinFontSizeMm { get; init; } = 2.0;

    /// <summary>生成日志；为 null 时写 Console.Out。</summary>
    public TextWriter? Log { get; init; }
}

/// <summary>双层版式生成结果。</summary>
public sealed class DoubleLayerResult
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string OutputPath { get; init; } = "";
    public byte[]? OfdBytes { get; init; }
    public int TextLineCount { get; init; }
    public double PageWidthMm { get; init; }
    public double PageHeightMm { get; init; }
}

/// <summary>
/// 双层版式文档生成器（GB/T 48666—2026 5.3.1b / 7.3e）。
/// <para>
/// 按标准 3.11 定义：页面由「扫描影像」与「OCR 文本」两部分分图层（Layer）组成：
/// <list type="bullet">
/// <item>背景层（Background）：影像图元可见，提供视觉呈现；</item>
/// <item>主体层（Body）：文本图元不可见（<c>Stroke="false" Fill="false"</c>），
/// 提供文字选中与提取复制；文本对象位置与 OCR 字符切分框保持一致。</item>
/// </list>
/// </para>
/// <para>本类只构造版式结构，不执行加密/签名；上层可把返回的 OFD 交给 OfdSigner 签名。</para>
/// </summary>
public static class DoubleLayerBuilder
{
    private const string OfdNs = "http://www.ofdspec.org/2016";

    /// <summary>生成双层版式 OFD。</summary>
    public static DoubleLayerResult Build(DoubleLayerOptions options)
    {
        var log = options.Log ?? Console.Out;
        try
        {
            if (!File.Exists(options.ImagePath))
                throw new FileNotFoundException("扫描影像不存在", options.ImagePath);
            if (options.Ocr is null)
                throw new ArgumentException("OCR 服务不能为空", nameof(options));

            var imageBytes = File.ReadAllBytes(options.ImagePath);
            var image = NetOfd.Core.Imaging.ManagedImageUtil.Decode(imageBytes)
                ?? throw new InvalidDataException("无法解码扫描影像（仅支持 PNG/JPEG/BMP）");

            double pageW = options.PageWidthMm ?? image.Width * 25.4 / options.Dpi;
            double pageH = options.PageHeightMm ?? image.Height * 25.4 / options.Dpi;
            if (pageW <= 0 || pageH <= 0)
                throw new ArgumentException("页面尺寸必须为正数");

            log.WriteLine($"双层版式：影像 {image.Width}×{image.Height}px @ {options.Dpi}DPI → 页面 {pageW:F2}×{pageH:F2}mm");
            var lines = options.Ocr.RecognizeWithBoxes(options.ImagePath);
            log.WriteLine($"双层版式：OCR 文本框 {lines.Count} 个");

            var docId = options.DocumentId ?? Guid.NewGuid().ToString("N");
            var map = BuildPackage(imageBytes, lines, pageW, pageH, docId, options,
                image.Width, image.Height);

            var outPath = options.OutputPath;
            var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(outPath, WriteZip(map));

            return new DoubleLayerResult
            {
                Success = true,
                OutputPath = outPath,
                OfdBytes = File.ReadAllBytes(outPath),
                TextLineCount = lines.Count,
                PageWidthMm = pageW,
                PageHeightMm = pageH,
            };
        }
        catch (Exception ex)
        {
            log.WriteLine($"双层版式生成失败：{ex.Message}");
            return new DoubleLayerResult
            {
                Success = false,
                Error = ex.Message,
                OutputPath = options.OutputPath,
            };
        }
    }

    private static Dictionary<string, byte[]> BuildPackage(
        byte[] imageBytes,
        IReadOnlyList<OcrTextLine> lines,
        double pageW, double pageH, string docId, DoubleLayerOptions options,
        int imgW, int imgH)
    {
        var ns = XNamespace.Get(OfdNs);
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        // ── OFD.xml ──────────────────────────────────────────────
        var ofd = Xml("OFD.xml",
            new XElement(ns + "OFD",
                new XAttribute("Version", "1.2"),
                new XAttribute("DocType", "OFD-H"),
                new XElement(ns + "DocBody",
                    new XElement(ns + "DocInfo",
                        new XElement(ns + "DocID", docId),
                        new XElement(ns + "CreationDate", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
                        new XElement(ns + "CustomDatas",
                            new XElement(ns + "CustomData",
                                new XAttribute("Name", "版式类型"), "双层版式文档"))),
                    new XElement(ns + "DocRoot", "Doc_0/Document.xml"))));
        map["OFD.xml"] = ofd;

        // ── Document.xml ─────────────────────────────────────────
        var docXml = Xml("Document.xml",
            new XElement(ns + "Document",
                new XElement(ns + "CommonData",
                    new XElement(ns + "MaxUnitID", (lines.Count * 2 + 10).ToString()),
                    new XElement(ns + "PageArea",
                        new XElement(ns + "PhysicalBox", Fmt(0, 0, pageW, pageH)),
                        new XElement(ns + "ApplicationBox", Fmt(0, 0, pageW, pageH))),
                    new XElement(ns + "PublicRes", "PublicRes.xml"),
                    new XElement(ns + "DocumentRes", "DocumentRes.xml")),
                new XElement(ns + "Pages",
                    new XElement(ns + "Page",
                        new XAttribute("ID", "1"),
                        new XAttribute("BaseLoc", "Pages/Page_0/Content.xml")))));
        map["Doc_0/Document.xml"] = docXml;

        // ── 资源 ─────────────────────────────────────────────────
        map["Doc_0/PublicRes.xml"] = Xml("PublicRes.xml",
            new XElement(ns + "Res",
                new XAttribute("BaseLoc", "Res"),
                new XElement(ns + "Fonts",
                    new XElement(ns + "Font",
                        new XAttribute("FontName", options.FontName),
                        new XAttribute("FamilyName", options.FontName),
                        new XAttribute("ID", "2")))));

        map["Doc_0/DocumentRes.xml"] = Xml("DocumentRes.xml",
            new XElement(ns + "Res",
                new XAttribute("BaseLoc", "Res"),
                new XElement(ns + "MultiMedias",
                    new XElement(ns + "MultiMedia",
                        new XAttribute("Type", "Image"),
                        new XAttribute("Format", ImageFormatOf(options.ImagePath)),
                        new XAttribute("ID", "3"),
                        new XElement(ns + "MediaFile", "scan" + Path.GetExtension(options.ImagePath).ToLowerInvariant())))));

        map["Doc_0/Res/scan" + Path.GetExtension(options.ImagePath).ToLowerInvariant()] = imageBytes;

        // ── Content.xml：背景层（影像）+ 主体层（不可见文本）────────
        long nextId = 10;
        var bgLayer = new XElement(ns + "Layer",
            new XAttribute("Type", "Background"),
            new XAttribute("ID", (nextId++).ToString()));
        // 影像层图元可见：Fill=true（默认）；不设置 Stroke/Fill=false
        bgLayer.Add(new XElement(ns + "ImageObject",
            new XAttribute("ID", (nextId++).ToString()),
            new XAttribute("ResourceID", "3"),
            new XAttribute("Boundary", Fmt(0, 0, pageW, pageH)),
            new XAttribute("Interpolate", "true")));

        var bodyLayer = new XElement(ns + "Layer",
            new XAttribute("Type", "Body"),
            new XAttribute("ID", (nextId++).ToString()));

        foreach (var line in lines)
        {
            var (bx, by, bw, bh) = line.Bounds;
            if (bw <= 0 || bh <= 0) continue;
            if (string.IsNullOrWhiteSpace(line.Text)) continue;

            double x = imgW > 0 ? bx * pageW / imgW : 0;
            double y = imgH > 0 ? by * pageH / imgH : 0;
            double w = imgW > 0 ? bw * pageW / imgW : pageW;
            double h = imgH > 0 ? bh * pageH / imgH : options.MinFontSizeMm;
            double fontSize = Math.Max(options.MinFontSizeMm, h * 0.9);

            // 标准 3.11 注 2：文本层图元不可见
            var textObj = new XElement(ns + "TextObject",
                new XAttribute("ID", (nextId++).ToString()),
                new XAttribute("Font", "2"),
                new XAttribute("Size", F(fontSize)),
                new XAttribute("Boundary", Fmt(x, y, w, h)),
                new XAttribute("Stroke", "false"),
                new XAttribute("Fill", "false"));
            textObj.Add(new XElement(ns + "TextCode",
                new XAttribute("X", F(0)),
                new XAttribute("Y", F(fontSize)),
                line.Text));
            bodyLayer.Add(textObj);
        }

        map["Doc_0/Pages/Page_0/Content.xml"] = Xml("Content.xml",
            new XElement(ns + "Page",
                new XElement(ns + "Content", bgLayer, bodyLayer)));

        return map;
    }

    private static string ImageFormatOf(string path)
        => Path.GetExtension(path).ToUpperInvariant() switch
        {
            ".JPG" or ".JPEG" => "JPEG",
            ".BMP" => "BMP",
            _ => "PNG",
        };

    private static byte[] Xml(string _name, XElement root)
    {
        // 统一声明 ofd/defaults 前缀（GB/T 33190 7.1 / GB/T 48666 6.2）
        if (!root.HasAttributes || root.Attribute(XNamespace.Xmlns + "ofd") == null)
        {
            root.Add(new XAttribute(XNamespace.Xmlns + "ofd", OfdNs));
            root.Add(new XAttribute(XNamespace.Xmlns + "defaults", OfdNs));
        }
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
        return new UTF8Encoding(false).GetBytes(doc.ToString(SaveOptions.DisableFormatting));
    }

    private static byte[] WriteZip(Dictionary<string, byte[]> map)
    {
        using var ms = new MemoryStream();
        using (var za = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            foreach (var kv in map)
            {
                var e = za.CreateEntry(kv.Key, System.IO.Compression.CompressionLevel.Optimal);
                using var s = e.Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        }
        return ms.ToArray();
    }

    private static string F(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    private static string Fmt(double x, double y, double w, double h)
        => $"{F(x)} {F(y)} {F(w)} {F(h)}";
}
