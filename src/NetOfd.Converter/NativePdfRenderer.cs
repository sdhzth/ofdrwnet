using System.Globalization;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Reader;
using PdfSharp.Drawing;

namespace NetOfd.Converter;

/// <summary>
/// 原生 PDF 渲染器：把 OFD 图元直接写成 PDF 内容流（<c>Tj</c> 文字指令 + 子集字体），
/// 不经过 SkiaSharp 的 <c>SKDocument.CreatePdf</c> 后端。
/// <para>
/// 架构对应 Java ofdrw 的新版 PDF 管线：渲染意图 → PDF 指令 → PDF 对象，
/// 文字以 CID + ToUnicode 写入而不是展开成路径，因此：
/// <list type="bullet">
///   <item>内容流只有少量 <c>BT/Tf/Tm/Tj/ET</c> 指令，无成千上万条贝塞尔曲线；</item>
///   <item>TrueType 字体由 PdfSharp 做子集化，只嵌入实际用到的字形；</item>
///   <item>同一字体跨页复用同一个 PDF 字体对象。</item>
/// </list>
/// </para>
/// <para>
/// 渲染坐标系与 <see cref="OfdPageRenderer"/> 完全一致：不设全局缩放，
/// 每个图元把 PPM 烘焙进自己的变换矩阵（mm → pt），文字基线用
/// <see cref="XStringFormats.BaseLineLeft"/> 对齐 Skia 的 DrawText 语义。
/// </para>
/// </summary>
public static class NativePdfRenderer
{
    /// <summary>渲染一整页到 PdfSharp 的绘图上下文。</summary>
    public static void RenderPage(XGraphics gfx,
        PageObject page,
        ResourceManage resMgt,
        ConverterOptions opts,
        IReadOnlyList<(LayerType ZOrder, PageObject Page)>? templates = null,
        IReadOnlyList<(STBox Boundary, byte[] Picture, string PictureType)>? stamps = null)
    {
        if (page is null) return;

        var state = gfx.Save();
        try
        {
            foreach (var (zOrder, tplPage) in templates ?? Array.Empty<(LayerType, PageObject)>())
            {
                if (tplPage?.Content is null) continue;
                DrawTemplatePage(gfx, tplPage, resMgt, opts);
            }

            var content = page.Content;
            if (content is not null)
                foreach (var layer in content.GetLayers())
                    DrawLayer(gfx, layer, resMgt, opts);

            if (stamps is not null)
                foreach (var (boundary, picture, pictureType) in stamps)
                    DrawStamp(gfx, boundary, picture, pictureType, opts);
        }
        finally
        {
            gfx.Restore(state);
        }
    }

    private static void DrawTemplatePage(XGraphics gfx, PageObject tplPage, ResourceManage resMgt, ConverterOptions opts)
    {
        var content = tplPage.Content;
        if (content is null) return;
        foreach (var layer in content.GetLayers())
            DrawLayer(gfx, layer, resMgt, opts);
    }

