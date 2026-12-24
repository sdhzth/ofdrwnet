using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管 PDF 后端（零 SkiaSharp）：基于自研 <see cref="NativePdfExporter"/> / NetOfd.PdfWriter。
/// <para>从 <see cref="PdfRenderSource.Context"/> 取得 OFDReader，按页对象引用映射回页码，
/// 保持与 <see cref="DefaultPdfBackend"/> 相同的页序与子集语义。</para>
/// </summary>
public sealed class NativePdfBackend : IPdfBackend
{
    public string Name => RenderBackendNames.Default;

    private readonly OfdPdfMaker? _maker;

    public NativePdfBackend() { }
    public NativePdfBackend(OfdPdfMaker maker) => _maker = maker ?? throw new ArgumentNullException(nameof(maker));

    public void RenderPdf(PdfRenderSource source, Stream output, IProgress<int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);

        OFDReader? reader = source.Context as OFDReader ?? _maker?.Reader;
        if (reader is null)
            throw new ArgumentException("托管 PDF 后端需要 Context 提供 OFDReader，或构造时传入 OfdPdfMaker", nameof(source));

        int[] indexes;
        if (source.Pages.Count == 0)
            indexes = Array.Empty<int>();
        else
        {
            // 按引用同一性把页对象映射回读者页码；无法映射时退化为顺序取前 N 页。
            var wanted = source.Pages.Select(p => p.Page).ToArray();
            var map = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < reader.GetPageCount(); i++)
            {
                var page = reader.GetPage(i);
                if (page is not null && !map.ContainsKey(page)) map[page] = i;
            }
            var list = new List<int>(wanted.Length);
            bool allMapped = true;
            foreach (var p in wanted)
            {
                if (p is not null && map.TryGetValue(p, out int idx)) list.Add(idx);
                else { allMapped = false; break; }
            }
            indexes = allMapped ? list.ToArray() : Enumerable.Range(0, source.Pages.Count).ToArray();
        }

        using var exporter = new NativePdfExporter(reader);
        bool textAsPath = source.TextAsPath || (_maker?.Options.PdfTextAsPath ?? false);
        exporter.Options.PdfTextAsPath = textAsPath;
        exporter.Export(output, indexes);
        progress?.Report(source.Pages.Count);
    }
}
