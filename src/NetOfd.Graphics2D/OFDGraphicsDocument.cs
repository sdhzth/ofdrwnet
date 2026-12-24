using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using NetOfd.Core;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core.BasicStructure.PageTree;
using NetOfd.Core.Attachment;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Core.Resources;
using NetOfd.Pkg.Container;

namespace NetOfd.Graphics2D;

/// <summary>
/// OFD 图形文档（替代 Java OFDGraphicsDocument）
/// 通过 AWT Graphics2D API 创建 OFD 文档。
/// </summary>
public class OFDGraphicsDocument : IDisposable
{
    private readonly string? _outPath;
    private readonly Stream? _outStream;
    private bool _closed = false;
    private long _maxUnitId = 0;

    /// <summary>虚拟容器根目录</summary>
    internal OFDDir OfdDir { get; }

    /// <summary>文档子目录</summary>
    internal DocDir DocDir { get; }

    /// <summary>资源管理器</summary>
    internal ResManagerG2D ResMgr { get; }

    /// <summary>创建 OFD 图形文档，输出到文件</summary>
    public OFDGraphicsDocument(string outPath)
    {
        _outPath = outPath ?? throw new ArgumentNullException(nameof(outPath));
        OfdDir = OFDDir.NewOFD();
        DocDir = OfdDir.ObtainDocDir("Doc_0");
        ResMgr = new ResManagerG2D(this);
        InitDoc();
    }

    /// <summary>创建 OFD 图形文档，输出到流</summary>
    public OFDGraphicsDocument(Stream outStream)
    {
        _outStream = outStream ?? throw new ArgumentNullException(nameof(outStream));
        OfdDir = OFDDir.NewOFD();
        DocDir = OfdDir.ObtainDocDir("Doc_0");
        ResMgr = new ResManagerG2D(this);
        InitDoc();
    }

    private void InitDoc()
    {
        // 初始化文档默认 A4 大小
        var doc = DocDir.ObtainDocument();
        var cd = doc.ObtainCommonData();
        cd.PageArea = new CT_PageArea
        {
            PhysicalBox = new STBox(0, 0, 210, 297),
            ApplicationBox = new STBox(0, 0, 210, 297)
        };
        DocDir.SetDocument(doc);
    }

    /// <summary>创建新页面（默认 210×297mm A4）</summary>
    public OFDGraphics2D NewPage(double width = 210, double height = 297)
    {
        // 创建新 Page 目录（Page_0、Page_1 …）
        var pageDir = DocDir.ObtainNewPage();

        // 创建 PageObject，设置页面大小
        var pageObj = new PageObject();
        pageObj.Area = new CT_PageArea
        {
            PhysicalBox = new STBox(0, 0, width, height),
            ApplicationBox = new STBox(0, 0, width, height)
        };
        pageDir.SetContent(pageObj);

        // 将页面引用写入 Document.xml 的 Pages 列表
        var doc = DocDir.ObtainDocument();
        var pagesList = doc.ObtainPages();

        var pageId = NewId();
        // pageDir.Name = "Page_0" / "Page_1" …
        var pageLoc = $"Pages/{pageDir.Name}/Content.xml";
        var pageRef = new Page
        {
            ID = new STID(pageId),
            BaseLoc = new STLoc(pageLoc)
        };
        pagesList.AddPage(pageRef);
        DocDir.SetDocument(doc);

        // 创建图形绘制上下文（图层实时写入 pageDir 内部的 PageObject）
        var g2d = new OFDGraphics2D(this, pageDir, width, height);
        return g2d;
    }

    /// <summary>生成新对象 ID（线程安全不是目标，单线程使用）</summary>
    public long NewId() => ++_maxUnitId;

    /// <summary>注册字体</summary>
    internal STRefID RegisterFont(string fontName) => ResMgr.RegisterFont(fontName);

    /// <summary>添加图片资源（按内容去重，对齐 Java 2.5.x 摘要去重策略）</summary>
    public OFDMedia AddImage(string filePath) => ResMgr.AddImage(filePath);

    /// <summary>
    /// 添加图片字节资源（PDF 图片直通/PNG 编码结果均走此入口）。
    /// <paramref name="formatHint"/> 为编码格式（PNG/JPEG）；资源按内容摘要命名并去重。
    /// </summary>
    public OFDMedia AddImage(byte[] bytes, string formatHint = "PNG") => ResMgr.AddImage(bytes, formatHint);

    /// <summary>添加绘制参数</summary>
    public STRefID AddDrawParam(CT_DrawParam dp) => ResMgr.AddDrawParam(dp);

