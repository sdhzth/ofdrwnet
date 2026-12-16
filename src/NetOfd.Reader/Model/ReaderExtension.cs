using System.Xml.Linq;

namespace NetOfd.Reader.Model;

/// <summary>
/// 文档扩展项（Document.xml → Extensions.xml 中的 Extension）。
/// <para>对齐 ofdgo <c>Reader.Extensions()</c>；Reader 层不引入专用 Core 模型，
/// 用只读 DTO 暴露标准定义的属性、属性表与扩展数据。</para>
/// </summary>
public sealed class ReaderExtension
{
    public string? AppName { get; init; }
    public string? Company { get; init; }
    public string? AppVersion { get; init; }
    public string? Date { get; init; }
    public string? RefId { get; init; }
    public List<ReaderExtensionProperty> Properties { get; init; } = new();
    /// <summary>扩展数据文件包内路径（已解析为绝对路径）。</summary>
    public List<string> ExtendData { get; init; } = new();
    /// <summary>内联 Data 节点的原始 XML。</summary>
    public List<XElement> Data { get; init; } = new();

    internal static ReaderExtension From(XElement el, string partDir)
    {
        static string? Attr(XElement e, string name)
            => e.Attributes().FirstOrDefault(a => a.Name.LocalName == name)?.Value;

        var ext = new ReaderExtension
        {
            AppName = Attr(el, "AppName"),
            Company = Attr(el, "Company"),
            AppVersion = Attr(el, "AppVersion"),
            Date = Attr(el, "Date"),
            RefId = Attr(el, "RefId"),
        };
        foreach (var p in el.Elements().Where(e => e.Name.LocalName == "Property"))
        {
            ext.Properties.Add(new ReaderExtensionProperty
            {
                Name = Attr(p, "Name"),
                Type = Attr(p, "Type"),
                Value = p.Value,
            });
        }
        foreach (var d in el.Elements().Where(e => e.Name.LocalName == "ExtendData"))
        {
            string v = d.Value.Trim();
            if (v.Length == 0) continue;
            ext.ExtendData.Add(v.StartsWith('/') ? v : NetOfd.Core.BasicType.STLoc.Resolve(partDir, v).Value);
        }
        ext.Data.AddRange(el.Elements().Where(e => e.Name.LocalName == "Data"));
        return ext;
    }
}

/// <summary>扩展项属性。</summary>
public sealed class ReaderExtensionProperty
{
    public string? Name { get; init; }
    public string? Type { get; init; }
    public string? Value { get; init; }
}
