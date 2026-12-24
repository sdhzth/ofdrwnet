using System.Xml.Linq;
using NetOfd.Core.BasicType;

namespace NetOfd.Core.PageDescription;

/// <summary>
/// 裁剪区域集合（图元 Clips 子元素）：包含一个或多个 <see cref="CT_Clip"/>。
/// <para>
/// 采用对象空间坐标系。多个 Clip 之间取<b>交集</b>；每个 Clip 内的多个 Area 取<b>并集</b>。
/// 对齐 Java <c>org.ofdrw.core.pageDescription.clips.Clips</c> 与 Go <c>ofdgo_page.go</c> 的 Clips。
/// </para>
/// </summary>
public class CT_Clips : OFDElement
{
    public CT_Clips() : base("Clips") { }

    public CT_Clips(XElement xe) : base(xe) { }

    private readonly List<CT_Clip> _clips = new();

    public IReadOnlyList<CT_Clip> Clips
    {
        get
        {
            if (_clips.Count == 0)
                foreach (var e in GetChildElements("Clip"))
                    _clips.Add(new CT_Clip(e));
            return _clips;
        }
    }

    public CT_Clips AddClip(CT_Clip clip)
    {
        if (clip is null) throw new ArgumentNullException(nameof(clip));
        _ = Clips; // 先惰性加载既有子元素，避免追加时丢失
        _clips.Add(clip);
        _el.Add(clip.Element);
        return this;
    }

    /// <summary>
    /// 变换标志：true 表示裁剪区受对象外层 CTM 影响（旧式扩展）；
    /// 缺省 / false 表示裁剪区定义在对象空间，不受对象 CTM 影响。
    /// <para>对应 Java <c>Clips.getTransFlag()</c>、Go <c>Clips.usesObjectMatrix()</c>。</para>
    /// </summary>
    public bool TransFlag
    {
        get => GetBoolAttr("TransFlag", false);
        set => SetBoolAttr("TransFlag", value);
    }

    /// <summary>TransFlag 是否显式声明（用于缺省语义判断）。</summary>
    public bool HasTransFlag => GetAttr("TransFlag") is not null;
}

/// <summary>
/// 单个裁剪区域：由一个或多个 <see cref="ClipArea"/> 围成的裁剪路径。
/// </summary>
public class CT_Clip : OFDElement
{
    public CT_Clip() : base("Clip") { }
    public CT_Clip(XElement xe) : base(xe) { }

    private readonly List<ClipArea> _areas = new();

    public IReadOnlyList<ClipArea> Areas
    {
        get
        {
            if (_areas.Count == 0)
                foreach (var e in GetChildElements("Area"))
                    _areas.Add(new ClipArea(e));
            return _areas;
        }
    }

    /// <summary>追加裁剪子区域。</summary>
    public CT_Clip AddArea(ClipArea area)
    {
        if (area is null) throw new ArgumentNullException(nameof(area));
        _ = Areas;
        _areas.Add(area);
        _el.Add(area.Element);
        return this;
    }
}

/// <summary>
/// 裁剪子区域：裁剪对象（Path / Text）+ 可选绘制参数引用 + 可选 CTM。
/// <para>
/// 规范 GB/T 33190-2016 表 33：Area 用 Path 或 Text 描述裁剪轮廓，CTM 作用于
/// Area 内的 Path/Text。为兼容 NetOfd.Layout 旧写出结构，读取时同时支持 Area 直属
/// <c>Boundary/AbbreviatedData</c>（历史私有写法）。
/// </para>
/// </summary>
public class ClipArea : OFDElement
{
    public ClipArea() : base("Area") { }
    public ClipArea(XElement xe) : base(xe) { }

    /// <summary>引用资源文件中的绘制参数标识（线宽/线帽影响描边裁剪轮廓）。</summary>
    public STRefID? DrawParam
    {
        get
        {
            var v = GetAttr("DrawParam");
            return v is null ? null : STRefID.Parse(v);
        }
        set => SetAttr("DrawParam", value?.Value.ToString());
    }

    /// <summary>针对对象坐标系，对 Area 下包含的 Path/Text 进一步变换。</summary>
    public STArray? CTM
    {
        get
        {
            var v = GetAttr("CTM");
            return v is null ? null : STArray.Parse(v);
        }
        set => SetAttr("CTM", value?.ToString());
    }

    /// <summary>
    /// 裁剪对象（Path / Text），规范写法。未设置时回退到 Area 直属的
    /// Boundary/AbbreviatedData（NetOfd.Layout 历史写法）。
    /// </summary>
    public OFDElement? ClipObject
    {
        get
        {
            // 标准 OFD 子元素为 Path / Text；兼容 CTPath 自身构造出的 PathObject。
            var path = GetChildElement("Path") ?? GetChildElement("PathObject");
            if (path is not null) return new CTPath(path);
            var text = GetChildElement("Text");
            if (text is not null) return new CTText(text);
            return null;
        }
    }

    /// <summary>
    /// 裁剪轮廓路径数据：优先取子节点 Path/Text 的 AbbreviatedData，
    /// 回退 Area 直属 AbbreviatedData（历史兼容）。
    /// </summary>
    public string? AbbreviatedData
    {
        get
        {
            if (ClipObject is CTPath p && p.AbbreviatedData is { Length: > 0 } pd) return pd;
            return GetChildText("AbbreviatedData");
        }
        set
        {
            // 历史兼容写入：无 Path 子节点时写 Area 直属 AbbreviatedData。
            if (ClipObject is CTPath p) p.AbbreviatedData = value;
            else SetChildText("AbbreviatedData", value);
        }
    }

    /// <summary>
    /// 裁剪对象包围盒（历史兼容属性；标准写法位于子节点 Path/Text 上）。
    /// </summary>
    public STBox? Boundary
    {
        get
        {
            if (ClipObject is CTPath p && p.Boundary is not null) return p.Boundary;
            if (ClipObject is CTText t && t.Boundary is not null) return t.Boundary;
            var v = GetAttr("Boundary");
            return v is null ? null : STBox.Parse(v);
        }
        set => SetAttr("Boundary", value?.ToString());
    }
}
