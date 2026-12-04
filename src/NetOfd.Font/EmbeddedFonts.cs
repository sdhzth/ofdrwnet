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
    private static readonly object Sync = new();

    /// <summary>思源黑体（无衬线，对应 OFD 黑体/雅黑类字形）。</summary>
    public static SKTypeface? Sans => Get(ref _sans, SansResource);

    /// <summary>思源宋体（衬线，对应 OFD 宋体/仿宋类字形）。</summary>
    public static SKTypeface? Serif => Get(ref _serif, SerifResource);

    /// <summary>按衬线偏好返回内置字体。</summary>
    public static SKTypeface? ForSerif(bool serif) => serif ? Serif : Sans;

    /// <summary>内置字体是否可用（资源缺失时返回 false）。</summary>
    public static bool IsAvailable => Sans is not null || Serif is not null;

    private static SKTypeface? Get(ref SKTypeface? field, string resourceName)
    {
        if (field is not null) return field;
        lock (Sync)
        {
            if (field is not null) return field;
            try
            {
                var asm = typeof(EmbeddedFonts).Assembly;
                using var stream = asm.GetManifestResourceStream(resourceName);
                if (stream is null) return null;
                // SKTypeface.FromStream 会自行读取流内容（不使用延迟读取），直接传入即可
                field = SKTypeface.FromStream(stream);
            }
            catch
            {
                // 资源损坏 / 平台不支持时静默降级为 null，调用方回退 SKTypeface.Default
                field = null;
            }
            return field;
        }
    }
}
