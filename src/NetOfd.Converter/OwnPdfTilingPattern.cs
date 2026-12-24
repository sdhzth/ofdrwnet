using System.Text;
using NetOfd.Core.Rendering;
using NetOfd.Core.PageDescription;
using NetOfd.Core.PageDescription.Color;
using NetOfd.PdfWriter;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// P1-P5：OFD 图案底纹（CT_Pattern / PatternShd）→ PDF Tiling Pattern（PatternType 1）。
/// <para>
/// 对齐 Java ofdrw 2.5.x PdfPatternWriter：/BBox = 单元尺寸（mm→pt），
/// /XStep /YStep = 平铺间距，/PaintType 1（有色）、/TilingType 1（固定间距）。
/// 单元内容在其独立坐标系（左上原点、X 右、Y 下、单位 mm）中绘制，超出单元部分裁掉。
/// </para>
/// <para>
/// 实现选择：用纯托管 <see cref="ManagedRasterBackend"/> 离屏栅格化 CellContent
/// （图片 + 路径图元）为单个 RGBA 位图，再作为图像 XObject 写入图案流。
/// 图案单元在 PDF 中就是一个独立的重复图像，语义等价。零 SkiaSharp / 零平台 API。
/// 限制：ReflectMethod 非 Normal 与 RelativeTo=Page 按 Java「首版 Normal 近似」处理。
/// </para>
/// </summary>
internal static class OwnPdfTilingPattern
{
    /// <summary>
    /// 若 <paramref name="color"/> 挂接图案底纹，登记 Tiling Pattern 资源并返回资源名；
    /// 否则返回 null（调用方回退渐变/纯色）。
    /// </summary>
    public static string? TryCreatePattern(NativePdfCanvas canvas, CT_Color? color, ResourceManage resMgt)
    {
        if (color is null) return null;
        try
        {
            var pattern = color.GetPattern();
            if (pattern is null)
            {
                var shd = GetPatternShd(color);
                pattern = shd?.Pattern;
            }
            if (pattern is null) return null;
            return Create(canvas, pattern, resMgt);
        }
        catch { return null; }
    }

    private static CT_PatternShd? GetPatternShd(CT_Color color)
    {
        var e = color.Element.Elements().FirstOrDefault(x => x.Name.LocalName == "PatternShd");
        return e is null ? null : new CT_PatternShd(e);
    }

