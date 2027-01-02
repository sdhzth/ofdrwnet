using System;
using System.Collections.Generic;
using System.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicType;
using NetOfd.Core.PageDescription.Color;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Core.PageDescription;
using NetOfd.Core.Rendering;
using NetOfd.Reader;

namespace NetOfd.Converter;

/// <summary>
/// K1 图形级页面编译器：把 OFD 图元逐条编译为后端无关的 <see cref="RasterCommand"/>，
/// 同时提供 <see cref="ExtractText"/> / <see cref="MeasureObject(object, RasterCompileOptions)"/>（Go PageCompiler 三能力）。
/// <para>
/// 复杂样式（图案/渐变/Gouraud/复合对象/图像蒙版/继承 DrawParam）当前不在指令化范围，
/// CompileDetailed 返回 null，调用方应回退到 <see cref="DefaultPageCompiler"/> 的
/// 整页位图编译，保证像素正确性。后续可逐步扩大指令化覆盖面。
/// </para>
/// </summary>
public sealed class GraphicLevelCompiler : IGraphicPageCompilerBackend
{
    public string Name => "graphic-level";

    private readonly IFontBackend? _fonts;
    private readonly IPageCompilerBackend _fallback = new DefaultPageCompiler();
    /// <summary>页面背景色（对应 ConverterOptions.Background）。默认白色，与 OfdPageRenderer.Render 一致。</summary>
    private readonly RasterColor _background;
    public GraphicLevelCompiler() : this(null, new RasterColor(255, 255, 255, 255)) { }
    public GraphicLevelCompiler(IFontBackend? fonts) : this(fonts, new RasterColor(255, 255, 255, 255)) { }
    public GraphicLevelCompiler(IFontBackend? fonts, RasterColor background)
    {
        _fonts = fonts;
        _background = background;
    }

    public RasterPage? CompileDetailed(DefaultPageCompiler.PageSource src, RasterCompileOptions options)
    {
        var content = src.Page.Content;
        if (content is null) return null;
        double ppm = options.Dpi / 25.4;
        var commands = new List<RasterCommand>();
        // 背景：整页填充，对应 OfdPageRenderer.Render 中的 canvas.Clear(opts.Background)。
        // 用单位矩形 + mm 缩放表示，两个光栅后端（Skia/纯托管）都能消费。
        if (_background.A > 0)
        {
            var unit = new[]
            {
                new RasterSegment(RasterVerb.Move, new RasterPoint(0, 0)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(1, 0)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(1, 1)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(0, 1)),
                new RasterSegment(RasterVerb.Close, new RasterPoint(0, 0)),
            };
            commands.Add(new RasterCommand
            {
                Path = unit, Paint = new RasterPaint(_background),
                Transform = RasterMatrix.Scale(src.WidthMm * ppm, src.HeightMm * ppm),
                IsBackground = true
            });
        }
        foreach (var layer in content.GetLayers())
        {
            if (layer is null) continue;
            if (layer.DrawParam is not null) return null; // 复杂继承：回退
            foreach (var obj in layer.GetGraphicObjects())
            {
                if (obj is null || !obj.Visible || obj.Alpha is not null && obj.Alpha < 255) return null;
                if (obj.DrawParam is not null) return null;
                var m = ToRasterMatrix(obj, ppm);
                switch (obj)
                {
                    case CTPath path:
                        if (!TryCompilePath(path, src.Resources, m, ppm, commands)) return null;
                        break;
                    case CTImage image:
                        if (!TryCompileImage(image, obj, src.Resources, m, commands)) return null;
                        break;
                    case CTText text:
                        if (!TryCompileText(text, src.Resources, m, ppm, commands)) return null;
                        break;
                    default:
                        return null;
                }
            }
        }
        return new RasterPage
        {
            Width = src.WidthMm, Height = src.HeightMm, Dpi = options.Dpi,
            Commands = commands
        };
    }

    RasterPage IPageCompilerBackend.CompilePage(object page, RasterCompileOptions options)
    {
        if (page is not DefaultPageCompiler.PageSource src) throw new ArgumentException("需传入 PageSource", nameof(page));
        // 复杂样式页不在指令化范围内：回退整页位图编译，保证调用方始终得到正确像素。
        // 与 CompileDetailed 的 null 语义分开，便于测试/诊断显式探测可指令化性。
        return CompileDetailed(src, options) ?? _fallback.CompilePage(src, options);
    }

