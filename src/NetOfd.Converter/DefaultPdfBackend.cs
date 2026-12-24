using System.IO;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 内置 PDF 后端：委托纯托管 <see cref="NativePdfBackend"/>（自研 NetOfd.PdfWriter，零 SkiaSharp）。
/// 默认注册于 <see cref="RenderBackendNames.Default"/>。
/// </summary>
public sealed class DefaultPdfBackend : IPdfBackend
{
    private readonly NativePdfBackend _inner = new();

    public string Name => RenderBackendNames.Default;

    public void RenderPdf(PdfRenderSource source, Stream output, IProgress<int>? progress = null)
        => _inner.RenderPdf(source, output, progress);
}