    private static string? Create(NativePdfCanvas canvas, CT_Pattern pattern, ResourceManage resMgt)
    {
        var cell = pattern.GetCellContent();
        if (cell is null) return null;
        double w = pattern.Width, h = pattern.Height;
        if (!(w > 0) || !(h > 0)) return null;
        double stepX = pattern.XStep, stepY = pattern.YStep;
        if (stepX < w) stepX = w;
        if (stepY < h) stepY = h;

        double ppm = canvas.PPM;
        int pxW = Math.Max(1, (int)Math.Ceiling(w * ppm));
        int pxH = Math.Max(1, (int)Math.Ceiling(h * ppm));
        if (pxW > 4096 || pxH > 4096) return null; // 异常巨大单元，跳过而非爆内存

        var pixels = RenderCell(cell, pxW, pxH, w, h, resMgt);
        if (pixels is null) return null;

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels))[..24];
        if (!canvas.ImageCache.TryGetValue(hash, out var cached))
        {
            var reference = PdfImageFactory.Create(canvas.Document, pixels, pxW, pxH);
            cached = (reference, "Im" + hash);
            canvas.ImageCache[hash] = cached;
        }

        // Pattern 流字典：BBox/XStep/YStep 以 pt 为单位
        var dict = new PdfDictionary()
            .Set("Type", "Pattern")
            .Set("PatternType", 1)
            .Set("PaintType", 1)
            .Set("TilingType", 1)
            .Set("BBox", new double[] { 0, 0, w * ppm, h * ppm })
            .Set("XStep", stepX * ppm)
            .Set("YStep", stepY * ppm)
            .Set("Resources", new PdfDictionary().Set("XObject", new PdfDictionary().Set(cached.Name, cached.Reference)));
        if (pattern.CTM is { Count: >= 6 } ctm)
        {
            double[] m = new double[6];
            for (int i = 0; i < 6; i++) m[i] = ctm[i];
            m[4] *= ppm;
            m[5] *= ppm;
            dict.Set("Matrix", m);
        }
        // 图案流内容：把单元格图像铺满 BBox
        var content = Encoding.ASCII.GetBytes($"q\n1 0 0 1 0 0 cm\n/{cached.Name} Do\nQ\n");
        var stream = new PdfStream(content, dict);
        var patternRef = canvas.Document.Add(stream);
        return canvas.RegisterTilingPattern(patternRef, "pat:" + hash);
    }

    /// <summary>
    /// 用纯托管光栅后端离屏栅格化 CellContent：图片按 Boundary 绘制、路径用
    /// OfdPathParser.ParseSegments + 纯色填充。返回 RGBA8888 像素；单元为空时返回 null。
    /// </summary>
    private static byte[]? RenderCell(CellContent cell, int pxW, int pxH,
        double cellW, double cellH, ResourceManage resMgt)
    {
        double sx = pxW / cellW, sy = pxH / cellH;
        bool drew = false;
        var commands = new List<RasterCommand>();

        foreach (var obj in cell.GetPageBlocks())
        {
            var b = obj.Boundary;
            double x = (b?.TopLeftX ?? 0) * sx;
            double y = (b?.TopLeftY ?? 0) * sy;
            double bw = (b?.Width ?? cellW) * sx;
            double bh = (b?.Height ?? cellH) * sy;
            if (bw <= 0 || bh <= 0) continue;

            if (obj is CTImage img)
            {
                if (img.ResourceID is null) continue;
                var mm = resMgt.GetMultiMedia(img.ResourceID.Value);
                byte[]? bytes = null;
                try { if (mm is not null) bytes = resMgt.GetImageData(mm); } catch { }
                if (bytes is null || bytes.Length == 0) continue;
                var src = ManagedImageUtil.Decode(bytes);
                if (src is null || src.Width <= 0 || src.Height <= 0) continue;
                commands.Add(new RasterCommand
                {
                    Image = src,
                    Transform = RasterMatrix.Scale(bw / src.Width, bh / src.Height)
                        .Concat(RasterMatrix.Translate(x, y)),
                    Interpolate = true
                });
                drew = true;
            }
            else if (obj is CTPath path && !string.IsNullOrWhiteSpace(path.AbbreviatedData))
            {
                // OFD 路径坐标以 mm 给出，需缩放到像素；路径本身处在单元坐标系内。
                var segs = OfdPathParser.ParseSegments(path.AbbreviatedData);
                if (segs.Count == 0) continue;
                var scaled = new RasterSegment[segs.Count];
                for (int i = 0; i < segs.Count; i++)
                {
                    var s = segs[i];
                    scaled[i] = new RasterSegment(s.Verb,
                        new RasterPoint(s.End.X * sx, s.End.Y * sy),
                        new RasterPoint(s.Control1.X * sx, s.Control1.Y * sy),
                        new RasterPoint(s.Control2.X * sx, s.Control2.Y * sy));
                }
                commands.Add(new RasterCommand
                {
                    Path = scaled,
                    Paint = new RasterPaint(new RasterColor(0, 0, 0, 255))
                });
                drew = true;
            }
        }
        if (!drew) return null;

        var page = new RasterPage
        {
            // 命令已是像素坐标；Dpi=25.4*96 且 Width=pxW/96*mm 不直观，
            // 直接令 Width=pxW、Dpi=25.4 → PixelWidth=pxW（mm→px 已在此前完成）。
            Width = pxW, Height = pxH, Dpi = 25.4, Commands = commands
        };
        using var bitmap = new ManagedRasterBackend().Render(page);
        return bitmap?.Pixels;
    }
}
