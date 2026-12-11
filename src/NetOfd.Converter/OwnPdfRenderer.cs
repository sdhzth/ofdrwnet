using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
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
                    OwnPdfImageRenderer.DrawStamp(canvas, picture, boundary, opts.PPM, pictureType);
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
        ResourceManage resMgt, ConverterOptions opts, double layerAlpha)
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
            // 图元透明度：ExtGState ca/CA（P0，对齐 Java ofdrw 2.5.x SetAlpha 语义）
            if (alpha < 0.999) canvas.SetAlpha(alpha);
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
            }
        }
        finally { canvas.Restore(); }
    }

    /// <summary>
    /// 原生路径裁剪：把 Clip 各 Area 的 AbbreviatedData 作为子路径依次拼进同一路径后
    /// 一次 W n（非零环绕规则下多子路径即并集，免去 Skia 路径的显式 PathOps 求并）。
    /// 坐标为页坐标 mm，经 canvas.ToPdf 换算（此时画布矩阵尚为页级恒等）。
    /// </summary>
    private static void ApplyClips(NativePdfCanvas canvas, CTGraphicUnit obj)
    {
        var clips = obj.GetClips();
        if (clips is null) return;
        foreach (var clip in clips.Clips)
        {
            bool emitted = false;
            foreach (var area in clip.Areas)
            {
                if (string.IsNullOrWhiteSpace(area.AbbreviatedData)) continue;
                OwnPdfPathRenderer.EmitPath(canvas, area.AbbreviatedData);
                emitted = true;
            }
            if (emitted) canvas.Content.Clip();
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
        double emPt = emMm * canvas.PPM;
        int readDir = text.ReadDirection;
        bool vertical = readDir == 90 || readDir == 270;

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
                        DrawGlyph(canvas, fontRes, content[i], gx, gy, emPt, bold, italic, 0, false);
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
                }
            }
        }
        finally { c.EndText(); c.Restore(); }
    }

    /// <summary>绘制单个字形：把 OFD 坐标转为 PDF 绝对坐标，按 CID 写出。</summary>
    private static void DrawGlyph(NativePdfCanvas canvas, PdfFontResource fontRes, char ch,
        double x, double y, double emPt, bool bold, bool italic, int charDir, bool centered)
    {
        var reader = fontRes.Reader;
        string fontName = fontRes.ResourceName;
        if (!reader.TryGetGlyph(ch, out int gid))
        {
            // Latin-1 补充符号（¥/©等）在主字体缺失时回退 Arial——只影响当前字符，
            // 画完必须切回主字体，否则后续数字的 GID 会在 Arial 下被误解（金额变乱码）。
            if (ch >= 0xA0 && ch <= 0xFF)
            {
                var fallback = OwnPdfFontRegistry.GetArial(canvas.Fonts);
                if (fallback is not null && fallback.Reader.TryGetGlyph(ch, out int agid))
                {
                    reader = fallback.Reader;
                    gid = agid;
                    fontName = fallback.ResourceName;
                    canvas.Fonts.UseGlyph(fallback, gid, ch);
                }
            }
            if (gid < 0 || !reader.TryGetGlyph(ch, out _)) return;
        }
        else canvas.Fonts.UseGlyph(fontRes, gid, ch);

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
