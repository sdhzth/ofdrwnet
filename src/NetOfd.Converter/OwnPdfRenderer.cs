using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core;
using NetOfd.Core.Annotation.PageAnnot;
using NetOfd.Core.CompositeObj;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Reader;
using NetOfd.Reader.Model;
using NetOfd.PdfWriter;

namespace NetOfd.Converter;

/// <summary>
/// 零第三方依赖的 OFD→PDF 渲染器：使用自研 <see cref="NetOfd.PdfWriter"/> 引擎，
/// 文字以 CID + Tj + ToUnicode 写入，TrueType 字体按需子集化。
/// <para>
/// 业务逻辑（DeltaY-only 竖排标签、¥ 回退、CTM 变换、图层 Alpha）与旧
/// <c>NativePdfRenderer</c> 保持一致，仅绘图 API 换成自研引擎。
/// </para>
/// </summary>
public static class OwnPdfRenderer
{
    /// <summary>
    /// 合成粗体的描边线宽（相对字号 em）：对齐参考 PDF 的 2 Tr 伪粗体（0.928pt / 51.02pt ≈ 0.0182）。
    /// </summary>
    private const double FakeBoldStrokeEm = 0.0182;
    /// <summary>渲染一整页。</summary>
    public static void RenderPage(NativePdfCanvas canvas,
        PageObject page,
        ResourceManage resMgt,
        ConverterOptions opts,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates = null,
        IReadOnlyList<(STBox Boundary, byte[] Picture, string PictureType)>? stamps = null,
        IReadOnlyList<AnnotionEntity>? annots = null)
    {
        if (page is null) return;
        canvas.Save();
        try
        {
            foreach (var (_, tplPage) in templates ?? Array.Empty<(LayerType, PageObject)>())
            {
                if (tplPage?.Content is null) continue;
                DrawTemplatePage(canvas, tplPage, resMgt, opts);
            }
            var content = page.Content;
            if (content is not null)
                foreach (var layer in content.GetLayers())
                    DrawLayer(canvas, layer, resMgt, opts);
            // 页面注释外观（电子印章 / 水印等）：图层之后、签名印章贴图之前，
            // 与光栅 OfdPageRenderer.RenderToCore 顺序一致。此前 native PDF 路径缺失该步，
            // 导出 PDF 丢注释水印（ano.ofd 参考 PDF 有水印而输出无水印）。
            if (annots is not null && annots.Count > 0)
                DrawAnnots(canvas, annots, resMgt, opts);
            if (stamps is not null)
                foreach (var (boundary, picture, pictureType) in stamps)
                {
                    // P1-P7：印章统一以 /BM /Darken 绘制（对齐 Java PDFExporter.drawSealStamps）。
                    // 白底 RGB 印章用 Darken 可避免白色方块盖住页面背景。
                    canvas.Save();
                    try
                    {
                        canvas.SetBlendMode("Darken");
                        OwnPdfImageRenderer.DrawStamp(canvas, picture, boundary, opts.PPM, pictureType);
                    }
                    finally { canvas.Restore(); }
                }
        }
        finally { canvas.Restore(); }
    }

    private static void DrawTemplatePage(NativePdfCanvas canvas, PageObject tplPage,
        ResourceManage resMgt, ConverterOptions opts)
    {
        var content = tplPage.Content;
        if (content is null) return;
        foreach (var layer in content.GetLayers())
            DrawLayer(canvas, layer, resMgt, opts);
    }

    private static void DrawLayer(NativePdfCanvas canvas, CTLayer layer,
        ResourceManage resMgt, ConverterOptions opts)
    {
        if (layer is null) return;
        double layerAlpha = 1.0;
        bool visible = true;
        if (layer.DrawParam is not null)
        {
            var dp = resMgt.GetDrawParamResolved(layer.DrawParam);
            if (dp is not null)
            {
                visible = dp.Visible;
                if (dp.RawAlpha is not null) layerAlpha *= dp.RawAlpha.Value / 255.0;
            }
        }
        if (!visible) return;
        foreach (var obj in layer.GetGraphicObjects())
        {
            if (obj is null) continue;
            DrawGraphicUnit(canvas, obj, resMgt, opts, layerAlpha);
        }
    }

    private static void DrawGraphicUnit(NativePdfCanvas canvas, CTGraphicUnit obj,
        ResourceManage resMgt, ConverterOptions opts, double layerAlpha, int depth = 0, bool ignoreOwnAlpha = false)
    {
        double alpha = layerAlpha;
        bool visible = obj.Visible;
        CT_DrawParam? dp = null;
        if (obj.DrawParam is not null)
        {
            dp = resMgt.GetDrawParamResolved(obj.DrawParam);
            if (dp is not null)
            {
                if (!dp.Visible) visible = false;
                if (!ignoreOwnAlpha && dp.RawAlpha is not null) alpha *= dp.RawAlpha.Value / 255.0;
            }
        }
        if (!ignoreOwnAlpha && obj.Alpha is not null) alpha *= obj.Alpha.Value / 255.0;
        if (!visible || alpha <= 0) return;

        canvas.Save();
        try
        {
            // P1-P7：混合模式（DrawParam/@Composite → ExtGState /BM）与 alpha 合并写入同一 gs。
            // 图元透明度：ExtGState ca/CA（P0，对齐 Java ofdrw 2.5.x SetAlpha 语义）
            string? blend = null;
            if (dp?.Composite is { } compositeValue && OfdBlendMode.TryMapToPdf(compositeValue, out var mapped))
                blend = mapped;
            if (alpha < 0.999 || blend is not null)
                canvas.SetGraphicsState(alpha, blend);
            // 裁剪区域：页坐标 mm 的 Clip 各 Area 路径（P1，多 Area 同路径拼接即并集），
            // 必须在 Boundary 平移 / CTM 之前施加（与 Skia 路径 ApplyClips 时序一致）
            ApplyClips(canvas, obj);

            // OFD 对象空间（mm）：Boundary 平移 → CTM；mm→pt 由 canvas.ToPdf 统一处理
            var b = obj.Boundary;
            if (b is not null) canvas.Translate(b.TopLeftX, b.TopLeftY);
            if (obj.CTM is { Count: >= 6 } ctm)
                canvas.Concat(ctm[0], ctm[1], ctm[2], ctm[3], ctm[4], ctm[5]);

            switch (obj)
            {
                case CTText text:
                    DrawText(canvas, text, resMgt, opts, alpha, dp);
                    break;
                case CTPath path:
                    OwnPdfPathRenderer.Draw(canvas, path, resMgt, opts, alpha, dp);
                    break;
                case CTImage image:
                    OwnPdfImageRenderer.Draw(canvas, image, resMgt, alpha, obj.CTM is { Count: >= 6 });
                    break;
                case CT_Composite composite:
                    // P0-P1: 原生 PDF 链路此前无此分支，含复合对象的页面整棵子树静默丢失。
                    // 解引用 ResourceID → CT_VectorG，递归绘制其 Content（父 alpha 继续级联）。
                    DrawCompositeContent(canvas, composite, resMgt, opts, depth, alpha);
                    break;
            }
        }
        finally { canvas.Restore(); }
    }

