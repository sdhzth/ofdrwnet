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

    // 只常驻字体字节，不共享 SKTypeface 实例：调用方（如 PdfGraphicsConverter 的
    // using var typeface）会 Dispose 返回对象；若共享静态实例，一旦被 Dispose，
    // 后续访问 FamilyName/字形就会触发 0xC0000005。SKData 常驻保证底层字节有效。
    private static SKData? _sansData;
    private static SKData? _serifData;
    private static readonly object Sync = new();

    /// <summary>思源黑体（无衬线，对应 OFD 黑体/雅黑类字形）。</summary>
    public static SKTypeface? Sans => Create(SansResource, ref _sansData);

    /// <summary>思源宋体（衬线，对应 OFD 宋体/仿宋类字形）。</summary>
    public static SKTypeface? Serif => Create(SerifResource, ref _serifData);

    /// <summary>按衬线偏好返回内置字体。</summary>
    public static SKTypeface? ForSerif(bool serif) => serif ? Serif : Sans;

    /// <summary>内置字体是否可用（资源缺失时返回 false）。</summary>
    public static bool IsAvailable => Sans is not null || Serif is not null;

    private static SKTypeface? Create(string resourceName, ref SKData? dataField)
    {
        var data = dataField;
        if (data is null)
        {
            lock (Sync)
            {
                if (dataField is null)
                {
                    try
                    {
                        var asm = typeof(EmbeddedFonts).Assembly;
                        using var resource = asm.GetManifestResourceStream(resourceName);
                        if (resource is null) return null;
                        using var ms = new MemoryStream();
                        resource.CopyTo(ms);
                        // native 层复制字体字节并常驻持有，杜绝流/字节被 GC 后 Skia 延迟读取。
                        dataField = SKData.CreateCopy(ms.ToArray());
                    }
                    catch
                    {
                        // 资源损坏 / 平台不支持时静默降级，调用方回退 SKTypeface.Default
                        dataField = null;
                    }
                }
                data = dataField;
            }
        }
        // 每次构造独立实例：调用方 Dispose 不会影响其他使用者或常驻字节。
        return data is null ? null : SKTypeface.FromData(data);
    }
}
