using System.Xml.Linq;

namespace NetOfd.Reader.Model;

/// <summary>
/// 文档权限声明（Document.xml → Permissions）。
/// <para>对齐 ofdgo <c>Reader.Permissions()</c> / Java <c>CT_Permission</c>。
/// Reader 不引用 NetOfd.Sign（Sign 反向依赖 Reader），故此处用只读 DTO 承载。</para>
/// </summary>
public sealed class DocumentPermissions
{
    public bool Edit { get; init; } = true;
    public bool Annot { get; init; } = true;
    public bool Export { get; init; } = true;
    public bool Signature { get; init; } = true;
    public bool Watermark { get; init; } = true;
    public bool PrintScreen { get; init; } = true;
    public bool CopyText { get; init; } = true;
    public bool ContentRegist { get; init; }
    /// <summary>是否允许打印；未声明 Print 时默认 true。</summary>
    public bool Printable { get; init; } = true;
    /// <summary>允许打印份数；未声明或不限时返回 0。</summary>
    public int Copies { get; init; }
    /// <summary>访问有效期起止（原样字符串），未声明时为 null。</summary>
    public string? ValidFrom { get; init; }
    public string? ValidTo { get; init; }
    /// <summary>文档是否声明了 Permissions 节点。</summary>
    public bool Declared { get; init; }

    internal static DocumentPermissions From(XElement? el)
    {
        if (el is null) return new DocumentPermissions();

        static bool Flag(XElement parent, string name, bool dflt = true)
        {
            var child = parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
            return child is null ? dflt
                : bool.TryParse(child.Value, out var v) ? v : child.Value == "1";
        }
        var print = el.Elements().FirstOrDefault(e => e.Name.LocalName == "Print");
        bool printable = true;
        int copies = 0;
        if (print is not null)
        {
            printable = bool.TryParse(print.Attribute("Printable")?.Value, out var p) ? p : true;
            if (int.TryParse(print.Attribute("Copies")?.Value, out var c)) copies = c;
        }
        var period = el.Elements().FirstOrDefault(e => e.Name.LocalName == "ValidPeriod");
        return new DocumentPermissions
        {
            Declared = true,
            Edit = Flag(el, "Edit"),
            Annot = Flag(el, "Annot"),
            Export = Flag(el, "Export"),
            Signature = Flag(el, "Signature"),
            Watermark = Flag(el, "Watermark"),
            PrintScreen = Flag(el, "PrintScreen"),
            CopyText = Flag(el, "CopyText"),
            ContentRegist = Flag(el, "ContentRegist", false),
            Printable = printable,
            Copies = copies,
            ValidFrom = period?.Attribute("StartDate")?.Value,
            ValidTo = period?.Attribute("EndDate")?.Value,
        };
    }
}