    /// <summary>
    /// 添加附件文件（对应 Java OFDGraphicsDocument.addAttachment(Path)）。
    /// 自动生成 CTAttachment 元数据（名称、大小 KB、创建时间、对象 ID），
    /// 文件字节写入 Doc_0/Res 并在 Document.xml 挂 Attachments 入口。
    /// <para>返回附件对象 ID（ST_ID 字符串）。</para>
    /// </summary>
    public string AddAttachment(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("附件文件不存在", filePath);

        string fileName = Path.GetFileName(filePath);
        var bytes = File.ReadAllBytes(filePath);
        var att = new CTAttachment
        {
            Name = fileName,
            CreationDate = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Size = Math.Round(bytes.Length / 1024d, 3),
            ID = new STID(NewId()).Value.ToString(),
        };
        return AddAttachment(att, new MemoryStream(bytes, writable: false));
    }

    /// <summary>
    /// 按自定义元数据添加附件（对应 Java OFDGraphicsDocument.addAttachment(CT_Attachment, InputStream)）。
    /// 同名资源覆盖；返回附件对象 ID。
    /// </summary>
    public string AddAttachment(CTAttachment attachment, Stream input)
    {
        if (attachment is null) throw new ArgumentNullException(nameof(attachment));
        if (input is null) throw new ArgumentNullException(nameof(input));
        if (string.IsNullOrWhiteSpace(attachment.Name))
            throw new ArgumentException("附件名称不能为空", nameof(attachment));

        var res = DocDir.ObtainRes();
        string fileName = Path.GetFileName(attachment.Name);
        using var ms = new MemoryStream();
        input.CopyTo(ms);
        byte[] data = ms.ToArray();
        res.AddResource(fileName, data);
        attachment.Size = Math.Round(data.Length / 1024d, 3);
        attachment.FileLoc = new STLoc($"/Doc_0/Res/{fileName}");
        if (string.IsNullOrEmpty(attachment.Element.Attribute("ID")?.Value))
            attachment.ID = new STID(NewId()).Value.ToString();

        var attachments = ReadAttachments() ?? new Attachments();
        attachments.AddAttachment(attachment);
        DocDir.PutFile("Attachments.xml", attachments.Element);

        var doc = DocDir.ObtainDocument();
        doc.Attachments = new STLoc("Attachments.xml");
        DocDir.SetDocument(doc);
        return attachment.ID;
    }

    private Attachments? ReadAttachments()
    {
        var e = DocDir.GetFile("Attachments.xml");
        return e is null ? null : new Attachments(e);
    }

    /// <summary>关闭文档并写出 OFD 文件</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;

        // 更新 MaxUnitID
        var doc = DocDir.ObtainDocument();
        doc.ObtainCommonData().MaxUnitID = new STID(_maxUnitId);
        DocDir.SetDocument(doc);

        // 写 OFD.xml 根
        var ofdRoot = OfdDir.ObtainOfd();
        var docBody = ofdRoot.ObtainDocBody();
        docBody.DocRoot = new STLoc("Doc_0/Document.xml");
        OfdDir.SetOfd(ofdRoot);

        // 打包输出
        if (_outPath != null)
            OfdDir.Jar(_outPath);
        else if (_outStream != null)
            OfdDir.Jar(_outStream);
    }

    public void Dispose() => Close();

    /// <summary>快捷创建文档</summary>
    public static OFDGraphicsDocument Create(string outPath) => new(outPath);
}

// ──────────────────────────────────────────────────────────
//  OFDMedia - 媒体资源描述
// ──────────────────────────────────────────────────────────
/// <summary>OFD 媒体资源描述</summary>
public class OFDMedia
{
    public long Id { get; internal set; }
    public string FileName { get; internal set; } = "";
    public string Format { get; internal set; } = "PNG";
    public int Width { get; internal set; }
    public int Height { get; internal set; }

    public STRefID RefID => new STRefID(Id);
}

// ──────────────────────────────────────────────────────────
//  ResManagerG2D - 资源管理器（内部）
// ──────────────────────────────────────────────────────────
internal class ResManagerG2D
{
    private readonly OFDGraphicsDocument _doc;
    private readonly Dictionary<string, STRefID> _fontCache = new();
    private readonly Dictionary<string, long> _mediaCache = new();
    private readonly Dictionary<int, STRefID> _drawParamCache = new();

    public ResManagerG2D(OFDGraphicsDocument doc) { _doc = doc; }

    public STRefID RegisterFont(string fontName)
    {
        if (_fontCache.TryGetValue(fontName, out var existing))
            return existing;

        var font = new Core.PageDescription.Font.CT_Font
        {
            FontName = fontName,
            FamilyName = fontName
        };
        var resId = _doc.NewId();
        font.ID = new STID(resId);

        var pubRes = _doc.DocDir.ObtainPublicRes();
        pubRes.AddFont(font);
        _doc.DocDir.SetPublicRes(pubRes);

        var fontRef = new STRefID(resId);
        _fontCache[fontName] = fontRef;
        return fontRef;
    }

    public OFDMedia AddImage(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("图片文件不存在", filePath);
        var ext = Path.GetExtension(filePath).TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "PNG";
        return AddImage(File.ReadAllBytes(filePath), ext);
    }

