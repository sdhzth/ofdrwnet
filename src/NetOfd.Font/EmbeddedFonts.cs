using System.Reflection;

namespace NetOfd.Font;

/// <summary>
/// 内置跨平台中文字体（思源黑体 / 思源宋体，SIL Open Font License 1.1）。
/// <para>
/// 参考 Java ofdrw 2.5.3 <c>ofdrw-font/src/main/resources/fonts</c>：
/// 系统未安装中文字体时（Linux 容器、精简系统等），以内置字体兜底渲染，
/// 避免中文显示为方块/缺字。字体以嵌入资源形式编译进程序集，运行时无需外部文件。
/// </para>
/// 许可证见 <c>Resources/fonts/OFL.txt</c>（随包分发）。
/// <para><b>零 SkiaSharp 依赖</b>：仅暴露字体字节；调用方（Converter）按需构造自己的字体对象。</para>
/// </summary>
public static class EmbeddedFonts
{
    private const string SansResource = "NetOfd.Font.Resources.fonts.NotoSansCJKsc-Regular.otf";
    private const string SerifResource = "NetOfd.Font.Resources.fonts.NotoSerifCJKsc-Regular.otf";

    private static readonly object Sync = new();
    private static byte[]? _sansBytes;
    private static byte[]? _serifBytes;
    private static bool _sansTried;
    private static bool _serifTried;

    /// <summary>思源黑体（无衬线，对应 OFD 黑体/雅黑类字形）的 OTF 字节；资源缺失返回 null。</summary>
    public static byte[]? SansBytes => Load(SansResource, ref _sansBytes, ref _sansTried);

    /// <summary>思源宋体（衬线，对应 OFD 宋体/仿宋类字形）的 OTF 字节；资源缺失返回 null。</summary>
    public static byte[]? SerifBytes => Load(SerifResource, ref _serifBytes, ref _serifTried);

    /// <summary>按衬线偏好返回内置字体字节。</summary>
    public static byte[]? ForSerifBytes(bool serif) => serif ? SerifBytes : SansBytes;

    /// <summary>内置字体是否可用（资源缺失时返回 false）。</summary>
    public static bool IsAvailable => SansBytes is not null || SerifBytes is not null;

    private static byte[]? Load(string resourceName, ref byte[]? field, ref bool tried)
    {
        var bytes = field;
        if (bytes is not null) return bytes;
        lock (Sync)
        {
            if (field is not null) return field;
            if (tried) return null;
            tried = true;
            try
            {
                var asm = typeof(EmbeddedFonts).Assembly;
                using var resource = asm.GetManifestResourceStream(resourceName);
                if (resource is null) return null;
                using var ms = new MemoryStream();
                resource.CopyTo(ms);
                field = ms.ToArray();
            }
            catch
            {
                // 资源损坏时静默降级，调用方回退系统字体
                field = null;
            }
            return field;
        }
    }
}
