using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.Annotation;
using NetOfd.Core.CustomTags;
using NetOfd.Core.BasicStructure.Doc.Permission;
using NetOfd.Core.BasicType;
using NetOfd.Layout.Element;
using NetOfd.Layout.Element.Canvas;

namespace NetOfd.Layout.Edit;

/// <summary>
/// 批量编辑会话：多次编辑共享同一内存 ZIP 映射，<see cref="Save()"/> 时一次性写回。
/// <para>
/// 相比逐次调用各编辑器（每次完整 zip 重写），批量场景（如为上百页添加批注）
/// 只做一次落盘，开销从 O(N×文件大小) 降为 O(1×文件大小)：
/// <code>
/// using (var session = OfdEditSession.Open(ofdBytes))
/// {
///     for (int p = 1; p &lt;= session.PageCount; p++)
///         session.AddAnnotation(p, annotation);
///     session.AddVersion("批注定稿");
///     ofdBytes = session.Save();
/// }
/// </code>
/// 对应 Java: ofdrw 的 OFDDoc 常驻编辑模式（close 时统一打包）。
/// </para>
/// <para>注意：<see cref="IDisposable.Dispose"/> 不会隐式保存——落盘必须显式调用 <see cref="Save()"/>；
/// using 块仅用于限定会话作用域。</para>
/// </summary>
public sealed class OfdEditSession : IDisposable
{
    private readonly Dictionary<string, byte[]> _map;

    // ── 事务 / 撤销重做（页 XML + 资源映射快照粒度） ─────────────
    private readonly List<Snapshot> _undo = new();
    private readonly List<Snapshot> _redo = new();
    private Snapshot? _transactionBase;
    private int _historyLimit = 32;
    private int _revision;

    private sealed class Snapshot
    {
        public required Dictionary<string, byte[]> Map { get; init; }
        public required int Revision { get; init; }
    }

    private OfdEditSession(Dictionary<string, byte[]> map) => _map = map;

    private static Dictionary<string, byte[]> CloneMap(Dictionary<string, byte[]> map)
    {
        var copy = new Dictionary<string, byte[]>(map.Count, StringComparer.Ordinal);
        foreach (var kv in map)
            copy[kv.Key] = (byte[])kv.Value.Clone();
        return copy;
    }

    private void Restore(Snapshot snapshot)
    {
        _map.Clear();
        foreach (var kv in snapshot.Map)
            _map[kv.Key] = (byte[])kv.Value.Clone();
        _revision = snapshot.Revision;
    }

    private void CaptureUndo()
    {
        // 显式事务中由 Commit() 统一记录事务前基线，避免每次编辑各产生一条撤销记录
        if (_transactionBase is not null) return;
        var snap = new Snapshot { Map = CloneMap(_map), Revision = _revision };
        _undo.Add(snap);
        while (_undo.Count > _historyLimit)
            _undo.RemoveAt(0);
        _redo.Clear();
        _revision++;
    }

    /// <summary>当前修订号（初始 0，每次已提交的编辑/撤销/重做递增或回退）。</summary>
    public int Revision => _revision;

    /// <summary>撤销栈深度。</summary>
    public int UndoCount => _undo.Count;

    /// <summary>重做栈深度。</summary>
    public int RedoCount => _redo.Count;

    /// <summary>历史快照上限（默认 32，最小 1）。调小会立即裁剪旧的撤销记录。</summary>
    public int HistoryLimit
    {
        get => _historyLimit;
        set
        {
            if (value < 1) throw new ArgumentOutOfRangeException(nameof(value));
            _historyLimit = value;
            while (_undo.Count > _historyLimit)
                _undo.RemoveAt(0);
        }
    }

    /// <summary>是否处于显式事务中。</summary>
    public bool InTransaction => _transactionBase is not null;

    /// <summary>开始事务：记录当前 _map 快照，事务内的多次编辑在 <see cref="Commit"/> 时只产生一条撤销记录。</summary>
    public OfdEditSession BeginTransaction()
    {
        if (_transactionBase is not null)
            throw new InvalidOperationException("已处于事务中，请先 Commit 或 Rollback");
        _transactionBase = new Snapshot { Map = CloneMap(_map), Revision = _revision };
        return this;
    }

