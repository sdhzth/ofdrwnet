namespace NetOfd.Layout.Edit;

/// <summary>输出压缩模式：原始（不改内容）/ 无损 / 有损。对齐 ofdgo CompressionMode。</summary>
public enum OfdCompressionMode
{
    /// <summary>沿用现有写出策略（ZIP 默认级别、图片字节原样）。</summary>
    Unchanged,
    /// <summary>无损：图片字节原样保留（不重编码、不降采），仅 ZIP 使用最高压缩；不引入任何额外损失。</summary>
    Lossless,
    /// <summary>有损：JPEG 质量 + 可选 MaxDPI 降采 + ZIP 最高压缩；不栅格化文字/矢量。</summary>
    Lossy,
}

/// <summary>有损压缩预设（轻/中/强），决定默认 Quality 与 MaxDPI。对齐 ofdgo CompressionLevel。</summary>
public enum CompressionPreset
{
    Light,
    Medium,
    Strong,
}

/// <summary>
/// OFD 写出压缩选项：在 <see cref="OfdEditSession.Save()"/> 落盘时对包内图片与 ZIP 做优化。
/// 对齐 Go ofdgo 的 <c>CompressionOptions</c>（Mode / Level / Quality / MaxDPI）。
/// <para>文字与矢量图形<b>不栅格化</b>——只处理包内图片资源（Extensions 中的 jpeg/jpg/png/bmp/webp）。</para>
/// <para>图片降采只降低内嵌位图像素密度，页面 Boundary 不变，因此版式不受影响；渲染时按 Boundary 缩放绘制。</para>
/// </summary>
public sealed class CompressionOptions
{
    private int _quality, _maxDpi;

    /// <summary>压缩模式，默认 <see cref="OfdCompressionMode.Unchanged"/>（行为字节不变）。</summary>
    public OfdCompressionMode Mode { get; set; } = OfdCompressionMode.Unchanged;

    /// <summary>有损预设，默认 <see cref="CompressionPreset.Light"/>（质量 85、不降采）。</summary>
    public CompressionPreset Level { get; set; } = CompressionPreset.Light;

    /// <summary>JPEG 编码质量 1-100；0 表示按 <see cref="Level"/> 取默认（Light=85 / Medium=60 / Strong=40）。</summary>
    public int Quality
    {
        get => _quality > 0 ? _quality : Level switch
        {
            CompressionPreset.Medium => 60,
            CompressionPreset.Strong => 40,
            _ => 85,
        };
        set => _quality = value < 0 ? 0 : value;
    }

    /// <summary>图片降采样目标 DPI；0 表示按 <see cref="Level"/> 取默认（Light 不限 / Medium=150 / Strong=96）。</summary>
    public int MaxDpi
    {
        get => _maxDpi > 0 ? _maxDpi : Level switch
        {
            CompressionPreset.Medium => 150,
            CompressionPreset.Strong => 96,
            _ => 0,
        };
        set => _maxDpi = value < 0 ? 0 : value;
    }

    /// <summary>ZIP 条目压缩级别；默认 Optimal。Unchanged 模式忽略此项。</summary>
    public System.IO.Compression.CompressionLevel ZipLevel { get; set; }
        = System.IO.Compression.CompressionLevel.Optimal;

    internal static CompressionOptions Unchanged { get; } = new();
}
