using SkiaSharp;
using System.Collections.Concurrent;
using System.IO.Compression;

namespace NetOfd.Converter;

/// <summary>PNG 颜色模式（图像导出 FastPng 路径）。</summary>
public enum PngColorMode
{
    /// <summary>Skia RGBA8 编码（默认，最快；含 alpha 通道）。</summary>
    Rgba,
    /// <summary>
    /// 纯托管 24 位真彩色（color type 2，无 alpha），体积比 RGBA8 小 40–60%，
    /// 跨平台零 native 依赖；仅当整页不透明时生效，否则自动回退 Rgba。编码约慢 2×。
    /// 对齐 Java TYPE_INT_RGB + ImageIO.write 与 ofdgo KnownOpaque。
    /// </summary>
    TrueColor,
}

/// <summary>PNG 行滤波策略（图像导出 FastPng 路径）。</summary>
public enum PngFilterStrategy
{
    /// <summary>NoFilters + level1：原 FastPng 行为，输出字节不变。</summary>
    Default,
    /// <summary>Sub|Up + level3：编码约快 1.6×，像素完全一致，体积约 +16%（照片页更多）。</summary>
    Speed,
}

/// <summary>
/// OFD → 图像 导出器（对应 Java ofdrw-converter 的 ImageExporter）。
/// <para>
/// 用法：
/// <code>
/// using var exporter = new ImageExporter("input.ofd", "out_images");
/// var paths = exporter.Export();   // 导出全部页为 0.png, 1.png ...
/// // 或仅导出部分页：exporter.Export(0, 2);
/// </code>
/// </para>
/// </summary>
public class ImageExporter : IDisposable
{
    private readonly OfdImageMaker _maker;
    private readonly string _outDir;
    private readonly string _imageType;
    private readonly ConverterOptions _opts;
    private readonly string? _ofdPath;
    private readonly List<string> _generated = new();
    private bool _disposed;

    /// <summary>
    /// 并行导出模式：先串行预热共享文档的全部缓存，再由多个工作线程共享同一文档实例渲染与编码。
    /// <para>多核机器上可显著缩短大批量页面的导出耗时（瓶颈为图像编码，可跨页并行）；
    /// 代价是峰值内存约为 单页位图 × 并行度。仅在以<b>文件路径</b>构造时可用。</para>
    /// </summary>
    public bool ParallelExport { get; set; }

    /// <summary>
    /// 并行导出时的最大并行度（线程数上限）。<b>默认 0 = 自动</b>：由
    /// <see cref="ParallelMemoryBudgetBytes"/> 与单页位图/编码工作集估算后得出，
    /// 避免默认吃满核心导致大页内存暴涨（实测 12 线程导出 200DPI A4 峰值 1.1GB，
    /// 6 线程已收敛到 11.2s vs 11.4s）。需强制固定并发时设为正值。
    /// </summary>
    public int MaxParallelism { get; set; }

    /// <summary>
    /// 并行导出允许的总内存工作集预算（字节），默认 512MB。仅当
    /// <see cref="MaxParallelism"/> 为 0（自动）时生效：并行度 = clamp(预算 / 单页估算工作集, 1, 处理器数)。
    /// <para>并行阶段每页驻留一份 SKBitmap + PNG 编码缓冲，估算按页像素字节 ×2；
    /// 设为 0 或负数表示不按内存约束（退化为 MaxParallelism / 处理器数）。</para>
    /// </summary>
    public long ParallelMemoryBudgetBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// 根据首页面尺寸与内存预算计算实际并行度（供 Export 与测试使用）。
    /// </summary>
    internal int EffectiveMaxParallelism(int firstPageIndex, int totalPages)
    {
        int cap = MaxParallelism > 0 ? MaxParallelism : Environment.ProcessorCount;
        if (totalPages <= 1) return 1;
        long budget = ParallelMemoryBudgetBytes;
        if (budget <= 0) return Math.Max(1, cap);
        var (wMm, hMm) = _maker.GetPageSize(firstPageIndex);
        double ppm = _opts.PPM;
        long bytesPerPage = (long)Math.Max(1, wMm * ppm) * (long)Math.Max(1, hMm * ppm) * 4; // BGRA
        if (bytesPerPage <= 0) return Math.Max(1, cap);
        // 每页按位图 + 编码缓冲约 2 份工作集估算
        long perPageWorking = bytesPerPage * 2;
        int byBudget = (int)Math.Clamp(budget / perPageWorking, 1, int.MaxValue);
        return Math.Max(1, Math.Min(cap, byBudget));
    }

    /// <summary>
    /// PNG 快速编码：使用行滤波 + 较低压缩级别加速（默认 SubUp/level3，见 <see cref="PngFilter"/>）。
    /// 像素内容完全一致，仅压缩策略不同。仅对 PNG 输出生效，其他格式忽略。
    /// </summary>
    public bool FastPng { get; set; }

