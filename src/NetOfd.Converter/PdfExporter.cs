using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// OFD → PDF 导出器（对应 Java ofdrw-converter 的 <c>PDFExporterIText</c>/<c>PDFExporterPDFBox</c>）。
/// <para>
/// 用法：
/// <code>
/// using var exporter = new PdfExporter("input.ofd", "output.pdf");
/// exporter.Export();                 // 导出全部页
/// // 或
/// exporter.Export(0, 2);             // 仅导出第 1、3 页
/// </code>
/// </para>
/// </summary>
public class PdfExporter : IOfdExporter
{
    private readonly OfdPdfMaker _maker;
    private IPdfBackend _pdfBackend;
    private readonly string? _outPath;
    private readonly Stream? _outStream;
    private bool _disposed;

    /// <summary>
    /// 渲染配置（构造后、Export 前可调整）。<see cref="OfdPdfMaker.Options"/> 的同一实例，
    /// 修改对后续 <see cref="Export"/> 生效。
    /// </summary>
    public ConverterOptions Options => _maker.Options;

    /// <summary>从文件路径创建导出器。</summary>
    /// <param name="ofdPath">待转换 OFD 文件</param>
    /// <param name="pdfPath">PDF 输出文件路径</param>
    public PdfExporter(string ofdPath, string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
            throw new ArgumentException("PDF 输出路径为空", nameof(pdfPath));
        _outPath = Path.GetFullPath(pdfPath);
        _maker = new OfdPdfMaker(ofdPath);
        _pdfBackend = new NativePdfBackend(_maker);
    }

    /// <summary>从流创建导出器（输入流由调用方负责关闭）。</summary>
    public PdfExporter(Stream ofdInput, string pdfPath)
    {
        if (string.IsNullOrWhiteSpace(pdfPath))
            throw new ArgumentException("PDF 输出路径为空", nameof(pdfPath));
        _outPath = Path.GetFullPath(pdfPath);
        _maker = new OfdPdfMaker(ofdInput);
        _pdfBackend = new NativePdfBackend(_maker);
    }

    /// <summary>输出到流（输出流由调用方负责关闭）。与 <see cref="HtmlExporter"/> / <see cref="TextExporter"/> 的对称能力。</summary>
    public PdfExporter(string ofdPath, Stream pdfOutput)
    {
        _outStream = pdfOutput ?? throw new ArgumentNullException(nameof(pdfOutput));
        _maker = new OfdPdfMaker(ofdPath);
        _pdfBackend = new NativePdfBackend(_maker);
    }

    /// <summary>从流输入、输出到流（两个流均由调用方负责关闭）。</summary>
    public PdfExporter(Stream ofdInput, Stream pdfOutput)
    {
        _outStream = pdfOutput ?? throw new ArgumentNullException(nameof(pdfOutput));
        _maker = new OfdPdfMaker(ofdInput);
        _pdfBackend = new NativePdfBackend(_maker);
    }

    /// <summary>注入自定义 PDF 后端（P1-API）；默认构造使用纯托管自研 PDF 链路。</summary>
    public PdfExporter(string ofdPath, string pdfPath, IPdfBackend pdfBackend)
        : this(ofdPath, pdfPath) => ReplaceBackend(pdfBackend);

    /// <summary>从流输入并注入自定义 PDF 后端。</summary>
    public PdfExporter(Stream ofdInput, string pdfPath, IPdfBackend pdfBackend)
        : this(ofdInput, pdfPath) => ReplaceBackend(pdfBackend);

    /// <summary>输出到流并注入自定义 PDF 后端。</summary>
    public PdfExporter(string ofdPath, Stream pdfOutput, IPdfBackend pdfBackend)
        : this(ofdPath, pdfOutput) => ReplaceBackend(pdfBackend);

    private void ReplaceBackend(IPdfBackend backend)
        => _pdfBackend = backend ?? throw new ArgumentNullException(nameof(backend));

    /// <summary>文档总页数</summary>
    public int PageCount => _maker.PageCount;

    /// <inheritdoc/>
    public void Export(params int[] indexes)
    {
        var targets = ExportPageSelector.Normalize(indexes, _maker.PageCount);
        try
        {
            // 路径输出时自行创建并关闭文件流；外部传入的输出流交由调用方关闭。
            Stream? owned = null;
            Stream stream;
            if (_outStream is not null)
            {
                stream = _outStream;
            }
            else
            {
                var dir = Path.GetDirectoryName(_outPath!);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                stream = owned = File.Create(_outPath!);
            }

            try
            {
                var pages = targets.Select(i => _maker.BuildPageSource(i)).ToArray();
                // 透传 Options.PdfTextAsPath：PdfRenderSource.TextAsPath 默认 true，
                // 不透传会导致用户显式设 false（嵌入子集字体 + 文字可提取）仍被强制转路径。
                var source = new PdfRenderSource(pages, TextAsPath: _maker.Options.PdfTextAsPath);
                _pdfBackend.RenderPdf(source, stream);
            }
            finally
            {
                owned?.Dispose();
            }
        }
        catch (Exception e) when (e is not GeneralConvertException)
        {
            throw new GeneralConvertException("PDF 转换异常", e);
        }
    }

    /// <summary>已生成的 PDF 文件路径（Export 后有效；输出到流时为 <c>null</c>）。</summary>
    public string? GetPdfFilePath() => _outPath;

    public void Dispose()
    {
        if (!_disposed)
        {
            _maker.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }
}
