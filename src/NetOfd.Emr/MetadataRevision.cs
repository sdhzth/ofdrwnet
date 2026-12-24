namespace NetOfd.Emr;

/// <summary>
/// 元数据修订记录（GB/T 48666—2026 表 1「DocInfo_N.xml，使用元数据修订时才出现」）。
/// <para>
/// 每次著录或加工操作产生一条修订记录，生成器据此写出 Doc_0/DocInfo_N.xml。
/// 修订内容以用户自定义元数据（CustomDatas，GB/T 33190 7.4.2）方式承载，
/// 不改写 OFD.xml 的 DocInfo 主体，避免破坏既有签名保护范围。
/// </para>
/// </summary>
public sealed class MetadataRevision
{
    /// <summary>修订操作名称，例如「病案首页著录」「质控加工」。</summary>
    public required string Operation { get; init; }

    /// <summary>修订时间（yyyy-MM-dd HH:mm:ss）；为 null 时使用文档签名时间。</summary>
    public string? RevisionDate { get; init; }

    /// <summary>修订人/责任者。</summary>
    public string? Operator { get; init; }

    /// <summary>修订说明（可选）。</summary>
    public string? Summary { get; init; }

    /// <summary>修订后的元数据项（写入 CustomDatas/CustomData）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Fields { get; init; }
        = Array.Empty<KeyValuePair<string, string>>();
}
