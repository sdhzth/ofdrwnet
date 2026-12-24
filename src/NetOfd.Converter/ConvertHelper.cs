namespace NetOfd.Converter;

/// <summary>
/// OFD 转换门面：一行代码完成 OFD → PDF / HTML / 纯文本 / 图像 / SVG。
/// <para>
/// 内部只是各 Exporter 的薄封装（构造 → Export → Dispose），不改变任何转换行为，
/// 只为常见"给路径、拿结果"场景省去样板代码。需要精细控制（DPI、并行度、
/// 复用 reader）时请直接使用对应的 <see cref="PdfExporter"/> / <see cref="ImageExporter"/> 等类型。
/// </para>
/// <para>
/// 页码约定与 <see cref="IOfdExporter.Export(int[])"/> 一致：<b>从 0 起</b>，可不传（全部页）、
/// 可乱序、可重复。
/// </para>
/// 对应 Java: org.ofdrw.converter.ConvertHelper（Java 版仅覆盖 toPdf/toHtml，此处按 netofd 现有导出器补全全部格式）
/// </summary>
public static class ConvertHelper
{
    // ────────────────────────────────────────────────────────
    //  PDF
    // ────────────────────────────────────────────────────────

    /// <summary>OFD 文件 → PDF 文件。</summary>
    public static void ToPdf(string ofdPath, string pdfPath, params int[] indexes)
    {
        using var exporter = new PdfExporter(ofdPath, pdfPath);
        exporter.Export(indexes);
    }

    /// <summary>OFD 文件 → PDF 流（输出流由调用方关闭）。</summary>
    public static void ToPdf(string ofdPath, Stream output, params int[] indexes)
    {
        using var exporter = new PdfExporter(ofdPath, output);
        exporter.Export(indexes);
    }

    /// <summary>OFD 流 → PDF 文件（输入流由调用方关闭）。</summary>
    public static void ToPdf(Stream input, string pdfPath, params int[] indexes)
    {
        using var exporter = new PdfExporter(input, pdfPath);
        exporter.Export(indexes);
    }

    /// <summary>OFD 流 → PDF 流（两个流均由调用方关闭）。</summary>
    public static void ToPdf(Stream input, Stream output, params int[] indexes)
    {
        using var exporter = new PdfExporter(input, output);
        exporter.Export(indexes);
    }

    /// <summary>OFD 文件 → PDF 字节数组（便于 Web 下载 / 内存传递）。</summary>
    public static byte[] ToPdfBytes(string ofdPath, params int[] indexes)
    {
        using var ms = new MemoryStream();
        using (var exporter = new PdfExporter(ofdPath, ms))
        {
            exporter.Export(indexes);
        }
        return ms.ToArray();
    }

    /// <summary>OFD 流 → PDF 字节数组（输入流由调用方关闭）。</summary>
    public static byte[] ToPdfBytes(Stream input, params int[] indexes)
    {
        using var ms = new MemoryStream();
        using (var exporter = new PdfExporter(input, ms))
        {
            exporter.Export(indexes);
        }
        return ms.ToArray();
    }

    // ────────────────────────────────────────────────────────
    //  Native PDF（Tj 文字 + 子集字体；体积更小、速度更快、文本可检索）
    // ────────────────────────────────────────────────────────

