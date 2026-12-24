namespace NetOfd.Emr;

/// <summary>
/// 外部附件描述（GB/T 48666—2026 7.4b/c）。
/// <para>
/// 与 NetOfd.Layout.Edit.Attachment 不同，外部附件的内容不写入 OFD 虚拟容器，
/// 仅在 Attachments.xml 的 Attachment 节点下记录外部路径与 SM3 杂凑值，
/// 符合附录 A 的 Extension 扩展机制及行业惯例（外部附件路径与杂凑值保存在文档中）。
/// </para>
/// </summary>
public sealed class ExternalAttachment
{
    /// <summary>附件名称（必填，文档内唯一）。</summary>
    public required string Name { get; init; }

    /// <summary>
    /// 外部文件位置（必填）。可为绝对 URI（http/https/file）或相对路径。
    /// 该值仅作为引用记录，生成器不会读取或嵌入该文件。
    /// </summary>
    public required string Location { get; init; }

    /// <summary>附件格式（可选，如 DICOM/PNG/MP4）。</summary>
    public string? Format { get; init; }

    /// <summary>
    /// 外部文件本地路径（可选）。提供时生成器计算其 SM3 杂凑值写入文档；
    /// 不提供时不写杂凑值（阅读端无法校验完整性，不推荐）。
    /// </summary>
    public string? LocalFilePath { get; init; }

    /// <summary>附件用途（可选，默认 none）。</summary>
    public string? Usage { get; init; }

    /// <summary>附件摘要（可选）。</summary>
    public string? Summary { get; init; }
}
