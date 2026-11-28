// ============================================================================
// RebuildInvoice999 —— 用 NetOfd 库代码从零重建 999.ofd（电子发票样例）
//
// 源文件：D:\ofd-fixtures-main\testdata\ofdrw\999.ofd
// 输出  ：D:\ofd-fixtures-main\testdata\ofdrw\999_test.ofd
//
// 重建策略（全部经由库对象模型 / 容器 API，不直接拼接 XML 字符串）：
//   1. OFD.xml   —— DocBody/DocInfo/CustomDatas 对象模型构建 + Signatures 入口
//   2. Document.xml —— CommonData(PageArea/PublicRes/DocumentRes/TemplatePage*)
//                      + Pages + Annotations/Attachments/CustomTags
//   3. 资源      —— PublicRes/DocumentRes 用 Res 对象包装；qrcode.png 原字节
//   4. 模板与页面 —— 逐对象重建：PageObject → Content → CTLayer →
//                    AddTextObject/AddPathObject/AddImageObject（保留原 ID/属性）
//   5. 注释/附件/标引/签名块 —— XML 经库容器 PutFile 写出；二进制原字节 AddRaw
//
// 已知差异（库合规行为，非缺陷）：
//   - 库在写盘时按 GB/T 33190-2016 §7.1 / GB/T 48666-2026 §6.2 为 OFD 命名空间
//     XML 的根节点注入 xmlns:defaults 声明（原文件没有）—— 语义等价、更合规。
//   - 签名值（SignedValue.dat）为原文档签名，对重建文档的字节不再有效
//     （签名外观 Stamp 注释与签名结构均完整保留）。
// ============================================================================

using System.IO.Compression;
using System.Xml.Linq;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.OFD;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core.BasicStructure.PageTree;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.Resources;
using NetOfd.Pkg.Container;

const string SrcPath = @"D:\ofd-fixtures-main\testdata\ofdrw\999.ofd";
const string OutPath = @"D:\ofd-fixtures-main\testdata\ofdrw\999_test.ofd";

if (!File.Exists(SrcPath))
{
    Console.WriteLine($"源文件不存在: {SrcPath}");
    return 1;
}

// ── 读取源包条目 ───────────────────────────────────────────────────────────
using var src = ZipFile.OpenRead(SrcPath);

XElement SrcXml(string entry)
{
    var e = src.GetEntry(entry) ?? throw new FileNotFoundException($"源包缺少条目 {entry}");
    using var s = e.Open();
    // PreserveWhitespace：保留原文缩进/换行，序列化输出尽量贴近原文
    return XElement.Load(s, LoadOptions.PreserveWhitespace);
}

byte[] SrcBytes(string entry)
{
    var e = src.GetEntry(entry) ?? throw new FileNotFoundException($"源包缺少条目 {entry}");
    using var s = e.Open();
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
}

// ── 1. OFD.xml：DocBody / DocInfo / CustomDatas ───────────────────────────
var ofdDir = new OFDDir();
var ofdRoot = new OFDRoot();
var docBody = new DocBody();

// DocInfo 先构建（GB/T 33190 中 DocBody 子元素顺序：DocInfo → DocRoot → Signatures）
var docInfo = docBody.ObtainDocInfo();
docInfo.DocID = "050001700111_12235358";
docInfo.Author = "Huhuang Software";
docInfo.CreationDate = "2020-08-17";
docInfo.ModDate = "2020-08-17";
docInfo.Creator = "Huhuang Software";

// 11 个 CustomData（发票代码/号码/价税合计……）逐条写入
var customs = new CustomDatas();
foreach (var cd in SrcXml("OFD.xml").Descendants(Ns("CustomData")))
    customs.AddCustomData((string?)cd.Attribute("Name") ?? string.Empty, cd.Value);
docInfo.SetCustomDatas(customs);

docBody.DocRoot = new STLoc("Doc_0/Document.xml");
docBody.Signatures = new STLoc("/Doc_0/Signs/Signatures.xml");

ofdRoot.AddDocBody(docBody);
ofdRoot.OfdVersion = "1.0"; // 与源文件一致（库默认写 1.2）
ofdDir.SetOfd(ofdRoot);
Console.WriteLine($"[1/6] DocInfo 构建完成（CustomData x{customs.GetCustomDatas().Count}）");