    public PageText ExtractText(object page, RasterCompileOptions options)
    {
        if (page is not DefaultPageCompiler.PageSource src) return new PageText(Array.Empty<PageTextItem>());
        var items = new List<PageTextItem>();
        double ppm = options.Dpi / 25.4;
        foreach (var layer in src.Page.Content?.GetLayers() ?? Enumerable.Empty<CTLayer>())
        foreach (var obj in layer.GetGraphicObjects())
            if (obj is CTText text)
            {
                var m = ToRasterMatrix(obj, ppm);
                foreach (var code in text.GetTextCodes())
                {
                    if (string.IsNullOrEmpty(code.Text)) continue;
                    var p = m.Transform(new RasterPoint(code.X, code.Y));
                    double w = code.Width ?? code.Text.Length * (text.Size / 2.0);
                    items.Add(new PageTextItem(code.Text, p.X, p.Y, w * ppm, text.Size * ppm));
                }
            }
        return new PageText(items);
    }

    public ObjectMeasurement? MeasureObject(object graphicUnit, RasterCompileOptions options)
        => MeasureObject(graphicUnit, options, MeasureOptions.Default);

    /// <summary>
    /// 在给定度量上下文下计算对象在页面坐标（毫米）中的包围盒与可选填充轮廓。
    /// <para>
    /// 对齐 Go <c>MeasureOptions/Parent/BoundaryInCTM/Clip/Contours</c>：
    /// Parent 为父变换；BoundaryInCTM 指定 Boundary 是否先经自身 CTM 变换；
    /// Clip 为页面坐标中的凸裁剪多边形；Contours 为 true 时收集裁剪后的轮廓。
    /// </para>
    /// </summary>
    public ObjectMeasurement? MeasureObject(object graphicUnit, RasterCompileOptions options, MeasureOptions measureOptions)
    {
        if (graphicUnit is not CTGraphicUnit unit) return null;
        var b = unit.Boundary;
        if (b is null) return null;
        measureOptions ??= MeasureOptions.Default;

        var ownCtm = ReadCtm(unit.CTM);
        var m = measureOptions.Parent ?? RasterMatrix.Identity;
        var boundaryMatrix = measureOptions.BoundaryInCTM && ownCtm is not null ? m.Concat(ownCtm.Value) : m;

        var poly = new List<RasterPoint>(4)
        {
            boundaryMatrix.Transform(new RasterPoint(b.TopLeftX, b.TopLeftY)),
            boundaryMatrix.Transform(new RasterPoint(b.TopLeftX + b.Width, b.TopLeftY)),
            boundaryMatrix.Transform(new RasterPoint(b.TopLeftX + b.Width, b.TopLeftY + b.Height)),
            boundaryMatrix.Transform(new RasterPoint(b.TopLeftX, b.TopLeftY + b.Height)),
        };
        if (measureOptions.Clip is { Count: >= 3 } clip)
            poly = ClipConvexPolygon(poly, clip);
        if (poly.Count == 0) return null;

        double minX = poly.Min(p => p.X), maxX = poly.Max(p => p.X);
        double minY = poly.Min(p => p.Y), maxY = poly.Max(p => p.Y);
        if (measureOptions.Contours)
            return new ObjectMeasurement(minX, minY, maxX - minX, maxY - minY,
                new[] { new ObjectContour(poly) });
        return new ObjectMeasurement(minX, minY, maxX - minX, maxY - minY);
    }

    private static RasterMatrix? ReadCtm(NetOfd.Core.BasicType.STArray? ctm)
    {
        if (ctm is null || ctm.Count < 6) return null;
        double[] v = ctm.ToDoubleArray();
        return new RasterMatrix(v[0], v[1], v[2], v[3], v[4], v[5]);
    }

