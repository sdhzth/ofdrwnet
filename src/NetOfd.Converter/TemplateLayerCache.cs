using NetOfd.Converter.ManagedSkia;
using System.Xml.Linq;

namespace NetOfd.Converter;

/// <summary>
/// 模板层画面缓存（内部使用，仅 OFD→PDF 启用）。
/// <para>
/// 背景：票据/报表类文档经常让多页引用**同一个**模板页（表框、抬头、二维码区），
/// 此时逐页重放模板内容相当于把同一批图元重复绘制 N 遍。
/// </para>
/// <para>
/// <b>自适应两阶段策略</b>：录制 <see cref="SKPicture"/> 本身比直接绘制更贵，
/// 所以「无差别先录制」在模板不被共享时会变成净损失。因此：
/// </para>
/// <list type="number">
///   <item><description>模板<b>首次</b>出现：直接逐图元绘制，不做任何录制（零额外开销）；</description></item>
///   <item><description>模板<b>第二次</b>出现：确认它确实被共享，此时才录制一次并立即回放；</description></item>
///   <item><description>之后每页：仅回放记录树。</description></item>
/// </list>
/// <para>
/// 非共享模板（真实语料中的绝大多数）成本与不使用本优化<strong>基本一致</strong>；
/// 真正共享时才有收益。实测 999_shared 扩展场景稳定收益 30~33%，
/// 且开启/关闭的输出<strong>逐字节相同</strong>。
/// </para>
/// <para>
/// 实测：Skia 的 PDF 后端在 <c>DrawPicture</c> 时**不会**生成可复用的 Form XObject
/// （内容流仍逐页重写，PDF 体积不变），收益只体现在 CPU 时间上。
/// </para>
/// </summary>
public sealed class TemplateLayerCache : IDisposable
{
    private readonly Dictionary<Key, SKPicture> _pictures = new();
    private readonly HashSet<Key> _seen = new();
    private bool _disposed;

    /// <summary>
    /// 缓存键。
    /// <para>
    /// 模板以底层 <see cref="XElement"/> 实例（而非 <c>PageObject</c>）参与相等性：
    /// <see cref="NetOfd.Reader.OFDReader.GetTemplate(string)"/> 每页都会 new 一个
    /// <c>PageObject</c> 包装器，但包装的 XElement 来自容器 <c>FileCache</c>，
    /// 同一模板在所有页面上是同一实例——用它可以跨页命中。
    /// </para>
    /// <para>
    /// 并入 PPM / 字号缩放 / 抗锯齿 / 文字路径化开关：这些取值都会改变录制出来的
    /// 绘制指令，若在录制后被修改，必须重新录制而不能复用旧画面。
    /// </para>
    /// </summary>
    internal readonly record struct Key(
        XElement Template,
        double Ppm,
        double TextSizeScale,
        bool AntiAlias,
        bool TextAsPath);

    /// <summary>
    /// 判断模板页是否可以安全录制为 <see cref="SKPicture"/>。
    /// <para>
    /// 含 <c>ImageObject</c> 或 <c>CompositeObject</c> 的模板<b>不可</b>录制：
    /// 录制画布上的 <c>DrawBitmap</c> 会被 Skia 快照成一张按当前画布矩阵解析的整幅位图
    /// （zsbk.ofd 实测：原 1067×1067 图像引用变成 2388×3478、5.4MB 的整页位图），
    /// 直接导致 PDF 体积暴涨、画质受录制矩阵量化影响。此类模板回退到逐图元绘制。
    /// </para>
    /// <para>
    /// 判定按元素名递归下钻 <c>Layer</c>/<c>Content</c>/<c>PageBlock</c>，
    /// 与渲染器的图元遍历口径一致。
    /// </para>
    /// </summary>
    internal static bool SupportsRecording(NetOfd.Core.BasicStructure.PageObj.PageObject tplPage)
    {
        var content = tplPage.Content;
        if (content is null) return false;
        foreach (var layer in content.GetLayers())
        {
            if (layer is null) continue;
            if (HasRasterOrComposite(layer.Element, 0)) return false;
        }
        return true;
    }

    private static bool HasRasterOrComposite(XElement el, int depth)
    {
        if (depth > 32) return true;   // 防御异常嵌套：保守判为不可录制
        foreach (var e in el.Elements())
        {
            switch (e.Name.LocalName)
            {
                case "ImageObject":
                case "CompositeObject":
                    return true;
                case "Layer":
                case "Content":
                case "PageBlock":
                    if (HasRasterOrComposite(e, depth + 1)) return true;
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// 登记一次模板访问，返回它此前是否已被访问过。
    /// </summary>
    /// <returns><c>false</c> 表示这是首次访问（调用方应直接绘制）；<c>true</c> 表示已被共享。</returns>
    internal bool MarkSeen(in Key key) => !_seen.Add(key);

    /// <summary>已录制为 <see cref="SKPicture"/> 的共享模板画面数（诊断/测试用）。</summary>
    internal int RecordedCount { get; private set; }

    /// <summary>录制画面回放总次数（复用生效的直接证据，诊断/测试用）。</summary>
    internal int ReplayCount { get; private set; }

    internal bool TryGetPicture(in Key key, out SKPicture picture)
    {
        if (_pictures.TryGetValue(key, out picture!)) { ReplayCount++; return true; }
        return false;
    }

    internal void PutPicture(in Key key, SKPicture picture)
    {
        if (_disposed) { picture.Dispose(); return; }
        if (_pictures.TryGetValue(key, out var old)) old.Dispose();
        else RecordedCount++;
        _pictures[key] = picture;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var pic in _pictures.Values) pic.Dispose();
        _pictures.Clear();
        _seen.Clear();
    }
}