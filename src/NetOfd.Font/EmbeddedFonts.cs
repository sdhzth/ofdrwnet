using System.Reflection;
using SkiaSharp;

namespace NetOfd.Font;

/// <summary>
/// 内置跨平台中文字体（思源黑体 / 思源宋体，SIL Open Font License 1.1）。
/// <para>
/// 参考 Java ofdrw 2.5.3 <c>ofdrw-font/src/main/resources/fonts</c>：
/// 系统未安装中文字体时（Linux 容器、精简系统等），以内置字体兜底渲染，
/// 避免中文显示为方块/缺字。字体以嵌入资源形式编译进程序集，运行时无需外部文件。
/// </para>
/// 许可证见 <c>Resources/fonts/OFL.txt</c>（随包分发）。
/// </summary>
public static class EmbeddedFonts
{
    private const string SansResource = "NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf";
    private const string SerifResource = "NetOfd.Font.Resources.fonts.NotoSerifCJKsc-Regular.otf";

    private static SKTypeface? _sans;
    private static SKTypeface? _serif;
    // 字体字节由 native SKData 常驻持有：SKTypeface.FromData 内部引用该 data，
    // 若只传 MemoryStream（含局部流），Skia 在部分平台延迟读取，流被 GC 后
    // 底层数据悬空 → 访问 FamilyName/字形触发 0xC0000005。静态字段保证永不释放。
    private static SKData? _sansData;
    private static SKData? _serifData;
    private static readonly object Sync = new();

    /// <summary>思源黑体（无衬线，对应 OFD 黑体/雅黑类字形）。</summary>
    public static SKTypeface? Sans => Get(ref _sans, SansResource, ref _sansData);

    /// <summary>思源宋体（衬线，对应 OFD 宋体/仿宋类字形）。</summary>
    public static SKTypeface? Serif => Get(ref _serif, SerifResource, ref _serifData);

    /// <summary>按衬线偏好返回内置字体。</summary>
    public static SKTypeface? ForSerif(bool serif) => serif ? Serif : Sans;

    /// <summary>内置字体是否可用（资源缺失时返回 false）。</summary>
    public static bool IsAvailable => Sans is not null || Serif is not null;

    private static SKTypeface? Get(ref SKTypeface? field, string resourceName, ref SKData? dataField)
    {
        if (field is not null) return field;
        lock (Sync)
        {
            if (field is not null) return field;
            try
            {
                var asm = typeof(EmbeddedFonts).Assembly;
                using var resource = asm.GetManifestResourceStream(resourceName);
                if (resource is null) return null;
                using var ms = new MemoryStream();
                resource.CopyTo(ms);
                // native 层复制字体字节并常驻持有；SKTypeface.FromData 内部引用该 data。
                // 两者都是进程级静态单例，杜绝流/字节被 GC 后 Skia 延迟读取造成的悬空访问。
                dataField = SKData.CreateCopy(ms.ToArray());
                field = SKTypeface.FromData(dataField);
            }
            catch
            {
                // 资源损坏 / 平台不支持时静默降级为 null，调用方回退 SKTypeface.Default
                dataField = null;
                field = null;
            }
            return field;
        }
    }
}