    /// <summary>
    /// P0-P1：解引用复合对象并递归绘制其内容（对齐 Skia 链路 RenderCompositeContent）。
    /// 调用方已施加复合对象自身的 Boundary/CTM/Clip；此处只处理内部页块与图元。
    /// </summary>
    private static void DrawCompositeContent(NativePdfCanvas canvas, CT_Composite composite,
        ResourceManage resMgt, ConverterOptions opts, int depth, double parentAlpha)
    {
        if (depth > 32) return; // 防御自引用与超深嵌套
        var refId = composite.ResourceID;
        if (refId is null) return;
        var vectorG = resMgt.GetCompositeGraphicUnit(refId);
        if (vectorG is null) return;
        DrawBlockChildren(canvas, vectorG.GetContent(), resMgt, opts, depth + 1, parentAlpha);
    }

    /// <summary>递归遍历页块内图元（Text/Image/Path/Composite 与嵌套 PageBlock）。</summary>
    private static void DrawBlockChildren(NativePdfCanvas canvas, OFDElement block,
        ResourceManage resMgt, ConverterOptions opts, int depth, double parentAlpha,
        bool ignoreOwnAlpha = false)
    {
        if (depth > 32) return;
        foreach (var e in block.Element.Elements())
        {
            CTGraphicUnit? unit = e.Name.LocalName switch
            {
                "TextObject" => new CTText(e),
                "ImageObject" => new CTImage(e),
                "PathObject" => new CTPath(e),
                "CompositeObject" => new CT_Composite(e),
                _ => null,
            };
            if (unit is not null)
            {
                // 图元自身 Visible / DrawParam α / Alpha 统一由 DrawGraphicUnit 计算一次。
                // 修复前此处先乘一遍 Alpha（及其 DrawParam.RawAlpha）再传 alpha 给
                // DrawGraphicUnit，后者又乘一遍 → 复合对象/注释外观内部图元 α 被平方。
                DrawGraphicUnit(canvas, unit, resMgt, opts, parentAlpha, depth, ignoreOwnAlpha);
            }
            else
            {
                switch (e.Name.LocalName)
                {
                    case "PageBlock":
                    case "Content":
                    case "Layer":
                        DrawBlockChildren(canvas, new CT_PageBlock(e), resMgt, opts, depth + 1, parentAlpha, ignoreOwnAlpha);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// 绘制页面注释外观（电子印章 / 水印等）：每个 <see cref="Annot.Appearance"/>（CT_PageBlock）
    /// 按 Appearance.Boundary 平移到页面位置后递归绘制其中的图元。
    /// <para>
    /// 水印组透明度：外观内所有带 Alpha 的图元共享同一 Alpha（且无 DrawParam α）时，
    /// 先用子画布把整组图元以不透明方式写入 Form XObject（带 /Group /S /Transparency 透明组），
    /// 再以 ExtGState /ca=alpha 一次性合成——对齐光栅路径的临时层合成与参考 PDF 的
    /// 「Form XObject + /ca」语义，避免逐图元 source-over 导致重叠处 α 叠乘偏深。
    /// </para>
    /// </summary>
    private static void DrawAnnots(NativePdfCanvas canvas, IReadOnlyList<AnnotionEntity> annots,
        ResourceManage resMgt, ConverterOptions opts)
    {
        foreach (var entity in annots)
        {
            if (entity.Annots is null) continue;
            foreach (var annot in entity.Annots)
            {
                var appearance = annot.Appearance;
                if (appearance is null) continue;

                var b = appearance.Boundary;
                if (TryGetUniformAnnotAlpha(appearance, out byte groupAlpha))
                {
                    var sub = canvas.CreateSubCanvas();
                    if (b is not null) sub.Translate(b.TopLeftX, b.TopLeftY);
                    DrawBlockChildren(sub, appearance, resMgt, opts, 0, 1.0, ignoreOwnAlpha: true);
                    var contentBytes = sub.Content.ToBytes();
                    if (contentBytes.Length == 0) continue;
                    string formName = canvas.RegisterFormXObject(contentBytes, canvas.Page.WidthPt, canvas.Page.HeightPt);
                    canvas.Save();
                    try
                    {
                        canvas.SetGraphicsState(groupAlpha / 255.0, null);
                        canvas.Content.DrawXObject(formName);
                    }
                    finally { canvas.Restore(); }
                }
                else
                {
                    canvas.Save();
                    try
                    {
                        if (b is not null) canvas.Translate(b.TopLeftX, b.TopLeftY);
                        DrawBlockChildren(canvas, appearance, resMgt, opts, 0, 1.0);
                    }
                    finally { canvas.Restore(); }
                }
            }
        }
    }

    /// <summary>检测注释外观是否所有带 Alpha 的图元共享同一非空 Alpha（且无 DrawParam α）。</summary>
    private static bool TryGetUniformAnnotAlpha(OFDElement appearance, out byte alpha)
    {
        alpha = 255;
        bool found = false;
        foreach (var e in appearance.Element.Descendants())
        {
            switch (e.Name.LocalName)
            {
                case "TextObject":
                case "ImageObject":
                case "PathObject":
                case "CompositeObject":
                    // DrawParam α 与组透明度语义可能不同，保守回退逐图元混合
                    if (e.Attribute("DrawParam") is not null) return false;
                    var a = e.Attribute("Alpha");
                    if (a is null) continue;
                    if (!byte.TryParse(a.Value, out var v) || v == 255) return false;
                    if (found && v != alpha) return false;
                    alpha = v; found = true;
                    break;
            }
        }
        return found;
    }

    /// <summary>
    /// 原生路径裁剪：同一 Clip 内各 Area 作为子路径拼进同一路径，一次 W* n（偶奇规则）
    /// 求并集——对齐 Java ofdrw ClipApplier.UNION_FILL_RULE = EVEN_ODD；多个 Clip 依次
    /// 施加即为交集。Area 自带 CTM 时在其局部 q/Q 中施加。
    /// <para>
    /// 坐标变换与 <see cref="OfdPageRenderer"/> 的 ApplyClips 一致：存在规范子节点
    /// ClipObject/Path 时路径位于对象空间，需 <c>Translate(Boundary.TopLeft) · [obj.CTM
    /// if TransFlag] · AreaCTM · [归一化/1×1 盒按 Boundary 放大]</c>；否则历史写法
    /// （Area 直属 Boundary）坐标已是页绝对 mm，仅乘 AreaCTM。
    /// 修复前恒按页绝对 mm 施加，像 Apple 报告第 7/37/59 页这种对象空间裁剪会把裁剪窗口
    /// 落到页首，PDF 导出同样只保留图片左半边（与光栅裁剪错误一致）。
    /// </para>
    /// </summary>
    private static void ApplyClips(NativePdfCanvas canvas, CTGraphicUnit obj)
    {
        var clips = obj.GetClips();
        if (clips is null) return;
        var boundary = obj.Boundary;
        bool useObjCtm = clips.TransFlag && obj.CTM is { Count: >= 6 };
        foreach (var clip in clips.Clips)
        {
            int emitted = 0;
            foreach (var area in clip.Areas)
            {
                if (string.IsNullOrWhiteSpace(area.AbbreviatedData)) continue;
                var clipObj = area.ClipObject;
                var areaCtm = area.CTM ?? (clipObj as CTPath)?.CTM;
                if (clipObj is not null)
                {
                    canvas.Save();
                    try
                    {
                        if (boundary is not null)
                            canvas.Translate(boundary.TopLeftX, boundary.TopLeftY);
                        if (useObjCtm)
                            canvas.Concat(obj.CTM![0], obj.CTM[1], obj.CTM[2], obj.CTM[3], obj.CTM[4], obj.CTM[5]);
                        if (areaCtm is { Count: >= 6 })
                        {
                            bool normalized = boundary is not null &&
                                boundary.Width > 0 && boundary.Height > 0 &&
                                Math.Abs(Math.Abs(areaCtm[0]) * boundary.Width - 1) < 0.05 &&
                                Math.Abs(Math.Abs(areaCtm[3]) * boundary.Height - 1) < 0.05;
                            canvas.Concat(areaCtm[0], areaCtm[1], areaCtm[2], areaCtm[3], areaCtm[4], areaCtm[5]);
                            if (normalized) canvas.Scale(boundary!.Width, boundary.Height);
                        }
                        else if (!useObjCtm && clipObj is CTPath cp && cp.Boundary is { } cb &&
                                 Math.Abs(cb.Width - 1) < 1e-3 && Math.Abs(cb.Height - 1) < 1e-3 &&
                                 boundary is not null && boundary.Width > 0 && boundary.Height > 0)
                        {
                            canvas.Scale(boundary.Width, boundary.Height);
                        }
                        OwnPdfPathRenderer.EmitPath(canvas, area.AbbreviatedData);
                        emitted++;
                    }
                    finally { canvas.Restore(); }
                }
                else if (areaCtm is { Count: >= 6 })
                {
                    // 历史写法 + AreaCTM：坐标已是页绝对 mm，只乘 CTM
                    canvas.Save();
                    try
                    {
                        canvas.Concat(areaCtm[0], areaCtm[1], areaCtm[2], areaCtm[3], areaCtm[4], areaCtm[5]);
                        OwnPdfPathRenderer.EmitPath(canvas, area.AbbreviatedData);
                        emitted++;
                    }
                    finally { canvas.Restore(); }
                }
                else
                {
                    OwnPdfPathRenderer.EmitPath(canvas, area.AbbreviatedData);
                    emitted++;
                }
            }
            if (emitted == 0) continue;
            // 单 Area 用 W；多 Area 用 W*（偶奇）合并为并集，与 Java 一致
            if (emitted == 1) canvas.Content.Clip();
            else canvas.Content.ClipEvenOdd();
        }
    }

    // ── 文字 ───────────────────────────────────────────────────────────

    private static void DrawText(NativePdfCanvas canvas, CTText text, ResourceManage resMgt,
        ConverterOptions opts, double effAlpha, CT_DrawParam? dp)
    {
        var ctFont = text.Font is not null ? resMgt.GetFont(text.Font.Value) : null;
        // 文本级 Bold / Weight（700 粗体、600 半粗；OFD 表 45）/ 字体资源 Bold。
        // 很多 OFD 只在 TextObject 上写 Weight="700" 或 Bold（hello.ofd 即 Weight=700），
        // 此前忽略 Weight 导致粗体渲染成常规字重（参考 PDF 以 2 Tr 伪粗体输出）。
        bool weightBold = (text.Weight ?? 0) >= 600;
        bool fontBold = ctFont?.Bold ?? false;
        bool bold = text.Bold || weightBold || fontBold;
        bool italic = text.Italic || (ctFont?.Italic ?? false);
        // 字体资源本身已是粗体面（Arial Bold / HelveticaNeue-Bold 等）时不再叠加合成加粗。
        bool fakeBold = (text.Bold || weightBold) && !fontBold;

        var fontRes = ResolveFont(canvas.Fonts, ctFont, resMgt, bold, italic);
        if (fontRes is null) return;

        var fillColor = OwnPdfColorUtil.ToRgb((CT_Color?)(text.TextColor ?? dp?.FillColor), resMgt);
        double emMm = text.Size * opts.TextSizeScale;
        double hscale = text.HScale > 0 ? text.HScale : 1.0;
        // 字号必须乘画布当前矩阵的线性缩放（图元 CTM/复合对象 CTM）：
        // 字形位置经 ToPdf 全矩阵变换（含 CTM 缩放），字号不同步缩放会导致
        // 位置正确而字形微小（实测地理常识 OFD：Size=0.353mm、CTM 缩放 6 → 应为 6pt，
        // 不乘则渲染成 1pt 微缩文字）。对齐 Java TextRendererImpl 的
        // fontSizePt = mmToPt(Size) × elementScale × containerScale 规则。
        double emPt = emMm * canvas.PPM * canvas.GetScale();
        int readDir = text.ReadDirection;
        bool vertical = readDir == 90 || readDir == 270;

        // 原生 text-as-path：文字展开为字形轮廓矢量路径（不嵌入字体、不可提取文字），
        // 与 Skia 后端 SvgTextAsPath/PdfTextAsPath 语义一致。逐字形走 WYSIWYG 定位。
        if (opts.PdfTextAsPath)
        {
            var outlineStrokeColor = OwnPdfColorUtil.ToRgb(text.StrokeColor, resMgt, fillColor);
            double outlineWidthPt = (text.LineWidth ?? dp?.RawLineWidth ?? 0.35) * canvas.PPM * canvas.GetScale();
            bool pathCustom = text.Stroke || !text.Fill;
            bool pathFill = text.Fill;
            double pathStrokePt = pathCustom
                ? (text.Stroke ? outlineWidthPt : 0)
                : (fakeBold ? emPt * FakeBoldStrokeEm : 0);
            if (!pathCustom && fakeBold) outlineStrokeColor = fillColor;
            DrawTextOutline(canvas, text, fontRes, fillColor, opts, vertical, readDir, emMm, emPt, hscale,
                outlineStrokeColor, pathStrokePt, pathFill);
            return;
        }

        // CGTransform 显式字形映射：原文 Unicode 不可靠（pdf2ofd 子集字体常见：TextCode 仍是
        // 乱码/占位文字，真实字形由 CGTransform/Glyphs 指定）时，内嵌字体直接按 GID 取字，
        // 与光栅/SVG 的 GlyphTransformMap 语义一致；只有内嵌字体才可用 GID（系统回退字体无关）。
        var codes = text.GetTextCodes();
        GlyphTransformMap? glyphMap = null;
        bool embeddedFont = fontRes.Key.StartsWith("embed:", StringComparison.Ordinal);
        if (embeddedFont)
        {
            var lens = new int[codes.Count];
            for (int k = 0; k < lens.Length; k++)
                lens[k] = (codes[k].Text ?? "").Replace("\r", "").Replace("\n", "").Length;
            glyphMap = GlyphTransformMap.TryCreate(text, lens, fontRes.Reader.NumGlyphs);
        }
        int globalOffset = 0;

        // 轮廓字（CT_Text.Stroke / Fill，GB/T 33190 §11.4.1）：
        // 描边色取 StrokeColor，未设时回退填充色；线宽取 LineWidth → DrawParam 链 → 0.35mm，
        // 与光栅 OfdPageRenderer.DrawText 口径一致（含画布缩放）。
        bool explicitStroke = text.Stroke;
        bool explicitFill = text.Fill;
        var strokeColor = OwnPdfColorUtil.ToRgb(text.StrokeColor, resMgt, fillColor);
        double lineWidthMm = text.LineWidth ?? dp?.RawLineWidth ?? 0.35;
        double outlineStrokePt = lineWidthMm * canvas.PPM * canvas.GetScale();

        // 颜色与文本渲染模式 Tr：0=仅填充、1=仅描边、2=填充+描边。
        // 显式 Stroke/Fill 优先；仅当未声明轮廓字时才叠加合成粗体（避免把 Fill=false 改回填充）。
        bool outlineCustom = explicitStroke || !explicitFill;
        bool doFill = explicitFill;
        bool doStroke = explicitStroke;
        double strokePt = 0;
        if (outlineCustom)
        {
            if (doStroke) strokePt = outlineStrokePt;
        }
        else if (fakeBold)
        {
            // 合成粗体：填充 + 与填充同色的细描边（对齐参考 PDF 的 2 Tr，线宽 0.0182em）。
            doStroke = true;
            strokeColor = fillColor;
            strokePt = emPt * FakeBoldStrokeEm;
        }
        int trMode = doFill && doStroke ? 2 : doStroke ? 1 : 0;

        var c = canvas.Content;
        c.Save();
        if (doFill) c.SetFillColor(fillColor.r, fillColor.g, fillColor.b);
        if (doStroke)
        {
            c.SetStrokeColor(strokeColor.r, strokeColor.g, strokeColor.b);
            c.SetLineWidth(strokePt);
            c.SetLineCap(1);   // Round，与光栅 SKStrokeCap.Round 对齐
            c.SetLineJoin(1);  // Round，与光栅 SKStrokeJoin.Round 对齐
        }
        if (trMode != 0) c.SetTextRenderingMode(trMode);
        c.BeginText().SetFont(fontRes.ResourceName, emPt);
        try
        {
            foreach (var tc in codes)
            {
                var content = (tc.Text ?? "").Replace("\r", "").Replace("\n", "");
                int codeBase = globalOffset;
                globalOffset += content.Length;
                if (content.Length == 0) continue;
                var explicitGids = BuildExplicitArray(glyphMap, codeBase, content.Length, fontRes.Reader);
                bool HasExplicit(int idx) => explicitGids is not null && explicitGids[idx] != 0
                                              && explicitGids[idx] < fontRes.Reader.NumGlyphs;

                double x = tc.X, y = tc.Y;
                var dx = DeltaTool.GetDelta(tc.DeltaX, content.Length);
                var dy = DeltaTool.GetDelta(tc.DeltaY, content.Length);
                int n = content.Length;
                double? width = tc.Width;
                bool justified = width.HasValue && width.Value > 0 && n > 1;

                if (vertical)
                {
                    int vSign = readDir == 270 ? -1 : 1;
                    double step = justified ? width!.Value / (n - 1) : emMm;
                    for (int i = 0; i < n; i++)
                    {
                        double ox = i < dx.Count ? dx[i] : (dx.Count > 0 ? dx[^1] : 0);
                        double oy = i < dy.Count ? dy[i] : (dy.Count > 0 ? dy[^1] : 0);
                        double gx = x + ox + emMm / 2;
                        double gy = y + vSign * i * step + oy + emMm / 2;
                        int egid = HasExplicit(i) ? explicitGids![i] : 0;
                        DrawGlyph(canvas, fontRes, content[i], gx, gy, emPt, bold, italic,
                            text.CharDirection, centered: true, hscale: hscale, explicitGid: egid);
                    }
                }
                else
                {
                    bool rtl = readDir == 180;
                    double step = justified ? width!.Value / (n - 1) : 0;
                    bool yStack = !justified && dx.Count == 0 && dy.Count > 0;
                    double curX = x, curY = y;
                    var batch = new List<(double px, double py, PdfFontResource res, string fontName, int gid, int cid)>();
                    for (int i = 0; i < n; i++)
                    {
                        double gx = curX, gy = curY;
                        if (justified)
                        {
                            gx = x + (rtl ? -step * i : step * i);
                            gy = y;
                            for (int k = 0; k < i && dy.Count > 0; k++)
                                gy += k < dy.Count ? dy[k] : dy[^1];
                        }
                        int egid = HasExplicit(i) ? explicitGids![i] : 0;
                        bool resolved;
                        PdfFontResource gRes;
                        string gFont;
                        int gGid;
                        if (egid > 0)
                        {
                            gRes = fontRes; gFont = fontRes.ResourceName; gGid = egid;
                            canvas.Fonts.UseGlyph(fontRes, egid, content[i]);
                            resolved = true;
                        }
                        else
                        {
                            resolved = TryResolveGlyph(canvas, fontRes, content[i],
                                out gRes, out gFont, out gGid);
                        }
                        double? resolvedAdvMm = null;
                        if (resolved)
                        {
                            var (px, py) = canvas.ToPdf(gx, gy);
                            batch.Add((px, py, gRes, gFont, gGid, gRes.Reader.GetPdfCid(gGid)));
                            resolvedAdvMm = gRes.Reader.GetAdvanceWidth1000(gGid) / 1000.0 * emMm;
                        }
                        if (!justified)
                        {
                            if (!yStack)
                            {
                                // DeltaX 缺省：按字形实际推进宽（×HScale），与光栅/SVG 的
                                // SKFont.GetGlyphWidths 一致；旧实现固定 0.5em，CJK 多字符
                                // TextCode 在 PDF 中会挤成半宽重叠。
                                double adv = i < dx.Count ? dx[i]
                                    : dx.Count > 0 ? dx[^1]
                                    : (resolvedAdvMm ?? emMm * 0.5) * hscale;
                                curX += rtl ? -adv : adv;
                            }
                            if (dy.Count > 0) curY += i < dy.Count ? dy[i] : dy[^1];
                        }
                    }
                    // 同字体、同基线的连续字形合并为一条 TJ：内容流缩小 ~10 倍，
                    // 且提取器（pdfminer/pdfplumber/pdftotext）按文本行重组而非逐字符框，
                    // 提取速度从分钟级降到亚秒级。
                    DrawRunBatch(canvas, batch, emPt, hscale);
                }
            }
        }
        finally { c.EndText(); c.Restore(); }
    }

    /// <summary>
    /// text-as-path：逐字形读取 TrueType glyf 轮廓，转成 PDF 矢量路径填充。
    /// 不嵌入字体、不生成 ToUnicode → 文字不可提取，但视觉与光栅渲染完全一致且文件更小。
    /// </summary>
    private static void DrawTextOutline(NativePdfCanvas canvas, CTText text,
        PdfFontResource fontRes, (double r, double g, double b) fillColor,
        ConverterOptions opts, bool vertical, int readDir, double emMm, double emPt, double hscale,
        (double r, double g, double b) strokeColor, double strokePt, bool doFill = true)
    {
        var content = canvas.Content;
        var reader = fontRes.Reader;
        double unit = emPt / reader.UnitsPerEm; // 字体单位 → PDF pt
        // 画布当前矩阵的归一化线性部分（含 CTM 旋转/缩放）：字形轮廓/文本矩阵须与之合成，
        // 否则旋转文本（如 45° 斜向水印）在 text-as-path 模式下同样直立错位。
        var (tmA, tmB, tmC, tmD) = canvas.GetPdfTextMatrix();
        // CGTransform 显式字形映射（与文本模式/光栅同源）：内嵌字体按 GID 取字，
        // 否则 pdf2ofd 类文档（TextCode 文字不可靠）在路径模式下会丢字。
        GlyphTransformMap? glyphMap = null;
        if (fontRes.Key.StartsWith("embed:", StringComparison.Ordinal))
        {
            var allCodes = text.GetTextCodes();
            var lens = new int[allCodes.Count];
            for (int k = 0; k < lens.Length; k++)
                lens[k] = (allCodes[k].Text ?? "").Replace("\r", "").Replace("\n", "").Length;
            glyphMap = GlyphTransformMap.TryCreate(text, lens, reader.NumGlyphs);
        }
        int globalOffset = 0;
        content.Save();
        if (doFill) content.SetFillColor(fillColor.r, fillColor.g, fillColor.b);
        if (strokePt > 0)
        {
            content.SetStrokeColor(strokeColor.r, strokeColor.g, strokeColor.b);
            content.SetLineWidth(strokePt);
        }
        try
        {
            foreach (var tc in text.GetTextCodes())
            {
                var s = (tc.Text ?? "").Replace("\r", "").Replace("\n", "");
                int codeBase = globalOffset;
                globalOffset += s.Length;
                if (s.Length == 0) continue;
                var explicitGids = BuildExplicitArray(glyphMap, codeBase, s.Length, reader);
                var dx = DeltaTool.GetDelta(tc.DeltaX, s.Length);
                var dy = DeltaTool.GetDelta(tc.DeltaY, s.Length);
                int n = s.Length;
                double? width = tc.Width;
                bool justified = width.HasValue && width.Value > 0 && n > 1;
                double curX = tc.X, curY = tc.Y;
                for (int i = 0; i < n; i++)
                {
                    double gx = curX, gy = curY;
                    if (vertical)
                    {
                        int vSign = readDir == 270 ? -1 : 1;
                        double step = justified ? width!.Value / (n - 1) : emMm;
                        gx = tc.X + (i < dx.Count ? dx[i] : (dx.Count > 0 ? dx[^1] : 0)) + emMm / 2;
                        gy = tc.Y + vSign * i * step + (i < dy.Count ? dy[i] : (dy.Count > 0 ? dy[^1] : 0)) + emMm / 2;
                        // 竖排轮廓：字形需绕字身框中心放置（与文本模式 centered 锚点同一几何），
                        // 再施加 CharDirection 旋转；直接按 cell 中心当基线会让竖排 PDF 抬高。
                        PdfFontResource vRes;
                        int vGid;
                        if (explicitGids is not null && explicitGids[i] != 0 && explicitGids[i] < reader.NumGlyphs)
                        {
                            vRes = fontRes; vGid = explicitGids[i];
                            canvas.Fonts.UseGlyph(fontRes, vGid, s[i]);
                        }
                        else if (!TryResolveGlyph(canvas, fontRes, s[i], out vRes, out _, out vGid)) continue;
                        var (vx, vy) = canvas.ToPdf(gx, gy);
                        double w1 = vRes.Reader.GetAdvanceWidth1000(vGid) / 1000.0;
                        // 与光栅 DrawVerticalGlyph 同一几何：基线在字身框中心下方 (Ascent+Descent)/2
                        double vEm = -(vRes.Reader.Ascender + vRes.Reader.Descender)
                                     / (2.0 * (vRes.Reader.UnitsPerEm > 0 ? vRes.Reader.UnitsPerEm : 1000));
                        double vrad = (text.CharDirection != 0 ? -text.CharDirection : 0) * Math.PI / 180.0;
                        double gA = Math.Cos(vrad) * hscale, gB = Math.Sin(vrad) * hscale;
                        double gC = -Math.Sin(vrad), gD = Math.Cos(vrad);
                        double va = tmA * gA + tmC * gB, vb = tmB * gA + tmD * gB;
                        double vc = tmA * gC + tmC * gD, vd = tmB * gC + tmD * gD;
                        double vpx = vx + (va * (-w1 * 0.5) + vc * vEm) * emPt;
                        double vpy = vy + (vb * (-w1 * 0.5) + vd * vEm) * emPt;
                        var vContours = ResolveGlyphContours(vRes.Reader, vGid);
                        if (vContours.Count > 0)
                            EmitPathContours(content, vContours, vRes.Reader.IsCff, vpx, vpy, unit,
                                va, vb, vc, vd, strokePt, doFill);
                        continue;
                    }
                    else if (justified)
                    {
                        double step = width!.Value / (n - 1);
                        gx = tc.X + (readDir == 180 ? -step * i : step * i);
                        gy = tc.Y;
                        for (int k = 0; k < i && dy.Count > 0; k++)
                            gy += k < dy.Count ? dy[k] : dy[^1];
                    }
                    else
                    {
                        if (dy.Count > 0) curY += i < dy.Count ? dy[i] : dy[^1];
                        if (i < dx.Count || dx.Count > 0)
                        {
                            double adv = i < dx.Count ? dx[i] : dx[^1];
                            curX += readDir == 180 ? -adv : adv;
                        }
                        else
                        {
                            // DeltaX 缺省：字形实际推进宽 ×HScale（与光栅逐字推进一致）
                            double adv = reader.TryGetGlyph(s[i], out int agid)
                                ? reader.GetAdvanceWidth1000(agid) / 1000.0 * emMm * hscale
                                : emMm * 0.5;
                            curX += readDir == 180 ? -adv : adv;
                        }
                    }
                    int gid;
                    if (explicitGids is not null && explicitGids[i] != 0 && explicitGids[i] < reader.NumGlyphs)
                    {
                        gid = explicitGids[i];
                        canvas.Fonts.UseGlyph(fontRes, gid, s[i]);
                    }
                    else if (!reader.TryGetGlyph(s[i], out gid)) continue;
                    var contours = ResolveGlyphContours(fontRes.Reader, gid);
                    if (contours.Count == 0) continue;
                    var (px, py) = canvas.ToPdf(gx, gy);
                    EmitPathContours(content, contours, reader.IsCff, px, py, unit,
                        tmA * hscale, tmB * hscale, tmC, tmD,
                        strokePt, doFill);
                }
            }
        }
        finally { content.Restore(); }
    }

    /// <summary>
    /// 从 CGTransform 映射构造「每个字符一个 GID」数组（0 表示该位置无显式 GID，走 cmap）；
    /// 整段无任何有效映射时返回 null。
    /// </summary>
    private static ushort[]? BuildExplicitArray(GlyphTransformMap? map, int codeBase, int len, TrueTypeReader reader)
    {
        if (map is null || len <= 0) return null;
        var arr = new ushort[len];
        bool mapped = false;
        int i = 0;
        while (i < len)
        {
            if (map.TryGet(codeBase + i, out var gids, out int cc)
                && gids.Length == cc && cc > 0 && i + cc <= len)
            {
                for (int k = 0; k < cc; k++) arr[i + k] = gids[k];
                i += cc;
                mapped = true;
            }
            else i++;
        }
        return mapped ? arr : null;
    }

    /// <summary>取字形轮廓：TrueType 用 glyf（二次），OTTO/CFF 用 Type2（三次），统一返回点列。</summary>
    private static List<List<TrueTypeReader.OutlinePoint>> ResolveGlyphContours(TrueTypeReader reader, int gid)
        => reader.IsCff ? reader.GetCffGlyphContours(gid) : reader.GetGlyphContours(gid);

    /// <summary>
    /// 把字形轮廓写成 PDF 路径填充：以线性矩阵 [a b c d] + 平移 (px,py) 放置字形
    /// （HScale 用 a=hscale、竖排旋转用 [cos·hscale, sin·hscale; -sin, cos]）。
    /// <paramref name="strokePt"/> &gt; 0 时按 <paramref name="doFill"/> 决定填+描或仅描（线宽折算到当前 CTM）。
    /// </summary>
    private static void EmitPathContours(PdfContentStream content,
        List<List<TrueTypeReader.OutlinePoint>> contours, bool cff,
        double px, double py, double unit,
        double a, double b, double c, double d,
        double strokePt = 0, bool doFill = true)
    {
        content.Save();
        content.Concat(a, b, c, d, px, py);
        if (strokePt > 0)
        {
            // 线宽在用户空间指定、随 CTM 缩放：目标设备宽度 ÷ 当前 CTM 的等效缩放（unit·|[a b]|）
            double scale = Math.Max(1e-9, Math.Sqrt(a * a + b * b) * unit);
            content.SetLineWidth(strokePt / scale);
            content.SetLineCap(1);
            content.SetLineJoin(1);
        }
        if (cff) EmitCffContours(content, contours, unit);
        else EmitTrueTypeContours(content, contours, unit);
        if (doFill && strokePt > 0) content.FillAndStroke();
        else if (strokePt > 0) content.Stroke();
        else if (doFill) content.Fill();
        content.Restore();
    }

    /// <summary>
    /// 把 TrueType 轮廓写成 PDF 路径。TrueType 二次贝塞尔离线点 → PDF Q；
    /// 起止点不一致时补隐式在线点（TrueType contour 的最后一个点为隐含终点）。
    /// </summary>
    private static void EmitTrueTypeContours(PdfContentStream content,
        List<List<TrueTypeReader.OutlinePoint>> contours, double unit)
    {
        foreach (var contour in contours)
        {
            if (contour.Count == 0) continue;
            // 找到第一个 onCurve 点作为起点
            int start = contour.FindIndex(p => p.OnCurve);
            if (start < 0)
            {
                // 全部离线点：取首尾中点作为隐式起点
                var a = contour[0];
                var b = contour[^1];
                start = 0;
                var synthetic = new TrueTypeReader.OutlinePoint((a.X + b.X) / 2, (a.Y + b.Y) / 2, true);
                content.MoveTo(synthetic.X * unit, synthetic.Y * unit);
                var curPoint = synthetic;
                for (int k = 0; k < contour.Count; k++)
                {
                    var ctrl = contour[k];
                    var after = contour[(k + 1) % contour.Count];
                    var end = after.OnCurve
                        ? after
                        : new TrueTypeReader.OutlinePoint((ctrl.X + after.X) / 2, (ctrl.Y + after.Y) / 2, true);
                    content.CurveTo(
                        curPoint.X * unit + (2.0 / 3) * (ctrl.X - curPoint.X) * unit,
                        curPoint.Y * unit + (2.0 / 3) * (ctrl.Y - curPoint.Y) * unit,
                        end.X * unit + (2.0 / 3) * (ctrl.X - end.X) * unit,
                        end.Y * unit + (2.0 / 3) * (ctrl.Y - end.Y) * unit,
                        end.X * unit, end.Y * unit);
                    curPoint = end;
                }
                content.ClosePath();
                continue;
            }
            var first = contour[start];
            content.MoveTo(first.X * unit, first.Y * unit);
            var last = first;
            for (int k = 1; k <= contour.Count; k++)
            {
                var cur = contour[(start + k) % contour.Count];
                if (cur.OnCurve)
                {
                    content.LineTo(cur.X * unit, cur.Y * unit);
                    last = cur;
                }
                else
                {
                    var next = contour[(start + k + 1) % contour.Count];
                    var end = next.OnCurve
                        ? next
                        : new TrueTypeReader.OutlinePoint((cur.X + next.X) / 2, (cur.Y + next.Y) / 2, true);
                    content.CurveTo(
                        last.X * unit + (2.0 / 3) * (cur.X - last.X) * unit,
                        last.Y * unit + (2.0 / 3) * (cur.Y - last.Y) * unit,
                        end.X * unit + (2.0 / 3) * (next.X - end.X) * unit,
                        end.Y * unit + (2.0 / 3) * (next.Y - end.Y) * unit,
                        end.X * unit, end.Y * unit);
                    last = end;
                    k++; // 跳过已消费的 next
                }
            }
            content.ClosePath();
        }
    }

    /// <summary>
    /// 把 CFF（Type2）轮廓写成 PDF 路径：连续两个 off-curve 点是三次贝塞尔控制点
    /// （PDF c 指令直接对应），单个 off-curve 退化处理为控制点重合的曲线。
    /// </summary>
    private static void EmitCffContours(PdfContentStream content,
        List<List<TrueTypeReader.OutlinePoint>> contours, double unit)
    {
        foreach (var contour in contours)
        {
            if (contour.Count == 0) continue;
            bool started = false;
            int i = 0;
            // CffOutliner 每条 contour 以 on-curve 起点（move）开头；容错跳过前导 off 点
            while (i < contour.Count)
            {
                var p = contour[i];
                if (p.OnCurve)
                {
                    if (!started) { content.MoveTo(p.X * unit, p.Y * unit); started = true; }
                    else content.LineTo(p.X * unit, p.Y * unit);
                    i++;
                    continue;
                }
                var c1 = p;
                var c2 = c1;
                int k = i + 1;
                if (k < contour.Count && !contour[k].OnCurve) { c2 = contour[k]; k++; }
                var end = k < contour.Count && contour[k].OnCurve ? contour[k] : c2;
                if (!started) { content.MoveTo(c1.X * unit, c1.Y * unit); started = true; }
                content.CurveTo(c1.X * unit, c1.Y * unit, c2.X * unit, c2.Y * unit,
                    end.X * unit, end.Y * unit);
                i = k < contour.Count && contour[k].OnCurve ? k + 1 : k;
            }
            if (started) content.ClosePath();
        }
    }

    /// <summary>
    /// 解析字符 → 字形：主字体缺失时 Latin-1 补充符号（¥/©等）回退 Arial。
    /// 命中即登记 ToUnicode；找不到返回 false（调用方跳过该字符）。
    /// </summary>
    private static bool TryResolveGlyph(NativePdfCanvas canvas, PdfFontResource fontRes, char ch,
        out PdfFontResource res, out string fontName, out int gid)
    {
        res = fontRes;
        fontName = fontRes.ResourceName;
        if (fontRes.Reader.TryGetGlyph(ch, out gid))
        {
            canvas.Fonts.UseGlyph(fontRes, gid, ch);
            return true;
        }
        // Latin-1 补充符号（¥/©等）在主字体缺失时回退 Arial——只影响当前字符。
        if (ch >= 0xA0 && ch <= 0xFF)
        {
            var fallback = OwnPdfFontRegistry.GetArial(canvas.Fonts);
            if (fallback is not null && fallback.Reader.TryGetGlyph(ch, out int agid))
            {
                res = fallback;
                fontName = fallback.ResourceName;
                canvas.Fonts.UseGlyph(fallback, agid, ch);
                gid = agid;
                return true;
            }
        }
        gid = -1;
        return false;
    }

    /// <summary>
    /// 批量绘制横向字形：同字体、同基线、沿文本 x 轴单调前进的连续字形合并为一条 TJ 指令，
    /// 字距偏差（期望步进 − 字体自然步进）用 TJ 数值修正（1/1000 em 口径）。
    /// 换字体/换行/回退（RTL）时拆分新段，各自 SetTextMatrix 定位——渲染结果与逐字形 Tm 一致。
    /// <para>
    /// 文本矩阵的线性部分取画布当前矩阵在 PDF 空间的归一化线性部分（含 CTM 旋转/缩放，
    /// 如 45° 斜向水印）：此前固定 (hscale, 0, 0, 1)，旋转文本的字形会直立错位。
    /// </para>
    /// </summary>
    private static void DrawRunBatch(NativePdfCanvas canvas,
        List<(double px, double py, PdfFontResource res, string fontName, int gid, int cid)> glyphs, double emPt, double hscale)
    {
        if (glyphs.Count == 0) return;
        var content = canvas.Content;
        var (ta, tb, tc, td) = canvas.GetPdfTextMatrix();
        double a = ta * hscale, b = tb * hscale, c = tc, d = td;
        double lx = Math.Sqrt(a * a + b * b);           // 文本 x 轴向量长度（含 HScale）
        double ux = lx > 1e-12 ? a / lx : 1, uy = lx > 1e-12 ? b / lx : 0;
        int start = 0;
        while (start < glyphs.Count)
        {
            string fontName = glyphs[start].fontName;
            int end = start + 1;
            while (end < glyphs.Count && glyphs[end].fontName == fontName)
            {
                // 同一基线上、沿文本 x 轴正向单调前进（无旋转时等价于 py 相等且 px 递增）
                double sdx = glyphs[end].px - glyphs[end - 1].px;
                double sdy = glyphs[end].py - glyphs[end - 1].py;
                double along = sdx * ux + sdy * uy;
                double perp = -sdx * uy + sdy * ux;
                if (Math.Abs(perp) > 0.01 || along <= 0) break;
                end++;
            }

            content.SetFont(fontName, emPt);
            content.SetTextMatrix(a, b, c, d, glyphs[start].px, glyphs[start].py);
            var runs = new List<(int cid, double adjust1000)>(end - start);
            for (int k = start; k < end; k++)
            {
                double adjust = 0;
                if (k + 1 < end)
                {
                    // 期望步进（OFD 布局，沿文本 x 轴）与字体自然步进的差，TJ 数值补偿（正数缩小间距）。
                    // ShowCidsWithAdjustments 内部取负写出：位移 = 自然宽 + adjust。
                    double dx = glyphs[k + 1].px - glyphs[k].px;
                    double dy = glyphs[k + 1].py - glyphs[k].py;
                    double desired = dx * ux + dy * uy;
                    double natural = glyphs[k].res.Reader.GetAdvanceWidth1000(glyphs[k].gid) / 1000.0 * emPt * lx;
                    adjust = (desired - natural) * 1000.0 / (emPt * lx);
                }
                runs.Add((glyphs[k].cid, adjust));
            }
            content.ShowCidsWithAdjustments(runs);
            start = end;
        }
    }

    /// <summary>绘制单个字形（竖排/旋转/居中锚点等特殊场景）：按 CID 写出。</summary>
    private static void DrawGlyph(NativePdfCanvas canvas, PdfFontResource fontRes, char ch,
        double x, double y, double emPt, bool bold, bool italic, int charDir, bool centered, double hscale = 1.0,
        int explicitGid = 0)
    {
        PdfFontResource resolvedRes;
        string fontName;
        int gid;
        if (explicitGid > 0)
        {
            resolvedRes = fontRes; fontName = fontRes.ResourceName; gid = explicitGid;
            canvas.Fonts.UseGlyph(fontRes, explicitGid, ch);
        }
        else if (!TryResolveGlyph(canvas, fontRes, ch, out resolvedRes, out fontName, out gid)) return;

        var (px, py) = canvas.ToPdf(x, y);
        // Tf 已设置字号 emPt，Tm 只承担旋转/平移（缩放保持 1），否则字号被乘两次。
        // 字形自身旋转（CharDirection）与画布当前矩阵的线性部分（CTM 旋转/缩放）合成，
        // 旋转后的文本（如 45° 水印）不再直立。
        var (tmA, tmB, tmC, tmD) = canvas.GetPdfTextMatrix();
        double angle = charDir != 0 ? -charDir : 0;
        double rad = angle * Math.PI / 180.0;
        double gA = Math.Cos(rad) * hscale, gB = Math.Sin(rad) * hscale;
        double gC = -Math.Sin(rad), gD = Math.Cos(rad);
        double a = tmA * gA + tmC * gB, b = tmB * gA + tmD * gB;
        double c = tmA * gC + tmC * gD, d = tmB * gC + tmD * gD;
        // centered=true：锚点是字身框中心（竖排 cell 中心），偏移量必须在字形空间求
        // (-advance/2, -(Ascent+Descent)/2) 再乘完整文本矩阵 [a b c d]：
        // 与光栅 DrawVerticalGlyph（Translate(cx,cy) → Rotate(charDir) → 基线 -vCenterOff +
        // Center 对齐 -w/2）逐项一致，HScale/旋转/CharDirection 同步生效。
        double tx = px, ty = py;
        if (centered)
        {
            double w1 = resolvedRes.Reader.GetAdvanceWidth1000(gid) / 1000.0;
            int upem = resolvedRes.Reader.UnitsPerEm > 0 ? resolvedRes.Reader.UnitsPerEm : 1000;
            double vEm = -(resolvedRes.Reader.Ascender + resolvedRes.Reader.Descender) / (2.0 * upem);
            tx = px + (a * (-w1 * 0.5) + c * vEm) * emPt;
            ty = py + (b * (-w1 * 0.5) + d * vEm) * emPt;
        }
        canvas.Content.SetFont(fontName, emPt)
               .SetTextMatrix(a, b, c, d, tx, ty).ShowCids(new[] { resolvedRes.Reader.GetPdfCid(gid) });
    }

    private static PdfFontResource? ResolveFont(PdfFontManager fonts, CT_Font? ctFont,
        ResourceManage resMgt, bool bold, bool italic)
    {
        string? name = ctFont?.FontName;
        string? family = ctFont?.FamilyName;
        string canonical = OwnPdfFontRegistry.CanonicalName(name) ?? OwnPdfFontRegistry.CanonicalName(family) ?? "SimSun";

        // 1) 优先嵌入 OFD 内嵌字体（与光栅渲染同一份字节）：TrueType(glyf+loca) 走子集化 FontFile2，
        //    OTTO/CFF 走 FontFile3(CIDFontType0C) 整字嵌入（CID-keyed 按 charset 映射 CID）。
        //    裸 CFF 数据流（无 sfnt/cmap）与损坏字体会解析失败，静默回退系统字体。
        var embedded = OwnPdfFontRegistry.ResolveBytes(resMgt, ctFont);
        if (embedded is not null)
        {
            string ekey = OwnPdfFontRegistry.EmbeddedKey(canonical, embedded);
            try
            {
                var ereader = OwnPdfFontRegistry.GetReader(ekey, embedded);
                if (ereader.IsSubsettable || ereader.IsCffUsable) return fonts.Register(ekey, ereader);
            }
            catch { /* 落到系统字体路径 */ }
        }

        // 字体资源 key：按「实际解析到的字体文件」去重，而非 OFD 字体资源 ID。
        // intro.ofd 有 10 个 Font ID 但都映射到 simhei.ttf——若按资源 ID 区分会嵌入
        // 10 份相同子集（体积 41MB），按规范家族名区分只嵌 1 份。
        byte[]? bytes = OwnPdfFontRegistry.LoadSystemFont(name) ?? OwnPdfFontRegistry.LoadSystemFont(family);
        bool fallback = bytes is null;
        if (fallback) bytes = OwnPdfFontRegistry.LoadSystemFont("SimSun");
        string key;
        if (bytes is null)
        {
            // 无系统字体环境（精简容器 / 离线最小系统）：用随包内置思源字体（OTTO/CFF）兜底嵌入，
            // 否则 PDF 文字整段丢失（此前直接返回 null）。临时切到内置字体不应污染用户系统字体缓存。
            bool serif = OwnPdfFontRegistry.PreferSerif(name, family);
            bytes = OwnPdfFontRegistry.LoadBuiltinFont(serif);
            if (bytes is null) return null;
            key = serif ? "builtin:serif" : "builtin:sans";
        }
        else
        {
            // 所有无法解析的字体统一 fallback 到同一个 key，避免 intro.ofd 的
            // 12 个内嵌字体名各自生成一份完整 simhei 子集（PDF 体积 40MB 的根因）
            key = fallback ? "sys:__fallback__" : "sys:" + canonical;
        }

        try
        {
            var reader = OwnPdfFontRegistry.GetReader(key, bytes);
            return (reader.IsSubsettable || reader.IsCffUsable) ? fonts.Register(key, reader) : null;
        }
        catch { return null; }
    }
}