    /// <summary>提交事务：把事务前的状态写入撤销栈。</summary>
    public OfdEditSession Commit()
    {
        var baseline = _transactionBase ?? throw new InvalidOperationException("当前没有活动事务");
        _transactionBase = null;
        _undo.Add(baseline);
        while (_undo.Count > _historyLimit)
            _undo.RemoveAt(0);
        _redo.Clear();
        _revision++;
        return this;
    }

    /// <summary>回滚事务：把 _map 恢复到 BeginTransaction 时的状态，不影响既有撤销/重做栈。</summary>
    public OfdEditSession Rollback()
    {
        var baseline = _transactionBase ?? throw new InvalidOperationException("当前没有活动事务");
        _transactionBase = null;
        Restore(baseline);
        return this;
    }

    /// <summary>撤销上一条已提交编辑或事务。无历史时返回 false。</summary>
    public bool Undo()
    {
        if (_undo.Count == 0) return false;
        var current = new Snapshot { Map = CloneMap(_map), Revision = _revision };
        _redo.Add(current);
        var prev = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Restore(prev);
        return true;
    }

    /// <summary>重做最近一次撤销。无重做记录时返回 false。</summary>
    public bool Redo()
    {
        if (_redo.Count == 0) return false;
        var current = new Snapshot { Map = CloneMap(_map), Revision = _revision };
        _undo.Add(current);
        var next = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Restore(next);
        return true;
    }

    /// <summary>清空撤销/重做历史（不影响当前文档内容）；若处于事务中先回滚。</summary>
    public OfdEditSession ClearHistory()
    {
        if (_transactionBase is not null) Rollback();
        _undo.Clear();
        _redo.Clear();
        return this;
    }

    /// <summary><inheritdoc/> 无非托管资源；不会隐式保存，落盘请调用 <see cref="Save()"/>。</summary>
    public void Dispose()
    {
    }

    /// <summary>从 OFD 字节打开会话。</summary>
    public static OfdEditSession Open(byte[] inputOfd) => new(ZipMapIO.ReadZip(inputOfd));

    /// <summary>从 OFD 文件路径打开会话。</summary>
    public static OfdEditSession Open(string inputPath) => new(ZipMapIO.ReadZip(inputPath));

    // ── 查询 ─────────────────────────────────────────────────────

    /// <summary>文档总页数。</summary>
    public int PageCount => GetDocumentPages();

    /// <summary>读取全部版本入口。</summary>
    public IReadOnlyList<NetOfd.Core.Versions.Version> GetVersions()
        => OfdVersioner.GetVersionsCore(_map);

    /// <summary>读取全部自定义标引及其内容。</summary>
    public IReadOnlyList<(CustomTag Tag, byte[] Content)> GetCustomTags()
        => OfdTagger.GetCustomTagsCore(_map);

    // ── 编辑（流式 API） ─────────────────────────────────────────

    /// <summary>向指定页（1 起）添加注释。</summary>
    public OfdEditSession AddAnnotation(int pageNumber, Annotation annotation)
    {
        CaptureUndo();
        OfdAnnotator.AddAnnotationCore(_map, pageNumber, new[] { annotation });
        return this;
    }

    /// <summary>向指定页（1 起）批量添加注释。</summary>
    public OfdEditSession AddAnnotations(int pageNumber, IReadOnlyList<Annotation> annotations)
    {
        CaptureUndo();
        OfdAnnotator.AddAnnotationCore(_map, pageNumber, annotations);
        return this;
    }

    /// <summary>向指定页追加一段富文本（逐段绘制，置于顶层）。</summary>
    public OfdEditSession AddRichText(int pageNumber, RichTextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CaptureUndo();
        foreach (var paragraph in document.BuildParagraphs())
            OfdEditor.AddContentCore(_map, pageNumber, new RichTextDocument.ParagraphDrawer(paragraph));
        return this;
    }