    /// <summary>Sutherland–Hodgman 凸多边形裁剪（全部坐标为页面毫米）。</summary>
    private static List<RasterPoint> ClipConvexPolygon(IReadOnlyList<RasterPoint> subject, IReadOnlyList<RasterPoint> clip)
    {
        bool clipCw = SignedArea(clip) < 0;
        var output = new List<RasterPoint>(subject);
        for (int i = 0; i < clip.Count && output.Count > 0; i++)
        {
            var a = clip[i];
            var c = clip[(i + 1) % clip.Count];
            var input = output;
            output = new List<RasterPoint>(input.Count + 1);
            for (int j = 0; j < input.Count; j++)
            {
                var p = input[j];
                var q = input[(j + 1) % input.Count];
                bool pin = Cross(a, c, p) >= -1e-9 ? !clipCw : clipCw;
                bool qin = Cross(a, c, q) >= -1e-9 ? !clipCw : clipCw;
                if (pin && qin) output.Add(q);
                else if (pin && !qin) output.Add(Intersect(a, c, p, q));
                else if (!pin && qin)
                {
                    output.Add(Intersect(a, c, p, q));
                    output.Add(q);
                }
            }
        }
        return output;
    }

    private static double Cross(RasterPoint a, RasterPoint c, RasterPoint p)
        => (c.X - a.X) * (p.Y - a.Y) - (c.Y - a.Y) * (p.X - a.X);

