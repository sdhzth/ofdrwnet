using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core;
using NetOfd.Core.CompositeObj;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Reader;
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
    /// <summary>渲染一整页。</summary>
    public static void RenderPage(NativePdfCanvas canvas,
        PageObject page,
        ResourceManage resMgt,
        ConverterOptions opts,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates = null,
        IReadOnlyList<(STBox Boundary, byte[] Picture, string PictureType)>? stamps = null)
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
        ResourceManage resMgt, ConverterOptions opts, double layerAlpha, int depth = 0)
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
                if (dp.RawAlpha is not null) alpha *= dp.RawAlpha.Value / 255.0;
            }
        }
        if (obj.Alpha is not null) alpha *= obj.Alpha.Value / 255.0;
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
        ResourceManage resMgt, ConverterOptions opts, int depth, double parentAlpha)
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
                // 与页面图层走同一套样式解析（DrawParam 继承链 × 自身 Alpha/Visible）
                double alpha = parentAlpha;
                bool visible = unit.Visible;
                CT_DrawParam? dp = null;
                if (unit.DrawParam is not null)
                {
                    dp = resMgt.GetDrawParamResolved(unit.DrawParam);
                    if (dp is not null)
                    {
                        if (!dp.Visible) visible = false;
                        if (dp.RawAlpha is not null) alpha *= dp.RawAlpha.Value / 255.0;
                    }
                }
                if (unit.Alpha is not null) alpha *= unit.Alpha.Value / 255.0;
                if (visible && alpha > 0)
                    DrawGraphicUnit(canvas, unit, resMgt, opts, alpha, depth);
            }
            else
            {
                switch (e.Name.LocalName)
                {
                    case "PageBlock":
                    case "Content":
                    case "Layer":
                        DrawBlockChildren(canvas, new CT_PageBlock(e), resMgt, opts, depth + 1, parentAlpha);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// 原生路径裁剪：同一 Clip 内各 Area 作为子路径拼进同一路径，一次 W* n（偶奇规则）
    /// 求并集——对齐 Java ofdrw ClipApplier.UNION_FILL_RULE = EVEN_ODD；多个 Clip 依次
    /// 施加即为交集。Area 自带 CTM 时在其局部 q/Q 中施加。
    /// <para>坐标为页坐标 mm，经 canvas.ToPdf 换算（此时画布矩阵尚为页级恒等）。</para>
    /// </summary>
    private static void ApplyClips(NativePdfCanvas canvas, CTGraphicUnit obj)
    {
        var clips = obj.GetClips();
        if (clips is null) return;
        foreach (var clip in clips.Clips)
        {
            int emitted = 0;
            foreach (var area in clip.Areas)
            {
                if (string.IsNullOrWhiteSpace(area.AbbreviatedData)) continue;
                var ctm = area.CTM ?? (area.ClipObject as CTPath)?.CTM;
                bool scoped = ctm is { Count: >= 6 };
                if (scoped) canvas.Save();
                try
                {
                    if (scoped) canvas.Concat(ctm![0], ctm[1], ctm[2], ctm[3], ctm[4], ctm[5]);
                    OwnPdfPathRenderer.EmitPath(canvas, area.AbbreviatedData);
                    emitted++;
                }
                finally { if (scoped) canvas.Restore(); }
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
        bool bold = text.Bold || (ctFont?.Bold ?? false);
        bool italic = text.Italic || (ctFont?.Italic ?? false);

        var fontRes = ResolveFont(canvas.Fonts, ctFont, resMgt, bold, italic);
        if (fontRes is null) return;

        var fillColor = OwnPdfColorUtil.ToRgb((CT_Color?)(text.TextColor ?? dp?.FillColor), resMgt);
        double emMm = text.Size * opts.TextSizeScale;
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
            DrawTextOutline(canvas, text, fontRes, fillColor, opts, vertical, readDir, emMm, emPt);
            return;
        }

        // 颜色
        var c = canvas.Content;
        c.Save();
        c.SetFillColor(fillColor.r, fillColor.g, fillColor.b);
        c.BeginText().SetFont(fontRes.ResourceName, emPt);
        try
        {
            foreach (var tc in text.GetTextCodes())
            {
                var content = (tc.Text ?? "").Replace("\r", "").Replace("\n", "");
                if (content.Length == 0) continue;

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
                        DrawGlyph(canvas, fontRes, content[i], gx, gy, emPt, bold, italic,
                            text.CharDirection, centered: true);
                    }
                }
                else
                {
                    bool rtl = readDir == 180;
                    double step = justified ? width!.Value / (n - 1) : 0;
                    bool yStack = !justified && dx.Count == 0 && dy.Count > 0;
                    double curX = x, curY = y;
                    var batch = new List<(double px, double py, PdfFontResource res, string fontName, int gid)>();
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
                        if (TryResolveGlyph(canvas, fontRes, content[i],
                                out var gRes, out var gFont, out int gGid))
                        {
                            var (px, py) = canvas.ToPdf(gx, gy);
                            batch.Add((px, py, gRes, gFont, gGid));
                        }
                        if (!justified)
                        {
                            if (!yStack)
                            {
                                double adv = i < dx.Count ? dx[i] : (dx.Count > 0 ? dx[^1] : emMm * 0.5);
                                curX += rtl ? -adv : adv;
                            }
                            if (dy.Count > 0) curY += i < dy.Count ? dy[i] : dy[^1];
                        }
                    }
                    // 同字体、同基线的连续字形合并为一条 TJ：内容流缩小 ~10 倍，
                    // 且提取器（pdfminer/pdfplumber/pdftotext）按文本行重组而非逐字符框，
                    // 提取速度从分钟级降到亚秒级。
                    DrawRunBatch(canvas, batch, emPt);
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
        ConverterOptions opts, bool vertical, int readDir, double emMm, double emPt)
    {
        var content = canvas.Content;
        var reader = fontRes.Reader;
        double unit = emPt / reader.UnitsPerEm; // 字体单位 → PDF pt
        content.Save();
        content.SetFillColor(fillColor.r, fillColor.g, fillColor.b);
        try
        {
            foreach (var tc in text.GetTextCodes())
            {
                var s = (tc.Text ?? "").Replace("\r", "").Replace("\n", "");
                if (s.Length == 0) continue;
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
                        else curX += emMm * 0.5;
                    }
                    if (!reader.TryGetGlyph(s[i], out int gid)) continue;
                    var contours = reader.GetGlyphContours(gid);
                    if (contours.Count == 0) continue;
                    var (px, py) = canvas.ToPdf(gx, gy);
                    EmitContours(content, contours, px, py, unit, true);
                }
            }
        }
        finally { content.Restore(); }
    }

    /// <summary>
    /// 把 TrueType 轮廓写成 PDF 路径。TrueType 二次贝塞尔离线点 → PDF Q；
    /// 起止点不一致时补隐式在线点（TrueType contour 的最后一个点为隐含终点）。
    /// </summary>
    private static void EmitContours(PdfContentStream content,
        List<List<TrueTypeReader.OutlinePoint>> contours, double px, double py,
        double unit, bool fill)
    {
        content.Save();
        content.Concat(1, 0, 0, 1, px, py);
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
        if (fill) content.Fill();
        content.Restore();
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
    /// 批量绘制横向字形：同字体、同基线、x 单调前进的连续字形合并为一条 TJ 指令，
    /// 字距偏差（期望步进 − 字体自然步进）用 TJ 数值修正（1/1000 em 口径）。
    /// 换字体/换行/回退（RTL）时拆分新段，各自 SetTextMatrix 定位——渲染结果与逐字形 Tm 一致。
    /// </summary>
    private static void DrawRunBatch(NativePdfCanvas canvas,
        List<(double px, double py, PdfFontResource res, string fontName, int gid)> glyphs, double emPt)
    {
        if (glyphs.Count == 0) return;
        var content = canvas.Content;
        int start = 0;
        while (start < glyphs.Count)
        {
            string fontName = glyphs[start].fontName;
            int end = start + 1;
            while (end < glyphs.Count
                   && glyphs[end].fontName == fontName
                   && Math.Abs(glyphs[end].py - glyphs[start].py) < 0.01
                   && glyphs[end].px > glyphs[end - 1].px)
                end++;

            content.SetFont(fontName, emPt);
            content.SetTextMatrix(1, 0, 0, 1, glyphs[start].px, glyphs[start].py);
            var runs = new List<(int cid, double adjust1000)>(end - start);
            for (int k = start; k < end; k++)
            {
                double adjust = 0;
                if (k + 1 < end)
                {
                    // 期望步进（OFD 布局）与字体自然步进的差，TJ 数值补偿（正数缩小间距）。
                    // ShowCidsWithAdjustments 内部取负写出：位移 = 自然宽 + adjust。
                    double desired = glyphs[k + 1].px - glyphs[k].px;
                    double natural = glyphs[k].res.Reader.GetAdvanceWidth1000(glyphs[k].gid) / 1000.0 * emPt;
                    adjust = (desired - natural) * 1000.0 / emPt;
                }
                runs.Add((glyphs[k].gid, adjust));
            }
            content.ShowCidsWithAdjustments(runs);
            start = end;
        }
    }

    /// <summary>绘制单个字形（竖排/旋转/居中锚点等特殊场景）：按 CID 写出。</summary>
    private static void DrawGlyph(NativePdfCanvas canvas, PdfFontResource fontRes, char ch,
        double x, double y, double emPt, bool bold, bool italic, int charDir, bool centered)
    {
        if (!TryResolveGlyph(canvas, fontRes, ch, out _, out string fontName, out int gid)) return;

        var (px, py) = canvas.ToPdf(x, y);
        // Tf 已设置字号 emPt，Tm 只承担旋转/平移（缩放保持 1），否则字号被乘两次。
        double angle = charDir != 0 ? -charDir : 0;
        double rad = angle * Math.PI / 180.0;
        double a = Math.Cos(rad), b = Math.Sin(rad);
        double c = -Math.Sin(rad), d = Math.Cos(rad);
        // centered=true 时锚点是字身框中心，基线需下移约 0.88em 使字形居中
        double tx = centered ? px - (a + c) * emPt * 0.5 : px;
        double ty = centered ? py - (b + d) * emPt * 0.5 - emPt * 0.88 : py;
        canvas.Content.SetFont(fontName, emPt)
               .SetTextMatrix(a, b, c, d, tx, ty).ShowCids(new[] { gid });
    }

    private static PdfFontResource? ResolveFont(PdfFontManager fonts, CT_Font? ctFont,
        ResourceManage resMgt, bool bold, bool italic)
    {
        // 字体资源 key：按「实际解析到的字体文件」去重，而非 OFD 字体资源 ID。
        // intro.ofd 有 10 个 Font ID 但都映射到 simhei.ttf——若按资源 ID 区分会嵌入
        // 10 份相同子集（体积 41MB），按规范家族名区分只嵌 1 份。
        string? name = ctFont?.FontName;
        string? family = ctFont?.FamilyName;
        var embedded = OwnPdfFontRegistry.ResolveBytes(resMgt, ctFont);
        string canonical = OwnPdfFontRegistry.CanonicalName(name) ?? OwnPdfFontRegistry.CanonicalName(family) ?? "SimSun";
        byte[]? bytes = embedded ?? OwnPdfFontRegistry.LoadSystemFont(name) ?? OwnPdfFontRegistry.LoadSystemFont(family);
        bool fallback = bytes is null;
        if (fallback) bytes = OwnPdfFontRegistry.LoadSystemFont("SimSun");
        if (bytes is null) return null;
        // 所有无法解析的字体统一 fallback 到同一个 key，避免 intro.ofd 的
        // 12 个内嵌字体名各自生成一份完整 simhei 子集（PDF 体积 40MB 的根因）
        string key = embedded is not null ? "embed:" + canonical : fallback ? "sys:__fallback__" : "sys:" + canonical;

        try
        {
            var reader = OwnPdfFontRegistry.GetReader(key, bytes);
            return fonts.Register(key, reader);
        }
        catch { return null; }
    }
}