    /// <summary>
    /// PNG 行滤波策略（仅 FastPng 生效）。
    /// <para><see cref="PngFilterStrategy.Default"/> = NoFilters + level1（原行为，字节不变）；
    /// <see cref="PngFilterStrategy.Speed"/> = Sub|Up + level3 —— 实测 200DPI A4 页编码 707ms→387ms（1.6× 提速），
    /// 像素<b>逐像素完全一致</b>；文字页体积略小、照片页涨 24–34%，总体积约 +16%。</para>
    /// </summary>
    public PngFilterStrategy PngFilter { get; set; } = PngFilterStrategy.Speed;

    /// <summary>
    /// PNG 颜色模式，默认 <see cref="PngColorMode.Rgba"/>（Skia 原生，最快）。
    /// <para>设为 <see cref="PngColorMode.TrueColor"/> 时，对<b>完全不透明</b>的页面使用纯托管
    /// 24 位真彩色编码（无 alpha、体积约小 40–60%）；检测到任何透明像素则自动回退 Rgba 路径。
    /// 该选项独立于 <see cref="FastPng"/>，对 PNG 输出始终生效。</para>
    /// </summary>
    public PngColorMode PngColor { get; set; } = PngColorMode.Rgba;

    /// <summary>
    /// 已编码页面字节缓存（可选，对齐 ofdgo render_cache 的"缓存最终产物"策略）。
    /// 命中后整页渲染 + 编码全部跳过，直接写文件；同一文档按不同参数重复导出时收益最大。
    /// <para>默认 null（不缓存）。缓存实例可跨 ImageExporter 共享（key 含全部影响字节的参数）。</para>
    /// </summary>
    public EncodedPageCache? EncodedCache { get; set; }

    /// <summary>
    /// 从文件路径创建导出器。
    /// </summary>
    /// <param name="ofdPath">OFD 文件路径</param>
    /// <param name="outDir">图像输出目录</param>
    /// <param name="imageType">图像格式（png/jpg/bmp/gif/webp），默认 png</param>
    /// <param name="ppm">像素/毫米，默认 15</param>
    public ImageExporter(string ofdPath, string outDir, string imageType = "png", double ppm = 15)
    {
        _maker = new OfdImageMaker(ofdPath);
        _outDir = outDir;
        _imageType = NormalizeType(imageType);
        _opts = new ConverterOptions { PPM = ppm };
        _ofdPath = ofdPath;
    }

    /// <summary>从流创建导出器。</summary>
    public ImageExporter(Stream ofdInput, string outDir, string imageType = "png", double ppm = 15)
    {
        _maker = new OfdImageMaker(ofdInput);
        _outDir = outDir;
        _imageType = NormalizeType(imageType);
        _opts = new ConverterOptions { PPM = ppm };
    }

    /// <summary>文档总页数</summary>
    public int PageCount => _maker.PageCount;

    /// <summary>设置像素/毫米（Pixels Per Millimeter）。</summary>
    public void SetPPM(double ppm) => _opts.PPM = ppm;

    /// <summary>按 DPI 设置清晰度（dpi ≈ ppm * 254 / 10）。</summary>
    public void SetDPI(int dpi) => _opts.PPM = dpi * 0.01 / 0.254;

    /// <summary>
    /// 导出指定页为图像文件。不传参数则导出全部页。
    /// 文件名形如 <c>0.png</c>、<c>1.png</c>（索引为原文档页码）。
    /// </summary>
    /// <param name="indexes">要导出的页码（0-based），可乱序、可重复；为空表示全部</param>
    /// <returns>生成的图像文件路径列表</returns>
    public List<string> Export(params int[] indexes)
    {
        Directory.CreateDirectory(_outDir);
        var list = (indexes is { Length: > 0 })
            ? indexes
            : Enumerable.Range(0, _maker.PageCount).ToArray();

        var result = ParallelExport && list.Length > 1
            ? ExportParallel(list)
            : ExportSequential(list);

        _generated.AddRange(result);
        return result;
    }

    private List<string> ExportSequential(int[] list)
    {
        var result = new List<string>();
        foreach (var idx in list)
        {
            string path = Path.Combine(_outDir, $"{idx}.{_imageType}");
            // 缓存命中：整页渲染 + 编码全部跳过
            if (TryCachedBytes(idx) is { } cached)
            {
                File.WriteAllBytes(path, cached);
                result.Add(path);
                continue;
            }
            var bitmap = _maker.MakePage(idx, _opts);
            if (bitmap is null) continue;

            try
            {
                File.WriteAllBytes(path, EncodeAndCache(bitmap, idx));
                result.Add(path);
            }
            finally
            {
                bitmap.Dispose();
            }
        }
        return result;
    }