    private static double SignedArea(IReadOnlyList<RasterPoint> poly)
    {
        double s = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var p = poly[i];
            var q = poly[(i + 1) % poly.Count];
            s += p.X * q.Y - q.X * p.Y;
        }
        return s * 0.5;
    }

    private static RasterPoint Intersect(RasterPoint a, RasterPoint c, RasterPoint p, RasterPoint q)
    {
        double d1 = Cross(a, c, p), d2 = Cross(a, c, q);
        double denom = d1 - d2;
        if (Math.Abs(denom) < 1e-12) return q;
        double t = d1 / denom;
        return new RasterPoint(p.X + t * (q.X - p.X), p.Y + t * (q.Y - p.Y));
    }

    // ── 内部 ───────────────────────────────────────────────────────
    private static RasterMatrix ToRasterMatrix(CTGraphicUnit obj, double ppm)
    {
        var m = RasterMatrix.Scale(ppm, ppm);
        if (obj.Boundary is { } b) m = m.Concat(RasterMatrix.Translate(b.TopLeftX, b.TopLeftY));
        if (obj.CTM is { Count: >= 6 } ctm)
        {
            double[] v = ctm.ToDoubleArray();
            m = m.Concat(new RasterMatrix(v[0], v[1], v[2], v[3], v[4], v[5]));
        }
        return m;
    }

    private static bool TryCompilePath(CTPath path, ResourceManage res, RasterMatrix m, double ppm, List<RasterCommand> commands)
    {
        // 图案/Gouraud/虚线：指令化需要平铺/顶点色语义，暂回退
        if (path.StrokeColor?.GetPattern() is not null || path.FillColor?.GetPattern() is not null
            || (path.FillColor?.GetGouraudShd() is { } gs && HasCmykVertex(gs, res))
            || (path.FillColor?.GetLaGouraudShd() is { } ls && HasCmykVertex(ls, res))
            || path.Dash is { Count: > 0 }) return false;
        var segs = OfdPathParser.ParseSegments(path.AbbreviatedData);
        if (segs.Count == 0) return true;
        bool evenOdd = path.Rule == "EvenOdd";
        // 对齐 Skia OfdPageRenderer：先描边后填充，填充覆盖描边内侧一半，
        // 最终只有外侧半边显示描边色（顺序反了会导致描边压在填充上）。
        if (path.Stroke)
        {
            // OFD 规范：StrokeColor 缺省为黑色（对齐 Skia OfdColorUtil.ToSKColor(null, Black)）。
            // 此前 StrokeColor 为 null 时直接跳过描边，导致矩形边缘缺少黑色细线。
            var strokeColor = path.StrokeColor is not null
                ? ManagedColorUtil.ToColorOrNull(path.StrokeColor, res)
                : new RasterColor(0, 0, 0, 255);
            if (strokeColor is { } stroke && stroke.A > 0)
                commands.Add(new RasterCommand { Path = segs, Paint = BuildRasterPaint(path.StrokeColor, res, path.Boundary, stroke), Transform = m,
                    // OFD LineWidth="0" 表示 hairline（Skia StrokeWidth=0 → 1 设备像素），
                    // 不是默认 0.353mm。此前回退 0.353mm 经 ppm 放大后描边宽 2.7 倍，
                    // 导致所有矩形边缘像素与 Skia 不一致。
                    Stroke = new StrokeOptions(path.LineWidth > 0 ? path.LineWidth : 1.0 / ppm) });
        }
        if (path.Fill && path.FillColor is not null)
        {
            var c = ManagedColorUtil.ToColorOrNull(path.FillColor, res);
            if (c is { } fill && fill.A > 0)
                commands.Add(new RasterCommand { Path = segs, Paint = BuildRasterPaint(path.FillColor, res, path.Boundary, fill), EvenOdd = evenOdd, Transform = m });
        }
        return true;
    }

    private static bool TryCompileImage(CTImage image, CTGraphicUnit obj, ResourceManage res, RasterMatrix m, List<RasterCommand> commands)
    {
        var mm = image.ResourceID is null ? null : res.GetMultiMedia(image.ResourceID.Value);
        if (mm is null) return false;
        var raw = res.GetImageData(mm);
        if (raw is null) return false;
        // 纯 BCL 解码：JPEG / PNG 走自研解码器；其它格式返回 false 由调用方回退。
        var effective = ManagedImageUtil.Decode(raw);
        if (effective is null) return false;
        if (image.ImageMask is { } maskId)
        {
            var maskMm = res.GetMultiMedia(maskId);
            byte[]? maskRaw = null;
            if (maskMm is not null)
                try { maskRaw = res.GetImageData(maskMm); } catch { }
            var maskBmp = maskRaw is null ? null : ManagedImageUtil.Decode(maskRaw);
            if (maskBmp is not null && maskBmp.Width == effective.Width && maskBmp.Height == effective.Height)
            {
                var composed = new RasterBitmap(effective.Width, effective.Height);
                for (int y = 0; y < effective.Height; y++)
                    for (int x = 0; x < effective.Width; x++)
                    {
                        int k = (y * effective.Width + x) * 4;
                        var src = effective.GetPixel(x, y);
                        var px = maskBmp.GetPixel(x, y);
                        int gray = (px.Red + px.Green + px.Blue) / 3;
                        composed.Pixels[k] = src.Red;
                        composed.Pixels[k + 1] = src.Green;
                        composed.Pixels[k + 2] = src.Blue;
                        composed.Pixels[k + 3] = (byte)(gray > 244 ? 0 : src.Alpha);
                    }
                effective = composed;
            }
            maskBmp?.Dispose();
        }
        // OFD 标准：图像数据先归一化到单位正方形 (0,0)-(1,1)，再由 CTM 映射到容器坐标系。
        // ToRasterMatrix 已把 CTM 叠进 m（映射单位方形→设备像素），
        // 而 DrawImage 按图像像素坐标 [0,Width)×[0,Height) 采样，故需再乘 Scale(1/W,1/H)，
        // 与 Skia OfdPageRenderer.DrawImage 的 norm = TotalMatrix · Scale(1/w,1/h) 一致。
        // 无 CTM（不合规文件）时 ToRasterMatrix 只含 scale(ppm)·translate(boundary)，
        // 此时 Skia 回退路径按 Boundary 尺寸铺满，等价于像素坐标到 Boundary 的线性映射，无需额外缩放。
        var drawM = obj.CTM is { Count: >= 6 }
            ? m.Concat(RasterMatrix.Scale(1.0 / effective.Width, 1.0 / effective.Height))
            : m;
        commands.Add(new RasterCommand { Image = effective, Transform = drawM });
        return true;
    }

    private bool TryCompileText(CTText text, ResourceManage res, RasterMatrix m, double ppm, List<RasterCommand> commands)
    {
        // 字体后端可用且无显式 CGTransform：把每个 TextCode 编译为真实字形轮廓
        if (_fonts is not null && text.GetCGTransforms().Count == 0)
        {
            var ctFont = text.Font is not null ? res.GetFont(text.Font.Value) : null;
            int style = (text.Bold || (ctFont?.Bold ?? false) ? 1 : 0) | (text.Italic || (ctFont?.Italic ?? false) ? 2 : 0);
            string family = ctFont?.FamilyName ?? ctFont?.FontName
                ?? (ctFont?.Serif == true ? "Serif" : "Sans");
            double sizeMm = text.Size > 0 ? text.Size : 3;
            double hscale = text.HScale > 0 ? text.HScale : 1.0;
            // 字形轮廓复用键：同族/同风格/同字号/同 glyphId 的轮廓在 SVG 中只写一次
            // <defs><path id>，其余位置用 <use transform> 引用；只在支持精确字形身份时填充。
            string shapePrefix = string.Concat(family, "|", style.ToString(), "|", sizeMm.ToString("R", System.Globalization.CultureInfo.InvariantCulture), "|");
            var paint = new RasterPaint(ManagedColorUtil.ToColorOrNull(text.TextColor, res) ?? ManagedColorUtil.Black);
            bool any = false;
            foreach (var code in text.GetTextCodes())
            {
                if (string.IsNullOrEmpty(code.Text)) continue;
                var run = _fonts.Shape(new FontKey(family, style), code.Text, sizeMm);
                if (run is null) return false; // 后端不支持：回退整页位图，保证正确
                double penX = code.X;
                double penY = code.Y;
                foreach (var glyph in run.Glyphs)
                {
                    if (glyph.Segments.Count > 0)
                    {
                        var gm = m.Concat(RasterMatrix.Translate(penX, penY));
                        if (Math.Abs(hscale - 1.0) > 1e-6) gm = gm.Concat(RasterMatrix.Scale(hscale, 1));
                        commands.Add(new RasterCommand
                        {
                            Path = glyph.Segments,
                            Paint = paint,
                            Transform = gm,
                            GlyphShapeKey = string.Concat(shapePrefix, glyph.GlyphId.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        });
                        any = true;
                    }
                    penX += glyph.Advance;
                }
            }
            if (any) return true;
        }
        if (_fonts is not null && text.GetCGTransforms().Count > 0) return false;

        // 无字体后端：维持旧行为，包围盒矩形近似
        foreach (var code in text.GetTextCodes())
        {
            if (string.IsNullOrEmpty(code.Text)) continue;
            double size = text.Size > 0 ? text.Size : 3;
            double w = code.Width ?? code.Text.Length * size / 2;
            // 以字符包围盒矩形近似（文本提取由 ExtractText 提供精确字符串）
            var segs = new[]
            {
                new RasterSegment(RasterVerb.Move, new RasterPoint(code.X, code.Y)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(code.X + w, code.Y)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(code.X + w, code.Y + size)),
                new RasterSegment(RasterVerb.Line, new RasterPoint(code.X, code.Y + size)),
                new RasterSegment(RasterVerb.Close, default),
            };
            var c = ManagedColorUtil.ToColorOrNull(text.TextColor, res) ?? ManagedColorUtil.Black;
            commands.Add(new RasterCommand { Path = segs, Paint = new RasterPaint(c), Transform = m });
        }
        return true;
    }

    /// <summary>纯色 / 轴向渐变 / 径向渐变 → 后端无关 RasterPaint（坐标已按 Boundary 相对化）。</summary>
    public static RasterPaint BuildRasterPaint(NetOfd.Core.PageDescription.Color.CT_Color? color, ResourceManage res,
        STBox? boundary, RasterColor flat)
    {
        var gradient = TryGradient(color, res, boundary);
        return gradient is null ? new RasterPaint(flat) : new RasterPaint(flat, gradient);
    }

    private static RasterGradient? TryGradient(NetOfd.Core.PageDescription.Color.CT_Color? color, ResourceManage res, STBox? boundary)
    {
        var gouraudCluster = color?.GetGouraudShd() ?? (NetOfd.Core.PageDescription.Color.CT_GouraudShd?)color?.GetLaGouraudShd();
        if (gouraudCluster is { } gouraud)
        {
            if (HasCmykVertex(gouraud, res)) return null;
            var mesh = BuildGouraudMesh(gouraud, res, boundary);
            if (mesh is null) return null;
            return new RasterGradient(RasterGradientKind.Mesh, Array.Empty<RasterStop>(), Mesh: mesh);
        }
        if (color?.GetAxialShd() is { } axial)
        {
            var stops = BuildStops(axial, res);
            if (stops is null || axial.StartPoint is null || axial.EndPoint is null) return null;
            double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;
            return new RasterGradient(RasterGradientKind.Axial, stops,
                new RasterPoint(axial.StartPoint.X - ox, axial.StartPoint.Y - oy),
                new RasterPoint(axial.EndPoint.X - ox, axial.EndPoint.Y - oy),
                Spread: ToSpread(axial.MapType));
        }
        if (color?.GetRadialShd() is { } radial)
        {
            var stops = BuildStops(radial, res);
            if (stops is null || radial.StartPoint is null || radial.EndPoint is null) return null;
            double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;
            return new RasterGradient(RasterGradientKind.Radial, stops,
                new RasterPoint(radial.StartPoint.X - ox, radial.StartPoint.Y - oy),
                new RasterPoint(radial.EndPoint.X - ox, radial.EndPoint.Y - oy),
                radial.StartRadius, radial.EndRadius, ToSpread(radial.MapType));
        }
        return null;
    }

    private static RasterSpread ToSpread(NetOfd.Core.PageDescription.Color.MapType map) => new(map switch
    {
        NetOfd.Core.PageDescription.Color.MapType.Repeat => 1,
        NetOfd.Core.PageDescription.Color.MapType.Reflect => 2,
        _ => 0,
    }, map.ToString());

    private static IReadOnlyList<RasterStop>? BuildStops(NetOfd.Core.PageDescription.Color.CT_Shd shd, ResourceManage res)
    {
        var (colors, positions) = ManagedColorUtil.BuildColorStops(shd.GetSegments(), res);
        if (colors.Length == 0) return null;
        var result = new List<RasterStop>(colors.Length);
        for (int i = 0; i < colors.Length; i++)
            result.Add(new RasterStop(colors[i], positions[i]));
        return result;
    }

    private static bool HasCmykVertex(NetOfd.Core.PageDescription.Color.CT_GouraudShd shd, ResourceManage res)
        => shd.GetPoints().Any(p => p.Color is not null &&
            p.Color.GetColorCluster() is NetOfd.Core.PageDescription.Color.CT_Color c &&
            OfdColorUtil.TryGetCmykComponents(c, res, out _));

    private static RasterMesh? BuildGouraudMesh(NetOfd.Core.PageDescription.Color.CT_GouraudShd shd,
        ResourceManage res, STBox? boundary)
    {
        var points = shd.GetPoints();
        if (points.Count < 3) return null;
        double ox = boundary?.TopLeftX ?? 0d, oy = boundary?.TopLeftY ?? 0d;
        var tris = new List<RasterMeshTriangle>();
        void Emit(NetOfd.Core.PageDescription.Color.Point a,
            NetOfd.Core.PageDescription.Color.Point b,
            NetOfd.Core.PageDescription.Color.Point c)
        {
            RasterMeshVertex V(NetOfd.Core.PageDescription.Color.Point p)
            {
                var col = ManagedColorUtil.ToColor(p.Color, ManagedColorUtil.Black, res);
                return new RasterMeshVertex(new RasterPoint((p.X ?? 0) - ox, (p.Y ?? 0) - oy), col);
            }
            tris.Add(new RasterMeshTriangle(V(a), V(b), V(c)));
        }

        if (shd is CT_LaGouraudShd lat && lat.VerticesPerRow is int vpr && vpr >= 2)
        {
            var rows = new List<NetOfd.Core.PageDescription.Color.Point[]>();
            for (int i = 0; i < points.Count; i += vpr) rows.Add(points.Skip(i).Take(vpr).ToArray());
            for (int r = 0; r + 1 < rows.Count; r++)
                for (int c = 0; c + 1 < Math.Min(rows[r].Length, rows[r + 1].Length); c++)
                {
                    Emit(rows[r][c], rows[r][c + 1], rows[r + 1][c + 1]);
                    Emit(rows[r][c], rows[r + 1][c + 1], rows[r + 1][c]);
                }
        }
        else
        {
            Emit(points[0], points[1], points[2]);
            var a = points[0]; var b = points[1]; var c = points[2];
            int i = 3;
            while (i < points.Count)
            {
                var d = points[i++];
                var flag = d.EdgeFlag ?? NetOfd.Core.PageDescription.Color.EdgeFlag.Flag0;
                if (flag == NetOfd.Core.PageDescription.Color.EdgeFlag.Flag0)
                {
                    if (i + 1 >= points.Count) break;
                    var e = points[i]; var g = points[i + 1]; i += 2;
                    Emit(d, e, g); a = d; b = e; c = g;
                }
                else if (flag == NetOfd.Core.PageDescription.Color.EdgeFlag.Flag1)
                {
                    Emit(b, c, d); a = b; b = c; c = d;
                }
                else { Emit(a, c, d); b = c; c = d; }
            }
        }
        if (tris.Count == 0) return null;
        RasterColor? back = shd.Extend == true && shd.BackColor is not null
            ? ManagedColorUtil.ToColor(shd.BackColor, ManagedColorUtil.Transparent, res) : null;
        return new RasterMesh { Triangles = tris, BackColor = back };
    }
}
