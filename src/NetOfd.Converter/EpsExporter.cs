using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// OFD → 单页 EPS 导出器（对齐 Go RenderToEPS 的"单页"语义）。
/// <para>
/// 默认使用自研 <see cref="DefaultEpsBackend"/>（位图 EPS，跨平台零第三方依赖）；
/// 可注入自定义 <see cref="IEpsBackend"/> 替换输出实现。
/// </para>
/// </summary>
public class EpsExporter : IOfdExporter
{
    private readonly OfdSvgMaker _maker;
    private readonly IEpsBackend _backend;
    private readonly string? _outPath;
    private readonly Stream? _outStream;
    private bool _disposed;

    public EpsExporter(string ofdPath, string epsPath)
        : this(ofdPath, epsPath, null) { }

    public EpsExporter(string ofdPath, string epsPath, IEpsBackend? backend)
    {
        if (string.IsNullOrWhiteSpace(epsPath)) throw new ArgumentException("EPS 输出路径为空", nameof(epsPath));
        _outPath = Path.GetFullPath(epsPath);
        _maker = new OfdSvgMaker(ofdPath);
        _backend = backend ?? new DefaultEpsBackend();
    }

    public EpsExporter(Stream ofdInput, Stream epsOutput, IEpsBackend? backend = null)
    {
        _outStream = epsOutput ?? throw new ArgumentNullException(nameof(epsOutput));
        _maker = new OfdSvgMaker(ofdInput);
        _backend = backend ?? new DefaultEpsBackend();
    }

    /// <summary>使用自研矢量 EPS 后端（路径/文字轮廓/渐变原生 PS 输出，复杂页面自动回退位图 EPS）。</summary>
    public static EpsExporter CreateVector(string ofdPath, string epsPath)
        => new(ofdPath, epsPath, new VectorEpsBackend(new SkiaFontBackend()));

    /// <summary>使用纯托管字体后端导出矢量 EPS（不依赖 SkiaSharp 解析字形）。</summary>
    public static EpsExporter CreateManagedFonts(string ofdPath, string epsPath)
        => new(ofdPath, epsPath, new VectorEpsBackend(new ManagedFontBackend()));

    /// <summary>使用指定后端名创建导出器（"vector-eps" 走矢量后端；默认名走位图后端）。</summary>
    public static EpsExporter Create(string ofdPath, string epsPath, string backendName)
    {
        DefaultRenderBackends.RegisterVector();
        var backends = RenderBackendRegistry.Create(backendName);
        if (backends.Eps is null) throw new InvalidOperationException($"后端 {backendName} 未配置 Eps 能力");
        return new EpsExporter(ofdPath, epsPath, backends.Eps);
    }

    public int PageCount => _maker.PageCount;

    /// <summary>导出指定页（0 起）；EPS 为单页格式，省略索引时导出第 0 页，显式多页时抛异常。</summary>
    public void Export(params int[] indexes)
    {
        var targets = indexes is null || indexes.Length == 0 ? new[] { 0 } : indexes;
        if (targets.Length != 1)
            throw new GeneralConvertException("EPS 为单页格式，一次只能导出一页");
        try
        {
            Stream? owned = null;
            Stream stream;
            if (_outStream is not null) stream = _outStream;
            else
            {
                var dir = Path.GetDirectoryName(_outPath!);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                stream = owned = File.Create(_outPath!);
            }
            try
            {
                _backend.RenderEps(_maker.BuildSource(targets[0]), stream);
            }
            finally { owned?.Dispose(); }
        }
        catch (Exception e) when (e is not GeneralConvertException)
        {
            throw new GeneralConvertException("EPS 转换异常", e);
        }
    }

    public void Dispose()
    {
        if (!_disposed) { _maker.Dispose(); _disposed = true; }
        GC.SuppressFinalize(this);
    }
}
