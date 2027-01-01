using NetOfd.Core.Rendering;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Runtime.CompilerServices;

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
    private readonly string _sourceId;
    private readonly List<string> _generated = new();
    private bool _disposed;

    /// <summary>
    /// 并行导出模式：先串行预热共享文档的全部缓存，再由多个工作线程共享同一文档实例渲染与编码。
    /// <para>多核机器上可显著缩短大批量页面的导出耗时；<b>默认开启</b>（实测 intro.ofd 42 页
    /// @200DPI 51.5s → 17.9s，2.88×；逐像素与顺序导出完全一致）。设为 <c>false</c> 可退回顺序导出。
    /// 并行度受 <see cref="ParallelMemoryBudgetBytes"/>（默认 512MB）自动约束。</para>
    /// 仅在以<b>文件路径</b>构造时可用，流构造自动退化为顺序。
    /// </summary>
    public bool ParallelExport { get; set; } = true;

    /// <summary>
    /// 并行导出时的最大并行度（线程数上限）。<b>默认 0 = 自动</b>：由
    /// <see cref="ParallelMemoryBudgetBytes"/> 与单页位图/编码工作集估算后得出，
    /// 避免默认吃满核心导致大页内存暴涨（实测 12 线程导出 200DPI A4 峰值 1.1GB，
    /// 6 线程已收敛到 11.2s vs 11.4s）。需强制固定并发时设为正值。
    /// </summary>
    public int MaxParallelism { get; set; }

    /// <summary>
    /// 并行导出允许的总内存工作集预算（字节），默认 170MB。仅当
    /// <see cref="MaxParallelism"/> 为 0（自动）时生效：并行度 = clamp(预算 / 单页估算工作集, 1, 处理器数)。
    /// <para>并行阶段每页驻留 RasterBitmap + PNG 行滤波 raw/Deflate 状态 + 压缩输出/编码缓存，
    /// 实测峰值约为页像素字节的 5 倍；实测 intro（1209×907，42 页）8 路并行 2.5~2.9s / 208~251MB，
    /// 综合优于 6 路（2.6~3.0s / 228~312MB）与 12 路（2.6~3.5s / 375~492MB），故默认预算取 170MB。
    /// 设为 0 或负数表示不按内存约束（退化为 MaxParallelism / 处理器数）。</para>
    /// </summary>
    public long ParallelMemoryBudgetBytes { get; set; } = 170L * 1024 * 1024;

    /// <summary>
    /// 统一转换调度池（见 <see cref="ConversionPool"/>）。默认 <c>null</c> = 沿用本类自带的
    /// <see cref="ParallelMemoryBudgetBytes"/> 预算，不占用进程级账本（零行为变化）。
    /// <para>设置后，<see cref="ParallelExport"/> 的每页工作集通过池的 acquire/release 记账，
    /// 多个导出器共享同一池时总并行度与内存预算统一受控。</para>
    /// </summary>
    public ConversionPool? Pool { get; set; }

    /// <summary>
    /// 根据首页面尺寸与内存预算计算实际并行度（供 Export 与测试使用）。
    /// </summary>
    internal int EffectiveMaxParallelism(int firstPageIndex, int totalPages)
    {
        int cap = MaxParallelism > 0 ? MaxParallelism : Environment.ProcessorCount;
        if (totalPages <= 1) return 1;
        long budget = ParallelMemoryBudgetBytes;
        if (budget <= 0) return Math.Max(1, cap);
        long perPageWorking = EstimatePageWorkingBytes(firstPageIndex);
        if (perPageWorking <= 0) return Math.Max(1, cap);
        int byBudget = (int)Math.Clamp(budget / perPageWorking, 1, int.MaxValue);
        return Math.Max(1, Math.Min(cap, byBudget));
    }

    /// <summary>单页并行工作集估算（位图 BGRA + 滤波 raw/Deflate + 压缩输出/缓存 ≈ 5 份），供并行度与池记账共用。</summary>
    internal long EstimatePageWorkingBytes(int pageIndex)
    {
        var (wMm, hMm) = _maker.GetPageSize(pageIndex);
        double ppm = _opts.PPM;
        long bytesPerPage = (long)Math.Max(1, wMm * ppm) * (long)Math.Max(1, hMm * ppm) * 4; // BGRA
        return bytesPerPage <= 0 ? 0 : bytesPerPage * 5;
    }

    /// <summary>
    /// PNG 快速编码：使用单行 Up 行滤波 + Optimal 压缩（默认 <b>true</b>）。
    /// 原 5 滤波逐行选优占编码耗时 85%+，而体积与 Up 几乎持平；像素内容完全一致。
    /// 仅对 PNG 托管 RGBA 输出生效，TrueColor 与 JPEG 等格式忽略。
    /// </summary>
    public bool FastPng { get; set; } = true;

    /// <summary>
    /// PNG 行滤波策略（仅 FastPng 生效）。
    /// <para><see cref="PngFilterStrategy.Speed"/> = Up + Optimal（默认，体积与速度平衡）；
    /// <see cref="PngFilterStrategy.Default"/> = None + Optimal（最快，但部分文字页体积偏大 3-4×）。</para>
    /// </summary>
    public PngFilterStrategy PngFilter { get; set; } = PngFilterStrategy.Speed;

    /// <summary>
    /// PNG 颜色模式，默认 <see cref="PngColorMode.Rgba"/>（Skia 原生，最快）。
    /// <para>设为 <see cref="PngColorMode.TrueColor"/> 时，对<b>完全不透明</b>的页面使用纯托管
    /// 24 位真彩色编码（无 alpha、体积约小 40–60%）；检测到任何透明像素则自动回退 Rgba 路径。
    /// 该选项独立于 <see cref="FastPng"/>，对 PNG 输出始终生效。</para>
    /// </summary>
    public PngColorMode PngColor { get; set; } = PngColorMode.Rgba;

    // ── 对齐 Java CanvasImageExporter 的导出选项 ─────────────────────────

    /// <summary>JPG 编码质量（0.0–1.0，默认 0.92），越界钳制到边界。仅对 JPG 生效。</summary>
    public double JpegQuality
    {
        get => _jpegQuality;
        set => _jpegQuality = double.IsNaN(value) ? _jpegQuality : Math.Clamp(value, 0.0, 1.0);
    }
    private double _jpegQuality = 0.92;

    /// <summary>顺时针旋转角度，仅接受 0/90/180/270（负值按模归一化），其余值忽略并保持原值。</summary>
    public int Rotation
    {
        get => _rotation;
        set
        {
            int n = ((value % 360) + 360) % 360;
            if (n is 0 or 90 or 180 or 270) _rotation = n;
        }
    }
    private int _rotation;

    /// <summary>单页像素上限（宽×高），超过时抛 <see cref="InvalidDataException"/>；≤0 表示不限制。</summary>
    public long MaxPixels { get; set; }

    /// <summary>
    /// 文件名模式，含恰好一个整型占位符（如 <c>page-%02d</c>），扩展名自动追加。默认 <c>%d</c>。
    /// null/空白或占位符数量不为 1、含路径分隔符时抛 <see cref="ArgumentException"/>。
    /// getter 返回 Java 风格的原始模式（与 Java API 一致）；内部格式化时转换为 C# 复合格式串。
    /// </summary>
    public string FilenamePattern
    {
        get => _filenamePatternSource;
        set
        {
            _filenamePatternFormat = ValidateFilenamePattern(value);
            _filenamePatternSource = value!;
        }
    }
    private string _filenamePatternSource = "%d";
    private string _filenamePatternFormat = "{0}";

    /// <summary>文件名占位符取值基准，默认 <see cref="ImageIndexBase.Page"/>。</summary>
    public ImageIndexBase FilenameIndexBase { get; set; } = ImageIndexBase.Page;

    /// <summary>最近一次导出的尺寸与参数快照（对齐 Java getImageInfos）。</summary>
    public IReadOnlyList<ExportedImageInfo> ImageInfos => _imageInfos;
    private readonly List<ExportedImageInfo> _imageInfos = new();

    private static string ValidateFilenamePattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            throw new ArgumentException("文件名模式为空", nameof(pattern));
        int count = 0;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] != '%') continue;
            if (i + 1 < pattern.Length && pattern[i + 1] == '%') { i++; continue; }
            int j = i + 1;
            while (j < pattern.Length && (char.IsDigit(pattern[j]) || pattern[j] is '-' or '+' or ' ')) j++;
            if (j < pattern.Length && pattern[j] == 'd') { count++; i = j; }
        }
        if (count != 1)
            throw new ArgumentException($"文件名模式「{pattern}」必须恰好包含一个整型占位符 %d", nameof(pattern));
        // Java String.format 的 %d/%02d/%-5d 语法与 C# string.Format 不同：
        // 转成 C# 复合格式 {0} / {0:00} / {0,-5}，再用 string.Format 生成样例做路径校验。
        string csPattern = System.Text.RegularExpressions.Regex.Replace(
            pattern, "%([-+ 0]*)(\\d*)d",
            m =>
            {
                string flags = m.Groups[1].Value, width = m.Groups[2].Value;
                if (width.Length == 0) return "{0}";
                // Java '0' 是补零标志：%02d -> 格式串 "00"；其余标志（-/ + 空格）是 .NET 对齐/符号说明。
                string fmt = flags.Contains('0') ? new string('0', int.Parse(width)) : width;
                string align = flags.Replace("0", "");
                return align.Length > 0 ? "{0," + align + ":" + fmt + "}" : "{0:" + fmt + "}";
            });
        string sample;
        try { sample = string.Format(System.Globalization.CultureInfo.InvariantCulture, csPattern, 0); }
        catch (FormatException ex) { throw new ArgumentException($"文件名模式「{pattern}」格式非法", nameof(pattern), ex); }
        if (sample.Contains('/') || sample.Contains('\\'))
            throw new ArgumentException("文件名模式不能包含路径分隔符", nameof(pattern));
        return csPattern;
    }

    /// <summary>按占位符基准生成文件名（不含扩展名）。</summary>
    private string MakeFileName(int pageIndex, int sequence)
    {
        int value = FilenameIndexBase == ImageIndexBase.Sequence ? sequence : pageIndex;
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, _filenamePatternFormat, value);
    }


    /// <summary>顺时针 90/180/270 旋转 RasterBitmap；0 返回原对象。</summary>
    private static RasterBitmap RotateRaster(RasterBitmap src, int degree)
    {
        if (degree == 0) return src;
        bool swap = degree is 90 or 270;
        var dst = new RasterBitmap(swap ? src.Height : src.Width, swap ? src.Width : src.Height);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
            {
                int si = (y * src.Width + x) * 4;
                int dx = degree switch
                {
                    90 => src.Height - 1 - y,
                    180 => src.Width - 1 - x,
                    270 => y,
                    _ => x
                };
                int dy = degree switch
                {
                    90 => x,
                    180 => src.Height - 1 - y,
                    270 => src.Width - 1 - x,
                    _ => y
                };
                int di = (dy * dst.Width + dx) * 4;
                Buffer.BlockCopy(src.Pixels, si, dst.Pixels, di, 4);
            }
        return dst;
    }

    private (int Width, int Height) RotatedSize((double MmW, double MmH) size)
    {
        int w = (int)Math.Max(1, size.MmW * _opts.PPM);
        int h = (int)Math.Max(1, size.MmH * _opts.PPM);
        return Rotation is 90 or 270 ? (h, w) : (w, h);
    }

    private void CheckPixelLimit(int width, int height, int pageIndex)
    {
        if (MaxPixels <= 0) return;
        long pixels = (long)width * height;
        if (pixels > MaxPixels)
            throw new InvalidDataException(
                $"第 {pageIndex} 页输出 {width}×{height} = {pixels} 像素，超过上限 {MaxPixels}（MaxPixels）");
    }

    /// <summary>
    /// 已编码页面字节缓存（对齐 ofdgo render_cache 的"缓存最终产物"策略）。
    /// 命中后整页渲染 + 编码全部跳过，直接写文件；同一文档重复导出时收益最大（历史实测次轮约 20×）。
    /// <para>
    /// 默认随 <see cref="CachePolicy"/> 自动使用进程级共享缓存 <see cref="EncodedPageCache.Shared"/>；
    /// 赋值为其他实例可自定义预算/隔离域，显式赋 <c>null</c> 则停用单个导出器的编码缓存
    /// （或设 <see cref="CachePolicy.EncodedCacheEnabled"/>=false 全局关闭）。
    /// 缓存键包含文档身份 + 页码 + 全部影响字节的导出参数，跨文档不会串味。
    /// </para>
    /// </summary>
    public EncodedPageCache? EncodedCache
    {
        get => _encodedCacheSet ? _encodedCache : (CachePolicy.EncodedCacheEnabled ? EncodedPageCache.Shared : null);
        set { _encodedCache = value; _encodedCacheSet = true; }
    }
    private EncodedPageCache? _encodedCache;
    private bool _encodedCacheSet;

    /// <summary>统一缓存策略，默认 <see cref="NetOfd.Converter.CachePolicy.Default"/>（编码缓存开）。</summary>
    public CachePolicy CachePolicy { get; set; } = CachePolicy.Default;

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
        _sourceId = MakeSourceId(ofdPath);
    }

    /// <summary>
    /// 缓存键中的源文档身份：文件路径（绝对化）+ 长度 + MTime UtcTicks 派生。
    /// <para>文件不存在时退化为路径本身；流构造无法提供身份，用 Stream 的 identity hash，
    /// 因此同一 Stream 不同 ImageExporter 实例仍能共享缓存，不同 Stream 互不串味。</para>
    /// </summary>
    private static string MakeSourceId(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var fi = new FileInfo(full);
            return fi.Exists
                ? $"{full}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"
                : full;
        }
        catch { return path; }
    }

    private static string MakeSourceId(Stream stream)
    {
        try { return $"stream:{RuntimeHelpers.GetHashCode(stream)}"; }
        catch { return "stream:unknown"; }
    }

    /// <summary>从流构造导出器（缓存键以 Stream 实例身份区分）。</summary>
    public ImageExporter(Stream ofdInput, string outDir, string imageType = "png", double ppm = 15)
    {
        _maker = new OfdImageMaker(ofdInput);
        _outDir = outDir;
        _imageType = NormalizeType(imageType);
        _opts = new ConverterOptions { PPM = ppm };
        _sourceId = MakeSourceId(ofdInput);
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

        _imageInfos.Clear();
        var result = ParallelExport && list.Length > 1
            ? ExportParallel(list)
            : ExportSequential(list);

        _generated.AddRange(result);
        return result;
    }

    private List<string> ExportSequential(int[] list)
    {
        var result = new List<string>();
        for (int seq = 0; seq < list.Length; seq++)
        {
            int idx = list[seq];
            string path = Path.Combine(_outDir, MakeFileName(idx, seq) + "." + _imageType);
            // 缓存命中：整页渲染 + 编码全部跳过（尺寸信息从缓存键不含的位图元数据无法取得，用 maker 页面尺寸）
            if (TryCachedBytes(idx) is { } cached)
            {
                File.WriteAllBytes(path, cached);
                result.Add(path);
                var (cw, ch) = RotatedSize(_maker.GetPageSize(idx));
                _imageInfos.Add(new ExportedImageInfo(idx, path, cw, ch, _imageType, Rotation, _opts.PPM, MaxPixels));
                continue;
            }
            var bitmap = _maker.MakePage(idx, _opts);
            if (bitmap is null) continue;

            try
            {
                CheckPixelLimit(bitmap.Width, bitmap.Height, idx);
                var raster = bitmap;
                using var target = RotateRaster(raster, Rotation);
                File.WriteAllBytes(path, EncodeAndCache(target, idx));
                result.Add(path);
                _imageInfos.Add(new ExportedImageInfo(idx, path, target.Width, target.Height, _imageType, Rotation, _opts.PPM, MaxPixels));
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
        var infos = new ConcurrentDictionary<int, ExportedImageInfo>();
        var errors = new ConcurrentQueue<Exception>();
        // 池开启时：并行度由池统一裁决（不再用本类预算，避免双重限额导致饥饿）；
        // 未开池时：保留原 SemaphoreSlim + 本类预算逻辑，字节/行为不变。
        var pool = Pool;
        // 池模式的 semaphore 上限取池并行度（与池裁决一致，不形成更低的人为瓶颈）；
        // 未开池时用本类预算算出的并行度。
        using var semaphore = new SemaphoreSlim(pool is null ? parallel : pool.Parallelism);
        long workBytes = pool is null ? 0 : EstimatePageWorkingBytes(list[0]);
        var tasks = list.Select((idx, seq) => Task.Run(() =>
        {
            try
            {
                semaphore.Wait();
                // 池按页工作集记账，acquire 内部等待预算/并行度；dispose 保证一次归还。
                using var lease = pool?.AcquireImage(workBytes);
                try
                {
                    string path = Path.Combine(_outDir, MakeFileName(idx, seq) + "." + _imageType);
                    // 缓存命中：整页渲染 + 编码全部跳过
                    if (TryCachedBytes(idx) is { } cached)
                    {
                        File.WriteAllBytes(path, cached);
                        results[idx] = path;
                        var (cw, ch) = RotatedSize(_maker.GetPageSize(idx));
                        infos[idx] = new ExportedImageInfo(idx, path, cw, ch, _imageType, Rotation, _opts.PPM, MaxPixels);
                        return;
                    }
                    // 共享预热完成的渲染器：reader 与注释列表均已填充，并行阶段所有访问只读。
                    using var bitmap = _maker.MakePage(idx, _opts);
                    if (bitmap is null) return;
                    CheckPixelLimit(bitmap.Width, bitmap.Height, idx);
                    var raster = bitmap;
                    using var target = RotateRaster(raster, Rotation);
                    File.WriteAllBytes(path, EncodeAndCache(target, idx));
                    results[idx] = path;
                    infos[idx] = new ExportedImageInfo(idx, path, target.Width, target.Height, _imageType, Rotation, _opts.PPM, MaxPixels);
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

        _imageInfos.AddRange(list.Where(infos.ContainsKey).Select(idx => infos[idx]));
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

    /// <summary>编码缓存键：源文档身份 + 页码 + 所有影响最终文件字节的参数。</summary>
    private EncodedPageKey CacheKey(int idx) => new(
        _sourceId,
        idx, _imageType, _opts.PPM, FastPng, PngFilter, PngColor,
        _opts.PdfTextAsPath, _opts.SvgTextAsPath, _opts.SvgImagePassthrough,
        _opts.TextSizeScale, _opts.Background.ToArgb(), _opts.AntiAlias,
        _opts.ReuseTemplatePicture, Rotation, JpegQuality,
        _opts.ClearStampBackground, _opts.StampBackgroundGrayThreshold);

    private byte[]? TryCachedBytes(int idx)
        => EncodedCache?.TryGet(CacheKey(idx));

    /// <summary>
    /// PNG/JPEG 走纯托管编码器（SkiaSharp 零依赖）；bmp/gif/webp 暂保留 Skia 回退。
    /// </summary>
    private byte[] EncodeAndCache(RasterBitmap bitmap, int idx)
    {
        string type = _imageType;
        byte[] encoded;
        if (type == "png")
        {
            // 纯托管 24 位真彩色：无 alpha 通道、体积更小，跨平台零 native 依赖。
            // 仅在整页不透明时启用，否则回退 RGBA8 托管编码以保留透明信息。
            if (PngColor == PngColorMode.TrueColor && TrueColorPngEncoder.IsOpaque(bitmap))
                encoded = TrueColorPngEncoder.Encode(bitmap);
            else
            {
                var pngOpts = !FastPng
                    ? Core.Imaging.PngEncodeOptions.Default
                    : PngFilter == PngFilterStrategy.Default
                        ? new Core.Imaging.PngEncodeOptions
                          { Filter = Core.Imaging.PngRowFilter.None, Compression = CompressionLevel.Optimal }
                        : Core.Imaging.PngEncodeOptions.Fast;
                encoded = Core.Imaging.ManagedPngEncoder.Encode(bitmap, pngOpts);
            }
        }
        else if (type == "jpg")
        {
            encoded = ManagedJpegEncoder.Encode(bitmap, JpegQuality);
        }
        else if (type == "bmp")
        {
            encoded = ManagedBmpEncoder.Encode(bitmap);
        }
        else if (type == "gif")
        {
            encoded = ManagedGifEncoder.Encode(bitmap);
        }
        else
        {
            // webp：纯托管 VP8L 无损编码器（零 SkiaSharp），逐像素与输入完全一致。
            encoded = ManagedWebpEncoder.Encode(bitmap);
        }
        // 写入元数据（仅改元数据、不动像素）：PNG pHYs + Software tEXt；JPEG JFIF APP0
        byte[] withMeta = ImageMetadata.WithDpi(encoded, type, _opts.PPM);
        if (type == "png")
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

}