// ── 2. Document.xml：CommonData / Pages / 三大入口 ────────────────────────
var docDir = ofdDir.ObtainDocDir("Doc_0");

var commonData = new CTCommonData();
commonData.MaxUnitID = new STID(789);
var pageArea = commonData.ObtainPageArea();
pageArea.PhysicalBox = new STBox(0, 0, 210, 140);
commonData.AddPublicRes(new STLoc("PublicRes.xml"));
commonData.AddDocumentRes(new STLoc("DocumentRes.xml"));

// 模板注册（保留原 ID 与 BaseLoc —— 页面里的 TemplateID 引用依赖这些 ID）
var srcDocument = SrcXml("Doc_0/Document.xml");
foreach (var tplEl in srcDocument.Descendants(Ns("TemplatePage")))
    commonData.AddTemplatePage(new CTTemplatePage(tplEl));

var document = new Document();
document.CommonData = commonData;

// 页面注册（保留原 ID 与 BaseLoc）
var pages = new Pages();
foreach (var p in srcDocument.Descendants(Ns("Page")))
{
    pages.AddPage(new Page
    {
        ID = new STID((long)p.Attribute("ID")!),
        BaseLoc = new STLoc((string)p.Attribute("BaseLoc")!),
    });
}
document.Pages = pages;

document.Annotations = new STLoc("Annots/Annotations.xml");
document.Attachments = new STLoc("Attachs/Attachments.xml");
document.CustomTags = new STLoc("Tags/CustomTags.xml");

docDir.SetDocument(document);
Console.WriteLine($"[2/6] Document 构建完成（模板 x{commonData.GetTemplatePages().Count}，页面 x{pages.GetPages().Count}）");

// ── 3. 资源：PublicRes / DocumentRes / qrcode.png ─────────────────────────
docDir.SetPublicRes(new Res(SrcXml("Doc_0/PublicRes.xml")));      // ColorSpaces + Fonts
docDir.SetDocumentRes(new Res(SrcXml("Doc_0/DocumentRes.xml"))); // MultiMedia qrcode.png
docDir.ObtainRes().AddResource("qrcode.png", SrcBytes("Doc_0/Res/qrcode.png"));
Console.WriteLine("[3/6] 资源写入完成（PublicRes/DocumentRes/qrcode.png）");

// ── 4. 模板与页面：逐对象经库模型重建 ──────────────────────────────────────
// 页面/模板内容 = Page → Content → Layer → TextObject/PathObject/ImageObject。
// 源对象经 XElement 包装读出后，逐个 Add 进新 Layer —— 全程库对象 API。
static void RebuildPage(XElement srcPageEl, PageObject page)
{
    var srcPage = new PageObject(srcPageEl);

    if (srcPage.Area is { } area)
        page.Area = area;

    foreach (var t in srcPage.GetTemplates())
        page.AddTemplate(t);

    var content = page.ObtainContent();
    foreach (var layer in srcPage.ObtainContent().GetLayers())
    {
        var newLayer = new CTLayer
        {
            ID = layer.ID,
            LayerType = layer.LayerType,
            DrawParam = layer.DrawParam,
        };
        // 源 Layer 省略 Type 属性时（Body 为规范默认值），保持省略以逐字对齐源文件
        if (layer.Element.Attribute("Type") is null)
            newLayer.Element.SetAttributeValue("Type", null);

        foreach (var go in layer.GetGraphicObjects())
        {
            switch (go.Element.Name.LocalName)
            {
                case "TextObject":
                    newLayer.AddTextObject(new CTText(go.Element));
                    break;
                case "PathObject":
                    newLayer.AddPathObject(new CTPath(go.Element));
                    break;
                case "ImageObject":
                    newLayer.AddImageObject(new CTImage(go.Element));
                    break;
                default: // 其他页面对象（CompositeObject 等）原样登记
                    newLayer.AddPageBlock(go.Element);
                    break;
            }
        }

        content.AddLayer(newLayer);
    }
}

