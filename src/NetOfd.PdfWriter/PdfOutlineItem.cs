namespace NetOfd.PdfWriter;

/// <summary>
/// PDF 大纲（书签）项。标题按 UTF-16BE 写入，目标为 PDF Dest 数组
/// （如 <c>[pageRef /XYZ 28.35 100 0]</c>），子节点形成层级书签树。
/// </summary>
public sealed class PdfOutlineItem
{
    public string Title { get; }
    public bool Expanded { get; set; } = true;
    public PdfArray? Destination { get; set; }
    public List<PdfOutlineItem> Children { get; } = new();

    public PdfOutlineItem(string title) => Title = title ?? string.Empty;

    /// <summary>链式添加子节点，返回子节点以便继续设置目标。</summary>
    public PdfOutlineItem AddChild(PdfOutlineItem child)
    {
        Children.Add(child);
        return child;
    }
}
