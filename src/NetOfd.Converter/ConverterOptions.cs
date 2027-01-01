using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// OFD 转图像的可选配置。
/// 对应 Java: org.ofdrw.converter.Config
/// </summary>
public class ConverterOptions
{
    /// <summary>
    /// 像素/毫米 (Pixels Per Millimeter)。默认 15，约等于 380 DPI。
    /// 等价于 Java ImageExporter 的默认 ppm=15。
    /// </summary>
    public double PPM { get; set; } = 15;

    /// <summary>
    /// 文字 Size 的缩放系数。
    /// <para>
    /// 本移植版写入器（NetOfd.Layout）将 TextObject 的 Size 字段直接以
    /// <b>毫米</b> 为单位写入（与 Java 版约定一致，但不同于 OFD 标准的“磅”）。
    /// 因此默认 1.0 表示“直接使用文件中的 Size 值（视为 mm）”。
    /// </para>
    /// <para>
    /// 若需要渲染标准合规 OFD（Size 单位为磅），请设为 25.4 / 72 ≈ 0.353，
    /// 将磅转换为毫米。
    /// </para>
    /// </summary>
    public double TextSizeScale { get; set; } = 1.0;

    /// <summary>页面背景色，默认白色。</summary>
    public RasterColor Background { get; set; } = new(255, 255, 255, 255);

    /// <summary>是否抗锯齿，默认 true。</summary>
    public bool AntiAlias { get; set; } = true;

    /// <summary>
    /// SVG 输出时文本是否转为字形轮廓路径。默认 <c>true</c>。
    /// <para>
    /// <c>true</c>（推荐）：字形以内嵌轮廓 <c>&lt;path&gt;</c> 输出。视觉与光栅渲染完全一致、
    /// 跨机器不依赖查看端字体（旧 <c>&lt;text&gt;</c> 方式在未装楷体/宋体的环境会退化为替代字体），
    /// 且绕开 SKSvgCanvas 每次 DrawText 调用 ~6-15ms 的固定序列化开销（SVG 导出快一个数量级）；
    /// 代价是文件体积增大且文字不可选中复制。
    /// </para>
    /// <para>
    /// <c>false</c>：保持旧的 <c>&lt;text&gt;</c> 元素（文字可选中、文件小），性能与旧版一致。
    /// </para>
    /// </summary>
    public bool SvgTextAsPath { get; set; } = true;

    /// <summary>
    /// PDF 输出时文字是否转为字形轮廓路径。默认 <c>false</c>（嵌入按用字子集化的 TrueType 字体 + ToUnicode）。
    /// <para>
    /// <c>false</c>（默认）：文字可选中/可检索；纯托管 PDF 写出器按实际用字子集化字体，
    /// 实测 5 样本：intro 9.39MB→7.62MB、999 428KB→327KB、intro 耗时 2943→947ms
    /// （仅极小文档因字体对象开销略增，如 hello 5.9KB→55KB）。
    /// </para>
    /// <para>
    /// <c>true</c>：字形展开为矢量路径（不嵌入字体、不可提取文字），
    /// 与旧 Skia 默认行为一致；适合不接受任何字体依赖、只追求逐轮廓一致的场景。
    /// </para>
    /// </summary>
    public bool PdfTextAsPath { get; set; } = false;

    /// <summary>
    /// PDF 输出时是否复用模板层。默认 <c>true</c>。
    /// <para>
    /// 当多页引用<b>同一模板页</b>（抬头、表格框线、二维码区）时，首次直接绘制、
    /// 第二次起录制为矢量命令序列并回放，省去重复的图元解析与绘制。
    /// 非共享模板不付出录制成本。含 <c>ImageObject</c>/<c>CompositeObject</c> 的模板
    /// 自动回退为直绘——录制画布会把图像烘焙成整幅位图，改变输出体积与画质。
    /// </para>
    /// <para>
    /// 注意：SkiaSharp 的 PDF 后端回放 <c>DrawPicture</c> 时<b>不生成 Form XObject</b>，
    /// 内容流仍按页重写，PDF 体积不变；该选项只节省 CPU 时间。输出与关闭时逐字节一致。
    /// 实测共享模板场景纯渲染快 30~33%，端到端含 PDF 编码时收益随页数增加而衰减。
    /// </para>
    /// <para>
    /// 仅对 OFD→PDF 生效；SVG/图像输出不启用（SVG 导出器需要每个模板输出独立的
    /// &lt;defs&gt;，复用会破坏文件结构）。
    /// </para>
    /// </summary>
    public bool ReuseTemplatePicture { get; set; } = true;

