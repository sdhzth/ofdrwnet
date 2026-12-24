using System.Xml.Linq;
using NetOfd.Core.Action;
using NetOfd.Core.BasicStructure.Doc.Bookmark;
using NetOfd.Core.BasicStructure.Doc.Permission;
using NetOfd.Core.BasicType;

namespace NetOfd.Core.BasicStructure.Doc;

/// <summary>
/// Document.xml 根元素。
/// 对应 Java: org.ofdrw.core.basicStructure.doc.Document
/// </summary>
public class Document : OFDElement
{
    public Document() : base("Document") { }
    public Document(XElement element) : base(element) { }

    /// <summary>公共数据</summary>
    public CTCommonData? CommonData
    {
        get
        {
            var e = GetChildElement("CommonData");
            return e is null ? null : new CTCommonData(e);
        }
        set
        {
            if (value is null) GetChildElement("CommonData")?.Remove();
            else SetOFDEntity(value);
        }
    }

    /// <summary>获取或创建 CommonData</summary>
    public CTCommonData ObtainCommonData()
    {
        var cd = CommonData;
        if (cd is not null) return cd;
        cd = new CTCommonData();
        SetOFDEntity(cd);
        return cd;
    }

    /// <summary>文档视图首选项（可选，VPreferences）。</summary>
    public CT_VPreferences? VPreferences
    {
        get
        {
            var e = GetChildElement("VPreferences");
            return e is null ? null : new CT_VPreferences(e);
        }
        set => SetOptionalElement("VPreferences", value?.Element);
    }

    /// <summary>获取或创建 VPreferences。</summary>
    public CT_VPreferences ObtainVPreferences()
    {
        var v = VPreferences;
        if (v is not null) return v;
        v = new CT_VPreferences();
        SetOptionalElement("VPreferences", v.Element);
        return v;
    }

    /// <summary>文档权限声明（可选，Permissions）。</summary>
    public CT_Permission? Permissions
    {
        get
        {
            var e = GetChildElement("Permissions");
            return e is null ? null : new CT_Permission(e);
        }
        set => SetOptionalElement("Permissions", value?.Element);
    }

    /// <summary>获取或创建 Permissions。</summary>
    public CT_Permission ObtainPermissions()
    {
        var p = Permissions;
        if (p is not null) return p;
        p = new CT_Permission();
        SetOptionalElement("Permissions", p.Element);
        return p;
    }

    /// <summary>
    /// 按标准顺序写入可选元素：CommonData / VPreferences / Permissions 在 Pages 之前。
    /// 已存在时原地替换（保持位置与兄弟节点不变）。
    /// </summary>
    private void SetOptionalElement(string localName, XElement? value)
    {
        var old = GetChildElement(localName);
        if (value is null) { old?.Remove(); return; }
        if (old is not null)
        {
            old.ReplaceWith(value);
            return;
        }
        var pages = GetChildElement("Pages");
        if (pages is not null) pages.AddBeforeSelf(value);
        else _el.Add(value);
    }

    /// <summary>页面树</summary>
    public PageTree.Pages? Pages
    {
        get
        {
            var e = GetChildElement("Pages");
            return e is null ? null : new PageTree.Pages(e);
        }
        set
        {
            if (value is null) GetChildElement("Pages")?.Remove();
            else SetOFDEntity(value);
        }
    }

    /// <summary>获取或创建 Pages</summary>
    public PageTree.Pages ObtainPages()
    {
        var pages = Pages;
        if (pages is not null) return pages;
        pages = new PageTree.Pages();
        SetOFDEntity(pages);
        return pages;
    }

    /// <summary>大纲（可选）</summary>
    public NetOfd.Core.BasicStructure.Outlines.Outlines? Outlines
    {
        get
        {
            var e = GetChildElement("Outlines");
            return e is null ? null : new NetOfd.Core.BasicStructure.Outlines.Outlines(e);
        }
        set
        {
            if (value is null) GetChildElement("Outlines")?.Remove();
            else SetOFDEntity(value);
        }
    }

    /// <summary>获取或创建 Outlines</summary>
    public NetOfd.Core.BasicStructure.Outlines.Outlines ObtainOutlines()
    {
        var o = Outlines;
        if (o is not null) return o;
        o = new NetOfd.Core.BasicStructure.Outlines.Outlines();
        SetOFDEntity(o);
        return o;
    }

    /// <summary>书签集（可选）</summary>
    public Bookmarks? Bookmarks
    {
        get
        {
            var e = GetChildElement("Bookmarks");
            return e is null ? null : new Bookmarks(e);
        }
        set
        {
            if (value is null) GetChildElement("Bookmarks")?.Remove();
            else SetOFDEntity(value);
        }
    }

    /// <summary>获取或创建 Bookmarks</summary>
    public Bookmarks ObtainBookmarks()
    {
        var b = Bookmarks;
        if (b is not null) return b;
        b = new Bookmarks();
        SetOFDEntity(b);
        return b;
    }

    /// <summary>文档级动作序列（可选）</summary>
    public Actions? Actions
    {
        get
        {
            var e = GetChildElement("Actions");
            return e is null ? null : new Actions(e);
        }
        set
        {
            if (value is null) GetChildElement("Actions")?.Remove();
            else SetOFDEntity(value);
        }
    }

    /// <summary>附件列表文件路径（可选）</summary>
    public STLoc? Attachments
    {
        get
        {
            var v = GetChildText("Attachments");
            return v is null ? null : new STLoc(v);
        }
        set => SetChildText("Attachments", value?.Value);
    }

    /// <summary>注解列表文件路径（可选）</summary>
    public STLoc? Annotations
    {
        get
        {
            var v = GetChildText("Annotations");
            return v is null ? null : new STLoc(v);
        }
        set => SetChildText("Annotations", value?.Value);
    }

    /// <summary>自定义标引列表文件路径（可选）</summary>
    public STLoc? CustomTags
    {
        get
        {
            var v = GetChildText("CustomTags");
            return v is null ? null : new STLoc(v);
        }
        set => SetChildText("CustomTags", value?.Value);
    }
}