    private static void DrawLayer(XGraphics gfx, CTLayer layer, ResourceManage resMgt, ConverterOptions opts)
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
            DrawGraphicUnit(gfx, obj, resMgt, opts, layerAlpha);
        }
    }

    private static void DrawGraphicUnit(XGraphics gfx, CTGraphicUnit obj,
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

        var saved = gfx.Save();
        try
        {
            gfx.ScaleTransform((float)opts.PPM, (float)opts.PPM);
            var b = obj.Boundary;
            if (b is not null)
                gfx.TranslateTransform((float)b.TopLeftX, (float)b.TopLeftY);
            if (obj.CTM is { Count: >= 6 } ctm)
                gfx.MultiplyTransform(new XMatrix(
                    (float)ctm[0], (float)ctm[1], (float)ctm[2],
                    (float)ctm[3], (float)ctm[4], (float)ctm[5]));

            switch (obj)
            {
                case CTText text:
                    DrawText(gfx, text, resMgt, opts, alpha, dp);
                    break;
                case CTPath path:
                    DrawPath(gfx, path, resMgt, opts, alpha, dp);
                    break;
                case CTImage image:
                    DrawImage(gfx, image, resMgt, alpha, obj.CTM is { Count: >= 6 });
                    break;
            }
        }
        finally
        {
            gfx.Restore(saved);
        }
    }

    // ── 文字 ───────────────────────────────────────────────────────────

    private static void DrawText(XGraphics gfx, CTText text, ResourceManage resMgt,
        ConverterOptions opts, double effAlpha, CT_DrawParam? dp)
    {
        var ctFont = text.Font is not null ? resMgt.GetFont(text.Font.Value) : null;
        bool bold = text.Bold || (ctFont?.Bold ?? false);
        bool italic = text.Italic || (ctFont?.Italic ?? false);

        var font = ResolveFont(ctFont, text.Size * opts.TextSizeScale, bold, italic, out var faceName);
        if (font is null) return;

        var fillColor = ToXColor((CT_Color?)(text.TextColor ?? dp?.FillColor), XColors.Black, resMgt, effAlpha);
        var strokeColor = ToXColor(text.StrokeColor, fillColor, resMgt, effAlpha);
        XBrush brush = new XSolidBrush(fillColor);

        int readDir = text.ReadDirection;
        bool vertical = readDir == 90 || readDir == 270;
        float emPx = (float)(text.Size * opts.TextSizeScale);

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
                double step = justified ? width!.Value / (n - 1) : emPx;
                for (int i = 0; i < n; i++)
                {
                    double ox = i < dx.Count ? dx[i] : (dx.Count > 0 ? dx[^1] : 0);
                    double oy = i < dy.Count ? dy[i] : (dy.Count > 0 ? dy[^1] : 0);
                    var saved = gfx.Save();
                    gfx.TranslateTransform((float)(x + ox + emPx / 2), (float)(y + vSign * i * step + emPx / 2));
                    if (text.CharDirection != 0) gfx.RotateTransform(text.CharDirection);
                    DrawGlyph(gfx, content[i], font, brush, 0, 0, emPx, bold, italic, XStringFormats.Center);
                    gfx.Restore(saved);
                }
            }
            else
            {
                bool rtl = readDir == 180;
                double step = justified ? width!.Value / (n - 1) : 0;
                double curX = x, curY = y;
                for (int i = 0; i < n; i++)
                {
                    if (justified)
                    {
                        curX = x + (rtl ? -step * i : step * i);
                        curY = y;
                        for (int k = 0; k < i && dy.Count > 0; k++)
                            curY += k < dy.Count ? dy[k] : dy[^1];
                    }
                    DrawGlyph(gfx, content[i], font, brush,
                        (float)curX, (float)curY, emPx, bold, italic);
                    if (!justified)
                    {
                        double adv = i < dx.Count ? dx[i] : (dx.Count > 0 ? dx[^1] : emPx * 0.5);
                        curX += rtl ? -adv : adv;
                        if (dy.Count > 0) curY += i < dy.Count ? dy[i] : dy[^1];
                    }
                }
            }
        }
    }

    /// <summary>
    /// 单字绘制：主字体缺字时（如 SimHei 无 ¥ / U+00A5）自动回退到 Arial，
    /// 避免显示成空白方框。回退字体只用于该字符，不影响整段排版。
    /// </summary>
    private static void DrawGlyph(XGraphics gfx, char ch, XFont font, XBrush brush,
        float x, float y, double sizePt, bool bold, bool italic, XStringFormat? format = null)
    {
        var s = ch.ToString();
        var fmt = format ?? XStringFormats.BaseLineLeft;
        // Latin-1 补充符号（¥/©/®等）与部分全角标点在 SimHei 中缺失
        bool needFallback = (ch >= 0xA0 && ch <= 0xFF && ch != 0xA0)
            || ch == '\uFFE5' || ch == '\uFF04' || ch == '\uFF0B';
        if (needFallback && PdfSharpFontResolver.Instance.ResolveTypeface("Arial", false, false) is not null)
        {
            var st = (bold ? XFontStyleEx.Bold : XFontStyleEx.Regular) | (italic ? XFontStyleEx.Italic : 0);
            var fb = new XFont("Arial", Math.Max(0.5, sizePt), st);
            gfx.DrawString(s, fb, brush, x, y, fmt);
        }
        else
        {
            gfx.DrawString(s, font, brush, x, y, fmt);
        }
    }

    private static XFont? ResolveFont(CT_Font? ctFont, double sizePt, bool bold, bool italic, out string faceName)
    {
        faceName = "";
        string? name = ctFont?.FontName;
        string? family = ctFont?.FamilyName;

        if (!string.IsNullOrEmpty(name) && PdfSharpFontResolver.Instance.ResolveTypeface(name, bold, italic) is not null)
            faceName = name!;
        else if (!string.IsNullOrEmpty(family) && PdfSharpFontResolver.Instance.ResolveTypeface(family, bold, italic) is not null)
            faceName = family!;
        else
        {
            var fallback = PdfSharpFontResolver.Instance.ResolveTypeface("SimSun", bold, italic);
            if (fallback is null) return null;
            faceName = "SimSun";
        }

        var style = (bold ? XFontStyleEx.Bold : XFontStyleEx.Regular) | (italic ? XFontStyleEx.Italic : 0);
        return new XFont(faceName, Math.Max(0.5, sizePt), style);
    }

    private static XColor ToXColor(CT_Color? src, XColor fallback, ResourceManage resMgt, double alpha)
        => NativePdfColorUtil.ToXColor(src, fallback, resMgt, alpha);

    // ── 路径 / 图像（首版保底实现）───────────────────────────────────

    private static void DrawPath(XGraphics gfx, CTPath path, ResourceManage resMgt,
        ConverterOptions opts, double alpha, CT_DrawParam? dp)
    {
        // 路径绘制详见 NativePdfPathRenderer（下一阶段）；首版先用现有 Skia 解析取点，
        // 直接映射到 XGraphicsPath，覆盖绝大多数直线/贝塞尔票据框线。
        NativePdfPathRenderer.Draw(gfx, path, resMgt, opts, alpha, dp);
    }

    private static void DrawImage(XGraphics gfx, CTImage image, ResourceManage resMgt,
        double alpha, bool hasCtm)
    {
        NativePdfImageRenderer.Draw(gfx, image, resMgt, alpha, hasCtm);
    }

    private static void DrawStamp(XGraphics gfx, STBox boundary, byte[] picture, string pictureType,
        ConverterOptions opts)
    {
        NativePdfImageRenderer.DrawStamp(gfx, picture, boundary, opts.PPM, pictureType);
    }
}