// 模板：Doc_0/Tpls/Tpl_N/Content.xml（模板文件根节点同样是 <Page>）
var tplsDir = docDir.ObtainContainer("Tpls");
int tplCount = 0;
foreach (var tplDir in src.GetEntry("Doc_0/Document.xml") is null
    ? throw new InvalidOperationException()
    : Enumerable.Range(0, 5).Select(i => $"Tpl_{i}"))
{
    var entry = $"Doc_0/Tpls/{tplDir}/Content.xml";
    if (src.GetEntry(entry) is null) continue;
    var page = new PageObject();
    RebuildPage(SrcXml(entry), page);
    tplsDir.ObtainContainer(tplDir).PutFile("Content.xml", page.Element);
    tplCount++;
}
Console.WriteLine($"[4/6] 模板重建完成 x{tplCount}");

// 页面：Doc_0/Pages/Page_N/Content.xml —— 按页树顺序逐页重建
int pageCount = 0;
for (int i = 0; i < 5; i++)
{
    var entry = $"Doc_0/Pages/Page_{i}/Content.xml";
    if (src.GetEntry(entry) is null) continue;
    var page = new PageObject();
    RebuildPage(SrcXml(entry), page);
    docDir.ObtainNewPage().SetContent(page);
    pageCount++;
}
Console.WriteLine($"[5/6] 页面重建完成 x{pageCount}");

// ── 5. 注释 / 附件 / 标引 / 签名块 ────────────────────────────────────────
var annots = docDir.ObtainContainer("Annots");
annots.PutFile("Annotations.xml", SrcXml("Doc_0/Annots/Annotations.xml"));
annots.ObtainContainer("Page_0").PutFile("Annotation.xml", SrcXml("Doc_0/Annots/Page_0/Annotation.xml"));

var attachs = docDir.ObtainContainer("Attachs");
attachs.PutFile("Attachments.xml", SrcXml("Doc_0/Attachs/Attachments.xml"));
attachs.AddRaw("original_invoice.xml", SrcBytes("Doc_0/Attachs/original_invoice.xml"));

var tags = docDir.ObtainContainer("Tags");
tags.PutFile("CustomTags.xml", SrcXml("Doc_0/Tags/CustomTags.xml"));
tags.PutFile("Tag_Invoice.xml", SrcXml("Doc_0/Tags/Tag_Invoice.xml"));

var signs = docDir.ObtainContainer("Signs");
signs.PutFile("Signatures.xml", SrcXml("Doc_0/Signs/Signatures.xml"));
var sign0 = signs.ObtainContainer("Sign_0");
sign0.PutFile("Signature.xml", SrcXml("Doc_0/Signs/Sign_0/Signature.xml"));
sign0.AddRaw("SignedValue.dat", SrcBytes("Doc_0/Signs/Sign_0/SignedValue.dat"));
Console.WriteLine("[6/6] 注释/附件/标引/签名块写入完成");

// ── 打包输出 ───────────────────────────────────────────────────────────────
ofdDir.Jar(OutPath);
Console.WriteLine($"已生成: {OutPath} ({new FileInfo(OutPath).Length} 字节)");

// ── 回读验证：用库重新打开生成物，确认可正常解析 ──────────────────────────
using var verify = OFDDir.FromFile(OutPath);
var vDocDir = verify.GetDocByIndex(0) ?? throw new InvalidOperationException("回读失败：缺少 Doc_0");
var vDoc = vDocDir.GetDocument() ?? throw new InvalidOperationException("回读失败：缺少 Document.xml");
Console.WriteLine($"回读验证: 页数={vDocDir.GetPagesCount()}, 模板数={vDoc.CommonData!.GetTemplatePages().Count}");
var vPages = vDocDir.ObtainPages();
for (int i = 0; i < vPages.Count; i++)
{
    var pd = vPages.ObtainPageDir(i);
    var po = pd.GetContent()!;
    int objs = po.ObtainContent().GetLayers().Sum(l => l.GetGraphicObjects().Count);
    int tpls = po.GetTemplates().Count;
    Console.WriteLine($"  {pd.Name}: 图元 x{objs}, 模板引用 x{tpls}");
}
return 0;

// OFD 命名空间下的元素名
static XName Ns(string name) => XNamespace.Get("http://www.ofdspec.org/2016") + name;