    /// <summary>
    /// 按内容摘要写入图片资源：同一摘要只写一份文件、只注册一次 CT_MultiMedia，
    /// 多页复用同一个 ResourceID（对齐 Java OFDGraphicsDocument 的 SM3 去重语义）。
    /// </summary>
    public OFDMedia AddImage(byte[] imgBytes, string formatHint)
    {
        if (imgBytes is null || imgBytes.Length == 0)
            throw new ArgumentException("图片字节为空", nameof(imgBytes));

        var format = string.IsNullOrWhiteSpace(formatHint) ? "PNG" : formatHint.TrimStart('.').ToUpperInvariant();
        // SHA256 摘要作为资源名：内容相同 → 同名 → 天然复用（Java 用 SM3，语义等价）。
        var digest = Convert.ToHexString(SHA256.HashData(imgBytes)).ToLowerInvariant();
        if (_mediaCache.TryGetValue(digest, out var existingId))
            return new OFDMedia { Id = existingId, FileName = digest + "." + format.ToLowerInvariant(), Format = format };

        var fileName = digest + "." + format.ToLowerInvariant();
        var resDir = _doc.DocDir.ObtainRes();
        resDir.AddResource(fileName, imgBytes);

        var resId = _doc.NewId();
        _mediaCache[digest] = resId;

        // 读取图片尺寸（PNG/JPEG 纯托管解析，不依赖 System.Drawing）
        var (w, h) = ReadImageSize(imgBytes, format);

        // 注册到资源 XML
        var mm = new CT_MultiMedia
        {
            ID = new STID(resId),
            Type = "Image",
            Format = format,
            MediaFile = new STLoc(fileName)
        };
        var docRes = _doc.DocDir.ObtainDocumentRes();
        // AddResource 写入 Doc_0/Res/，DocumentRes.xml 必须声明 BaseLoc="Res"，
        // 否则 Reader 按 Doc_0/ 直接解析媒体文件而找不到（图片图元渲染为空白）。
        docRes.BaseLoc ??= new STLoc("Res");
        docRes.AddMultiMedia(mm);
        _doc.DocDir.SetDocumentRes(docRes);
        // 关键：Document.xml 的 CommonData 必须显式登记 DocumentRes，
        // 否则 OFDReader 的资源枚举不会加载该文件，所有 ImageObject 渲染为空白。
        var doc = _doc.DocDir.ObtainDocument();
        var common = doc.ObtainCommonData();
        if (common.DocumentResList.Count == 0)
            common.AddDocumentRes(new STLoc("DocumentRes.xml"));
        _doc.DocDir.SetDocument(doc);

        return new OFDMedia
        {
            Id = resId,
            FileName = fileName,
            Format = mm.Format ?? "PNG",
            Width = w,
            Height = h
        };
    }

    public STRefID AddDrawParam(CT_DrawParam dp)
    {
        var key = dp.GetHashCode();
        if (_drawParamCache.TryGetValue(key, out var existing)) return existing;
        var resId = _doc.NewId();
        var refId = new STRefID(resId);
        _drawParamCache[key] = refId;
        return refId;
    }

    /// <summary>读取图片宽高：PNG 直接读 IHDR，JPEG 扫描 SOF 标记（纯托管）。</summary>
    private static (int w, int h) ReadImageSize(byte[] data, string format)
    {
        if (format.Equals("JPEG", StringComparison.OrdinalIgnoreCase) ||
            format.Equals("JPG", StringComparison.OrdinalIgnoreCase))
            return ReadJpegSize(data);
        return ReadPngSize(data);
    }

    /// <summary>读取 PNG 图片宽高（大端 offset=16/20）</summary>
    private static (int w, int h) ReadPngSize(byte[] data)
    {
        if (data.Length < 24) return (0, 0);
        // PNG magic: 89 50 4E 47 0D 0A 1A 0A
        if (data[0] != 0x89 || data[1] != 0x50) return (0, 0);
        int w = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        int h = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
        return (w, h);
    }

    /// <summary>
    /// 读取 JPEG 宽高：扫描 SOF0/SOF1/SOF2/SOF3/SOF5-7/SOF9-11/SOF13-15 段。
    /// 段结构：FF Cn len(2) precision(1) height(2) width(2) components(1)…
    /// </summary>
    private static (int w, int h) ReadJpegSize(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return (0, 0);
        int i = 2;
        while (i + 4 < data.Length)
        {
            if (data[i] != 0xFF) { i++; continue; }
            while (i < data.Length && data[i] == 0xFF) i++;
            if (i >= data.Length) break;
            byte marker = data[i++];
            if (marker is 0xD8 or 0xD9 or 0x01 || marker is >= 0xD0 and <= 0xD7) continue;
            if (i + 2 > data.Length) break;
            int len = (data[i] << 8) | data[i + 1];
            if (len < 2 || i + len > data.Length) break;
            bool sof = marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7
                                 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;
            if (sof && len >= 7)
            {
                int h = (data[i + 3] << 8) | data[i + 4];
                int w = (data[i + 5] << 8) | data[i + 6];
                return (w, h);
            }
            i += len;
        }
        return (0, 0);
    }
}
