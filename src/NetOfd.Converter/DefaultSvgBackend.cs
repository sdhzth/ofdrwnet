using System.IO;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// 内置 SVG 后端：包装现有 <see cref="OfdSvgMaker"/> 的 SKSvgCanvas 绘制链路，
/// 默认注册于 <see cref="RenderBackendNames.Default"/>，行为与旧版 SvgExporter 完全一致。
/// <para>
/// 两种用法：
/// <list type="bullet">
/// <item>由 <see cref="SvgExporter"/> 注入绑定具体 maker 的实例（页数/PPM 与导出器一致）；</item>
/// <item>无参实例用于注册表：从 <see cref="SvgRenderSource.Context"/> 取 <see cref="OFDReader"/>
/// 构造一次性 maker。</item>
/// </list>
/// </para>
/// </summary>
public sealed class DefaultSvgBackend : ISvgBackend
{
    private readonly OfdSvgMaker? _maker;

    public DefaultSvgBackend() { }

    public DefaultSvgBackend(OfdSvgMaker maker) => _maker = maker ?? throw new ArgumentNullException(nameof(maker));

    public string Name => RenderBackendNames.Default;

    public SvgResources RenderSvg(SvgRenderSource source, TextWriter writer, SvgResourceMode mode)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(writer);

        if (_maker is not null)
        {
            _maker.RenderSvg(source, writer);
            return SvgResources.Empty;
        }

        if (source.Context is not OFDReader reader)
            throw new ArgumentException("默认 SVG 后端需要 Context 提供 OFDReader，或构造时传入 OfdSvgMaker", nameof(source));

        // 一次性 maker 不接管 reader 生命周期；PPM 从 source 读取。
        using var maker = new OfdSvgMaker(reader, source.PixelsPerMillimeter);
        maker.RenderSvg(source, writer);
        // 图片内联走 OfdSvgMaker 内部 passthrough；独立资源模式当前无附加文件。
        return SvgResources.Empty;
    }
}
