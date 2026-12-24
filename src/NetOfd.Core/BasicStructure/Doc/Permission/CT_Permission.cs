using System.Globalization;
using System.Xml.Linq;

namespace NetOfd.Core.BasicStructure.Doc.Permission;

/// <summary>
/// 文档权限声明（Document.xml → Permissions）。
/// <para>对应 Java: org.ofdrw.core.basicStructure.doc.permission.CT_Permission（7.5 小节 CT_Permission）。</para>
/// <para>本类型放在 Core，供 <see cref="NetOfd.Core.BasicStructure.Doc.Document"/> 与编辑 API 强类型读写；
/// NetOfd.Sign 中的同名旧类型保留兼容，二者 XML 结构完全一致。</para>
/// </summary>
public class CT_Permission : OFDElement
{
    public CT_Permission() : base("Permissions") { }
    public CT_Permission(XElement element) : base(element) { }

    private bool GetFlag(string name, bool dflt = true)
    {
        var el = GetChildElement(name);
        if (el is null) return dflt;
        var v = el.Value.Trim();
        return bool.TryParse(v, out var b) ? b : v == "1";
    }

    private CT_Permission SetFlag(string name, bool value)
    {
        SetChildText(name, value ? "true" : "false");
        return this;
    }

    /// <summary>是否允许编辑，默认 true。</summary>
    public bool Edit { get => GetFlag("Edit"); set => SetFlag("Edit", value); }
    /// <summary>是否允许添加或修改标注，默认 true。</summary>
    public bool Annot { get => GetFlag("Annot"); set => SetFlag("Annot", value); }
    /// <summary>是否允许导出，默认 true。</summary>
    public bool Export { get => GetFlag("Export"); set => SetFlag("Export", value); }
    /// <summary>是否允许数字签名，默认 true。</summary>
    public bool Signature { get => GetFlag("Signature"); set => SetFlag("Signature", value); }
    /// <summary>是否允许添加水印，默认 true。</summary>
    public bool Watermark { get => GetFlag("Watermark"); set => SetFlag("Watermark", value); }
    /// <summary>是否允许截屏，默认 true。</summary>
    public bool PrintScreen { get => GetFlag("PrintScreen"); set => SetFlag("PrintScreen", value); }
    /// <summary>是否允许复制文本，默认 true。</summary>
    public bool CopyText { get => GetFlag("CopyText"); set => SetFlag("CopyText", value); }
    /// <summary>是否允许内容注册，默认 false。</summary>
    public bool ContentRegist { get => GetFlag("ContentRegist", false); set => SetFlag("ContentRegist", value); }

    /// <summary>打印权限；未声明时返回默认（允许、不限份数）。</summary>
    public Print? PrintPermission
    {
        get
        {
            var el = GetChildElement("Print");
            return el is null ? null : new Print(el);
        }
        set
        {
            var old = GetChildElement("Print");
            if (value is null) { old?.Remove(); return; }
            if (old is null)
            {
                old = new XElement(OfdNs + "Print");
                AddOFDEntity(new Print(old));
            }
            old.SetAttributeValue("Printable", value.Printable ? "true" : "false");
            old.SetAttributeValue("Copies", value.Copies.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>访问有效期；未声明时返回 null。</summary>
    public ValidPeriod? ValidPeriod
    {
        get
        {
            var el = GetChildElement("ValidPeriod");
            return el is null ? null : new ValidPeriod(el);
        }
        set
        {
            var old = GetChildElement("ValidPeriod");
            if (value is null) { old?.Remove(); return; }
            if (old is null)
            {
                old = new XElement(OfdNs + "ValidPeriod");
                AddOFDEntity(new ValidPeriod(old));
            }
            old.SetAttributeValue("StartDate", value.StartDate);
            old.SetAttributeValue("EndDate", value.EndDate);
        }
    }

    public CT_Permission SetPrint(bool printable, int copies)
    {
        PrintPermission = new Print(printable, copies);
        return this;
    }

    public CT_Permission SetValidPeriod(string? startDate, string? endDate)
    {
        ValidPeriod = new ValidPeriod(startDate, endDate);
        return this;
    }
}

/// <summary>打印权限（Permissions/Print）。</summary>
public class Print : OFDElement
{
    public Print() : base("Print") { }
    public Print(XElement element) : base(element) { }
    public Print(bool printable, int copies) : this()
    {
        Printable = printable;
        Copies = copies;
    }
    public bool Printable
    {
        get
        {
            var v = _el.Attribute("Printable")?.Value;
            if (string.IsNullOrWhiteSpace(v)) return true;
            return bool.TryParse(v, out var b) ? b : v == "1";
        }
        set => _el.SetAttributeValue("Printable", value ? "true" : "false");
    }
    public int Copies
    {
        get => int.TryParse(_el.Attribute("Copies")?.Value, out var v) ? v : -1;
        set => _el.SetAttributeValue("Copies", value.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>访问有效期（Permissions/ValidPeriod）。</summary>
public class ValidPeriod : OFDElement
{
    public ValidPeriod() : base("ValidPeriod") { }
    public ValidPeriod(XElement element) : base(element) { }
    public ValidPeriod(string? startDate, string? endDate) : this()
    {
        StartDate = startDate;
        EndDate = endDate;
    }
    public string? StartDate
    {
        get => _el.Attribute("StartDate")?.Value;
        set => _el.SetAttributeValue("StartDate", value);
    }
    public string? EndDate
    {
        get => _el.Attribute("EndDate")?.Value;
        set => _el.SetAttributeValue("EndDate", value);
    }
}