    /// <summary>
    /// PDF 内容流的 Flate 压缩级别，默认 <see cref="System.IO.Compression.CompressionLevel.Optimal"/>。
    /// <para>
    /// 实测（.NET ZLibStream，2026-12）：Fastest 比 Optimal 体积大 10~38%（文字/路径密集流
    /// 差距最大），耗时省 0~30%。与 Java PDFBox 默认压缩级别（Deflater 级别 6）对齐选 Optimal；
    /// 追求极限速度可设回 Fastest。
    /// </para>
    /// </summary>
    public System.IO.Compression.CompressionLevel PdfFlateCompression { get; set; }
        = System.IO.Compression.CompressionLevel.Optimal;

    /// <summary>
    /// 原生 PDF 导出时是否并行预编码图像（decode + 照片判定 + JPEG 编码）。默认 <c>true</c>。
    /// <para>
    /// 图像编码为纯 CPU、无共享状态，多核并行可显著缩短含大量照片的文档转换耗时
    /// （308 页地理 OFD：串行图像 6.6s，12 核并行后接近 1s）。仅在图像资源 ≥ 2 张时启用，
    /// 单图/无图文档无开销。设为 false 可回退到逐图串行处理。
    /// </para>
    /// </summary>
    public bool PdfParallelImagePreencode { get; set; } = true;

    /// <summary>
    /// 原生 PDF 导出时是否写入文档级结构信息（Info 元数据 / 书签大纲 / 链接注释 /
    /// 嵌入附件 / 打开动作）。默认 <c>true</c>。
    /// <para>
    /// 对齐 Java ofdrw 2.5.4 <c>PdfStructureWriter.writeAll()</c>：OFD DocInfo → PDF /Info，
    /// Outlines → /Outlines（含 Goto 目标），Link 注释 → /Annots，Attachments → /Names /EmbeddedFiles，
    /// 文档级 Actions → /OpenAction（Goto/URI，GotoA 走 /Launch）。
    /// 无相应 OFD 数据时仍写入 /Producer（与 Java 一致），不产生空的书签树/名树。
    /// </para>
    /// </summary>
    public bool PdfDocumentStructure { get; set; } = true;

    /// <summary>
    /// 导出前是否并行预热页面 Content.xml（默认 <c>true</c>）。
    /// <para>
    /// 首次解析 308 页 XML 串行约 2.2s；预热用 Parallel.ForEach 并行解析到独立缓存，
    /// 导出时 GetPage 命中即用。纯解析不触碰容器非线程安全缓存，产物字节完全一致。
    /// 页数少（&lt; 8 页）时自动跳过，无额外开销。设为 false 回退串行解析。
    /// </para>
    /// </summary>
    public bool PdfParallelPageWarmup { get; set; } = true;

    /// <summary>
    /// SVG 输出时图片是否直通 OFD 原始字节。默认 <c>true</c>。
    /// <para>
    /// 旧版 Skia SVG 画布在 DrawBitmap 时会把图片
    /// <b>重新编码为 PNG 并以 base64 内嵌</b>：实测 1.26MB 的 JPEG 被撑成 5.7MB 的 PNG，
    /// 单页 SVG 达 5.8MB，编码耗时/内存占用随之暴涨。开启后渲染器改用 1×1 透明占位图
    /// 维持几何变换与 defs/use 结构，导出时再按绘制顺序把每个 &lt;image&gt; 的 href
    /// 替换为 OFD 包内的原始图片字节（JPEG/PNG 直通，不重编码）。
    /// 产物视觉等价、体积与耗时大幅下降。设为 false 回退旧的重编码行为。
    /// </para>
    /// </summary>
    public bool SvgImagePassthrough { get; set; } = true;

    /// <summary>
    /// 是否在绘制电子印章前清除白色背景（对齐 Java ImageUtils.clearWhiteBackground /
    /// AWTMaker.Config.setClearStampBackground）。默认 <c>false</c>（保持原贴图行为）。
    /// <para>部分盖章图片带白色底，直接叠加会遮住页面文字。开启后按
    /// <see cref="StampBackgroundGrayThreshold"/> 阈值把浅色像素改为透明。</para>
    /// </summary>
    public bool ClearStampBackground { get; set; }

    /// <summary>印章白底清理的灰度阈值（0–255），默认 244（Java renderMask 默认值）。
    /// 灰度 ≥ 阈值 的像素被置为透明；阈值 255 表示不清理无色差纯白以外内容。</summary>
    public int StampBackgroundGrayThreshold { get; set; } = 244;
}