    /// <summary>替换指定页内容并追加重排后的富文本（页级替换：清空该页原有 Content 再写新内容）。</summary>
    public OfdEditSession ReplaceRichText(int pageNumber, RichTextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        CaptureUndo();
        OfdEditor.ReplacePageContentCore(_map, pageNumber, document.BuildParagraphs()
            .Select(p => (IDrawer)new RichTextDocument.ParagraphDrawer(p)).ToList());
        return this;
    }

    /// <summary>向指定页追加绘制内容（置于最顶层）。</summary>
    public OfdEditSession AddContent(int pageNumber, IDrawer drawer)
    {
        CaptureUndo();
        OfdEditor.AddContentCore(_map, pageNumber, drawer);
        return this;
    }

    /// <summary>
    /// 向指定页（1 起）添加水印：平铺绘制到该页最上层图层（对齐 Java edit.Watermark）。
    /// 页码越界时抛异常（与 <see cref="AddContent"/> 同语义）。
    /// </summary>
    public OfdEditSession AddWatermark(Watermark watermark, int pageNumber)
    {
        CaptureUndo();
        OfdEditor.AddWatermarkCore(_map, watermark, pageNumber);
        return this;
    }

    /// <summary>向所有页添加水印（逐页平铺）。</summary>
    public OfdEditSession AddWatermarkAllPages(Watermark watermark)
    {
        for (int p = 1; p <= PageCount; p++)
            OfdEditor.AddWatermarkCore(_map, watermark, p);
        return this;
    }

    /// <summary>
    /// 向登记区域（AreaHolderBlocks.xml）填充内容：绘制图元挂入该区域登记的空 PageBlock
    /// （对齐 Java AreaHolderContext.get + Canvas.setPreferBlock）。区域不存在或占位无效时本会话不变。
    /// </summary>
    /// <returns>true=已填充；false=区域不存在（不抛错，同 Java get 返回 null）。</returns>
    public bool FillAreaHolder(string areaName, IDrawer drawer)
        { CaptureUndo(); return OfdEditor.FillAreaHolderCore(_map, areaName, drawer); }

    /// <summary>
    /// 向登记区域填充「单元格化」内容（对齐 Java <c>AreaHolderContext.getCell(name)</c>）：
    /// 自动以区域边界构造 <see cref="CellContentDrawer"/> 并交由 <paramref name="configure"/> 设置
    /// 文字/样式，绘制挂入该区域登记的空 PageBlock。区域不存在或占位无效时本会话不变。
    /// </summary>
    /// <returns>true=已填充；false=区域不存在（不抛错，同 Java get 返回 null）。</returns>
    public bool FillAreaHolder(string areaName, Action<CellContentDrawer> configure)
        { CaptureUndo(); return OfdEditor.FillAreaHolderCellCore(_map, areaName, configure); }

    /// <summary>查询登记区域边界。返回 false=区域不存在或边界无效。</summary>
    public bool TryGetAreaHolder(string areaName, out STBox boundary)
        => OfdEditor.TryGetAreaHolderCore(_map, areaName, out boundary);

    /// <summary>追加空白页，返回新页码（1 起）。</summary>
    public int AppendPage() { CaptureUndo(); return OfdEditor.AppendPageCore(_map); }

    /// <summary>
    /// 在末页之后追加一组流式元素（对齐 <see cref="OfdEditor.AddStream(byte[], System.Collections.Generic.IEnumerable{Div}, out byte[])"/>）：
    /// 从末页已有内容底部续写，超出则自动分页。会话内通过 zip 往返复用编辑态（一次落盘成本）。
    /// </summary>
    public OfdEditSession AddStream(IEnumerable<Div> elements)
    {
        CaptureUndo();
        var bytes = ZipMapIO.WriteZipToBytes(_map);
        OfdEditor.AddStream(bytes, elements, out var outBytes);
        _map.Clear();
        foreach (var kv in ZipMapIO.ReadZip(outBytes))
            _map[kv.Key] = kv.Value;
        return this;
    }