    /// <summary>
    /// OFD → PDF（原生写入路径）：文字以 PDF <c>Tj</c> 指令 + 子集字体输出，
    /// 相比默认的 Skia 路径化，体积通常缩小 10~60 倍、速度提升 1.4~10 倍，且文本可检索。
    /// <para>输出与 <see cref="ToPdf(string,string,int[])"/> 不同（文字不再是轮廓），按需选用。</para>
    /// </summary>
    public static void ToPdfNative(string ofdPath, string pdfPath, params int[] indexes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pdfPath))!);
        using var fs = File.Create(pdfPath);
        using var exporter = new NativePdfExporter(ofdPath);
        exporter.Export(fs, indexes);
    }

    /// <summary>OFD 文件 → PDF 流（原生路径，输出流由调用方关闭）。</summary>
    public static void ToPdfNative(string ofdPath, Stream output, params int[] indexes)
    {
        using var exporter = new NativePdfExporter(ofdPath);
        exporter.Export(output, indexes);
    }

    /// <summary>OFD 流 → PDF 文件（原生路径，输入流由调用方关闭）</summary>
    public static void ToPdfNative(Stream input, string pdfPath, params int[] indexes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(pdfPath))!);
        using var fs = File.Create(pdfPath);
        using var exporter = new NativePdfExporter(input);
        exporter.Export(fs, indexes);
    }

    /// <summary>OFD 流 → PDF 流（原生路径，两个流均由调用方关闭）。</summary>
    public static void ToPdfNative(Stream input, Stream output, params int[] indexes)
    {
        using var exporter = new NativePdfExporter(input);
        exporter.Export(output, indexes);
    }

    /// <summary>OFD 文件 → PDF 字节数组（原生路径）。</summary>
    public static byte[] ToPdfBytesNative(string ofdPath, params int[] indexes)
    {
        using var ms = new MemoryStream();
        using (var exporter = new NativePdfExporter(ofdPath))
        {
            exporter.Export(ms, indexes);
        }
        return ms.ToArray();
    }

    /// <summary>OFD 流 → PDF 字节数组（原生路径，输入流由调用方关闭）。</summary>
    public static byte[] ToPdfBytesNative(Stream input, params int[] indexes)
    {
        using var ms = new MemoryStream();
        using (var exporter = new NativePdfExporter(input))
        {
            exporter.Export(ms, indexes);
        }
        return ms.ToArray();
    }

    // ────────────────────────────────────────────────────────
    //  HTML
    // ────────────────────────────────────────────────────────

    /// <summary>OFD 文件 → HTML 文件。</summary>
    public static void ToHtml(string ofdPath, string htmlPath, params int[] indexes)
    {
        using var exporter = new HtmlExporter(ofdPath, htmlPath);
        exporter.Export(indexes);
    }

    /// <summary>OFD 流 → HTML 流（两个流均由调用方关闭）。</summary>
    public static void ToHtml(Stream input, Stream output, params int[] indexes)
    {
        using var exporter = new HtmlExporter(input, output);
        exporter.Export(indexes);
    }

    // ────────────────────────────────────────────────────────
    //  纯文本
    // ────────────────────────────────────────────────────────

    /// <summary>OFD 文件 → 纯文本文件。</summary>
    public static void ToText(string ofdPath, string txtPath, params int[] indexes)
    {
        using var exporter = new TextExporter(ofdPath, txtPath);
        exporter.Export(indexes);
    }

    /// <summary>OFD 流 → 纯文本流（两个流均由调用方关闭）。</summary>
    public static void ToText(Stream input, Stream output, params int[] indexes)
    {
        using var exporter = new TextExporter(input, output);
        exporter.Export(indexes);
    }

    // ────────────────────────────────────────────────────────
    //  图像 / SVG（输出到目录，返回生成文件列表）
    // ────────────────────────────────────────────────────────

    /// <summary>
    /// OFD 文件 → 图像文件序列（每页一个文件，形如 <c>0.png</c>、<c>1.png</c>）。
    /// 默认顺序导出 + 快速 PNG 编码；多页加速可用 <see cref="ToImage(string,string,string,double,bool,int[])"/>
    /// 传 <c>parallel: true</c> 或 <see cref="ToImageFast"/>。
    /// </summary>
    /// <param name="ofdPath">OFD 文件路径</param>
    /// <param name="outDir">输出目录（不存在则创建）</param>
    /// <param name="imageType">图像格式，如 png / jpeg</param>
    /// <param name="ppm">每毫米像素数，默认 15</param>
    /// <param name="indexes">页码（0 起），为空表示全部</param>
    /// <returns>生成的图像文件路径列表</returns>
    public static List<string> ToImage(string ofdPath, string outDir,
        string imageType = "png", double ppm = 15, params int[] indexes)
    {
        using var exporter = new ImageExporter(ofdPath, outDir, imageType, ppm);
        return exporter.Export(indexes);
    }

    /// <summary>
    /// OFD 文件 → 图像文件序列（并行版）：多页时每页在独立线程用各自文档实例渲染+编码，
    /// 多核机器上实测约 2 倍加速（200DPI A4 5 页：1.97s → 0.96s）。
    /// <para>代价是峰值内存约为 单页位图 × 并行度，仅在以<b>文件路径</b>构造时可用。</para>
    /// </summary>
    /// <param name="ofdPath">OFD 文件路径</param>
    /// <param name="outDir">输出目录（不存在则创建）</param>
    /// <param name="imageType">图像格式，如 png / jpeg</param>
    /// <param name="ppm">每毫米像素数</param>
    /// <param name="parallel">多页并行渲染与编码</param>
    /// <param name="indexes">页码（0 起），为空表示全部</param>
    /// <returns>生成的图像文件路径列表</returns>
    public static List<string> ToImage(string ofdPath, string outDir,
        string imageType, double ppm, bool parallel, params int[] indexes)
    {
        using var exporter = new ImageExporter(ofdPath, outDir, imageType, ppm) { ParallelExport = parallel };
        return exporter.Export(indexes);
    }

    /// <summary>
    /// OFD 文件 → 图像文件序列（快速版）：显式启用<b>多页并行</b>与 <b>PNG 快速编码</b>。
    /// <para>
    /// 当前 <see cref="ToImage(string,string,string,double,int[])"/> 默认已开启并行导出，
    /// 本方法等价于默认配置，保留作为显式语义入口。
    /// 多页 PNG 端到端实测快 2.9×（<c>intro.ofd</c> 42 页 @200DPI：51.5s → 17.9s）。
    /// PNG 像素内容<b>逐像素一致</b>，仅压缩策略不同；FastPng 仅对 PNG 生效，其他格式等价于纯并行。
    /// </para>
    /// <para>代价是峰值内存约为 单页位图 × 并行度；需要精细控制并行度请用
    /// <see cref="ImageExporter"/> 直接构造。</para>
    /// </summary>
    /// <param name="ofdPath">OFD 文件路径</param>
    /// <param name="outDir">输出目录（不存在则创建）</param>
    /// <param name="imageType">图像格式，默认 png</param>
    /// <param name="ppm">每毫米像素数，默认 15</param>
    /// <param name="indexes">页码（0 起），为空表示全部</param>
    /// <returns>生成的图像文件路径列表</returns>
    public static List<string> ToImageFast(string ofdPath, string outDir,
        string imageType = "png", double ppm = 15, params int[] indexes)
    {
        using var exporter = new ImageExporter(ofdPath, outDir, imageType, ppm)
        {
            ParallelExport = true,
            FastPng = true,
        };
        return exporter.Export(indexes);
    }

    /// <summary>
    /// OFD 文件 → SVG 文件序列（每页一个文件，形如 <c>0.svg</c>、<c>1.svg</c>）。
    /// </summary>
    public static List<string> ToSvg(string ofdPath, string outDir,
        double ppm = 15, params int[] indexes)
    {
        using var exporter = new SvgExporter(ofdPath, outDir, ppm);
        exporter.Export(indexes);
        return exporter.GetSvgFilePaths();
    }
}