    private List<string> ExportParallel(int[] list)
    {
        if (_ofdPath is null)
            throw new InvalidOperationException(
                "并行导出仅支持以文件路径构造的 ImageExporter（流构造请先落盘）");

        // 串行预热共享文档的全部懒加载缓存（容器 XML/目录、资源映射、注释、印章、资源路径）。
        // 预热完成后并行阶段只剩只读访问，可安全共享同一个 OFDReader，
        // 避免每页重新解压/解析文档（大文档上该开销占 58% 以上）。
        _maker.Prewarm(list);

        // 内存预算约束的实际并行度（MaxParallelism=0 自动时按页面工作集估算）
        int parallel = EffectiveMaxParallelism(list[0], list.Length);
        var results = new ConcurrentDictionary<int, string>();
        var errors = new ConcurrentQueue<Exception>();
        using var semaphore = new SemaphoreSlim(parallel);
        var tasks = list.Select(idx => Task.Run(() =>
        {
            try
            {
                semaphore.Wait();
                try
                {
                    string path = Path.Combine(_outDir, $"{idx}.{_imageType}");
                    // 缓存命中：整页渲染 + 编码全部跳过
                    if (TryCachedBytes(idx) is { } cached)
                    {
                        File.WriteAllBytes(path, cached);
                        results[idx] = path;
                        return;
                    }
                    // 共享预热完成的渲染器：reader 与注释列表均已填充，并行阶段所有访问只读。
                    using var bitmap = _maker.MakePage(idx, _opts);
                    if (bitmap is null) return;
                    File.WriteAllBytes(path, EncodeAndCache(bitmap, idx));
                    results[idx] = path;
                }
                finally
                {
                    semaphore.Release();
                }
            }
            catch (Exception ex)
            {
                errors.Enqueue(ex);
            }
        })).ToArray();

        Task.WaitAll(tasks);
        if (!errors.IsEmpty)
            throw new AggregateException("并行导出部分页面失败", errors);

        return list.Where(results.ContainsKey).Select(idx => results[idx]).ToList();
    }

    /// <summary>已生成的图像文件路径。</summary>
    public List<string> GetImagePaths() => new(_generated);

    public void Close() => Dispose();

    public void Dispose()
    {
        if (!_disposed)
        {
            _maker.Dispose();
            _disposed = true;
        }
        GC.SuppressFinalize(this);
    }

    /// <summary>编码缓存键（含所有影响最终字节的参数）。</summary>
    private EncodedPageKey CacheKey(int idx) => new(
        idx, _imageType, _opts.PPM, FastPng, PngFilter, PngColor,
        _opts.PdfTextAsPath, _opts.SvgTextAsPath, _opts.SvgImagePassthrough);

    private byte[]? TryCachedBytes(int idx)
        => EncodedCache?.TryGet(CacheKey(idx));

    private byte[] EncodeAndCache(SKBitmap bitmap, int idx)
    {
        var format = ToImageFormat(_imageType);
        byte[] encoded;
        if (format == SKEncodedImageFormat.Png && PngColor == PngColorMode.TrueColor
            && TrueColorPngEncoder.IsOpaque(bitmap))
        {
            // 纯托管 24 位真彩色：无 alpha 通道、体积更小，跨平台零 native 依赖。
            // 仅在整页不透明时启用，否则回退下方 Skia 路径以保留透明信息。
            encoded = TrueColorPngEncoder.Encode(bitmap);
        }
        else if (format == SKEncodedImageFormat.Png && FastPng)
        {
            using var pix = bitmap.PeekPixels();
            var pngOpts = PngFilter == PngFilterStrategy.Speed
                ? new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub | SKPngEncoderFilterFlags.Up, 3)
                : new SKPngEncoderOptions(SKPngEncoderFilterFlags.NoFilters, 1);
            using var data = pix.Encode(pngOpts);
            if (data is null) throw new InvalidOperationException("图像编码失败");
            encoded = data.ToArray();
        }
        else
        {
            using var image = SKImage.FromBitmap(bitmap);
            using var data2 = image.Encode(format, 100);
            if (data2 is null) throw new InvalidOperationException("图像编码失败");
            encoded = data2.ToArray();
        }
        // 写入元数据（仅改元数据、不动像素）：PNG pHYs + Software tEXt；JPEG JFIF APP0
        byte[] withMeta = ImageMetadata.WithDpi(encoded, format, _opts.PPM);
        if (format == SKEncodedImageFormat.Png)
            withMeta = ImageMetadata.WithSoftwareTag(withMeta, "NetOfd/1.x (ofdrw-net port)");
        EncodedCache?.Put(CacheKey(idx), withMeta);
        return withMeta;
    }

    private static string NormalizeType(string type)
    {
        type = (type ?? "png").Trim().ToLowerInvariant();
        return type switch
        {
            "jpg" or "jpeg" => "jpg",
            "bmp" => "bmp",
            "gif" => "gif",
            "webp" => "webp",
            _ => "png",
        };
    }

    private static SKEncodedImageFormat ToImageFormat(string type) => type switch
    {
        "jpg" => SKEncodedImageFormat.Jpeg,
        "bmp" => SKEncodedImageFormat.Bmp,
        "gif" => SKEncodedImageFormat.Gif,
        "webp" => SKEncodedImageFormat.Webp,
        _ => SKEncodedImageFormat.Png,
    };
}