    /// <summary>添加附件。</summary>
    public OfdEditSession AddAttachment(Attachment attachment)
    {
        CaptureUndo();
        OfdAttacher.AddAttachmentCore(_map, attachment);
        return this;
    }

    /// <summary>删除指定名称的附件。</summary>
    public OfdEditSession DeleteAttachment(string name)
    {
        CaptureUndo();
        OfdAttacher.DeleteAttachmentCore(_map, name);
        return this;
    }

    /// <summary>添加自定义标引。</summary>
    public OfdEditSession AddCustomTag(string typeId, byte[] tagFileContent,
        string? nameSpace = null, string? schemaLoc = null)
    {
        CaptureUndo();
        OfdTagger.AddCustomTagCore(_map, typeId, tagFileContent, nameSpace, schemaLoc);
        return this;
    }

    /// <summary>创建版本快照，返回版本序号（1 起）。</summary>
    public int AddVersion(string versionName) { CaptureUndo(); return OfdVersioner.AddVersionCore(_map, versionName); }

    /// <summary>设置文档视图首选项（Document/VPreferences）。</summary>
    public OfdEditSession SetVPreferences(CT_VPreferences preferences)
    {
        CaptureUndo();
        OfdPreferencesEditor.SetVPreferencesCore(_map, preferences);
        return this;
    }

    /// <summary>设置文档权限声明（Document/Permissions）。</summary>
    public OfdEditSession SetPermissions(CT_Permission permissions)
    {
        CaptureUndo();
        OfdPreferencesEditor.SetPermissionsCore(_map, permissions);
        return this;
    }
    /// <summary>一次性设置视图首选项与权限声明（任一可为 null 表示不改动）。</summary>
    public OfdEditSession SetPreferences(CT_VPreferences? preferences, CT_Permission? permissions)
    {
        if (preferences is null && permissions is null) return this;
        CaptureUndo();
        if (preferences is not null) OfdPreferencesEditor.SetVPreferencesCore(_map, preferences);
        if (permissions is not null) OfdPreferencesEditor.SetPermissionsCore(_map, permissions);
        return this;
    }
    /// <summary>移除文档视图首选项。</summary>
    public OfdEditSession RemoveVPreferences()
    {
        CaptureUndo();
        OfdPreferencesEditor.RemoveVPreferencesCore(_map);
        return this;
    }
    /// <summary>移除文档权限声明。</summary>
    public OfdEditSession RemovePermissions()
    {
        CaptureUndo();
        OfdPreferencesEditor.RemovePermissionsCore(_map);
        return this;
    }

    // ── 落盘 ─────────────────────────────────────────────────────

    /// <summary>写回为 OFD 字节。会话仍可继续使用（继续编辑后再次 Save）。</summary>
    public byte[] Save() => ZipMapIO.WriteZipToBytes(_map);

    /// <summary>写回为 OFD 字节，按 <paramref name="compression"/> 对图片与 ZIP 做输出压缩。</summary>
    public byte[] Save(CompressionOptions compression) => ZipMapIO.WriteZipToBytes(_map, compression);

    /// <summary>写回至指定路径。</summary>
    public void Save(string outputPath) => ZipMapIO.WriteZip(outputPath, _map);

    /// <summary>写回至指定路径，按 <paramref name="compression"/> 做输出压缩。</summary>
    public void Save(string outputPath, CompressionOptions compression)
        => ZipMapIO.WriteZip(outputPath, _map, compression);

    // ── 内部 ─────────────────────────────────────────────────────

    private int GetDocumentPages()
    {
        foreach (var kv in _map)
        {
            if (!kv.Key.EndsWith("/Document.xml", StringComparison.Ordinal)) continue;
            var doc = XDocumentLoad(kv.Value);
            var pages = doc.Descendants().First(e => e.Name.LocalName == "Pages");
            return pages.Elements().Count(e => e.Name.LocalName == "Page");
        }
        throw new InvalidOperationException("错误的OFD结构，缺少 Document.xml 文件");
    }

    private static XDocument XDocumentLoad(byte[] bytes)
        => XDocument.Parse(System.Text.Encoding.UTF8.GetString(bytes));
}
