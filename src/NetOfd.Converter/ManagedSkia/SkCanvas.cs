using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>
/// 自研 RasterCanvas：SkiaSharp SKCanvas 的最小兼容实现。
/// 内部把绘制调用转成后端无关的 <see cref="RasterCommand"/>，由 <see cref="ManagedRasterBackend"/> 光栅化。
/// 矩阵/裁剪栈语义与 Skia 一致，供 OfdPageRenderer 业务代码零改动切换。
/// </summary>
public class SKCanvas : IDisposable
{
    private readonly int _width, _height;
    private readonly List<RasterCommand> _commands = new();
    private readonly Stack<SKMatrix> _matrixStack = new();
    private readonly Stack<(IReadOnlyList<RasterSegment>? Clip, bool EvenOdd)> _clipStack = new();
    // 逐画布的路径变换缓存：字形路径由 OfdPageRenderer 全局缓存复用同一 SKPath 实例，
    // 同一字形在同一 CTM 下（fill+stroke、重复字符）避免重复分配/变换 RasterSegment[]。
    // 以画布为作用域，随页面释放，不跨文档累积；key 中路径容器（SKPath 或字形段列表）按引用相等。
    private SKMatrix _matrix = SKMatrix.Identity;
    private IReadOnlyList<RasterSegment>? _clip;
    private bool _clipEvenOdd;
    private readonly SKPath _rectScratch = new();

    private readonly SKBitmap? _target;
    /// <summary>SVG 逐字形轮廓复用身份（由 OfdPageRenderer.DrawCharsAsPath 设置）。</summary>
    internal string? CurrentGlyphShapeKey;
    internal void SetGlyphShapeKey(string? key) => CurrentGlyphShapeKey = key;
    public SKCanvas(int width, int height) { _width = Math.Max(1, width); _height = Math.Max(1, height); }
    public SKCanvas(SKBitmap bitmap) : this(bitmap.Width, bitmap.Height)
    {
        _target = bitmap;
        bitmap.AttachCanvas(this); // 读取像素时按需 flush（Skia 立即模式语义，避免逐调用 O(n²) 重绘）
    }

    /// <summary>当前总矩阵（Skia TotalMatrix）。</summary>
    public SKMatrix TotalMatrix => _matrix;
    public int Width => _width;
    public int Height => _height;

    public int Save() { _matrixStack.Push(_matrix); _clipStack.Push((_clip, _clipEvenOdd)); return _matrixStack.Count - 1; }
    public void Restore()
    {
        if (_matrixStack.Count == 0) return;
        _matrix = _matrixStack.Pop();
        var clip = _clipStack.Pop();
        _clip = clip.Clip;
        _clipEvenOdd = clip.EvenOdd;
    }
    public void RestoreToCount(int count)
    {
        while (_matrixStack.Count > count) Restore();
    }

    public void Clear(SKColor color)
    {
        var c = new RasterColor(color.Red, color.Green, color.Blue, color.Alpha);
        // Skia 的 Clear 立即作用于目标位图；兼容层必须同步写入，
        // 否则先 FromBitmap 再 Dispose 的调用方（测试/业务）拿到的是未清屏的空白位图。
        if (_target is not null)
        {
            var p = _target.Inner.Pixels;
            if (BitConverter.IsLittleEndian)
            {
                uint pattern = (uint)(c.R | (c.G << 8) | (c.B << 16) | (c.A << 24));
                System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(p.AsSpan()).Fill(pattern);
            }
            else
            {
                for (int i = 0; i + 3 < p.Length; i += 4)
                { p[i] = c.R; p[i + 1] = c.G; p[i + 2] = c.B; p[i + 3] = c.A; }
            }
        }
        _commands.Add(new RasterCommand
        {
            IsBackground = true,
            Paint = new RasterPaint(c)
        });
    }

    public void Scale(float sx, float sy) => Concat(SKMatrix.CreateScale(sx, sy));
    public void Translate(float dx, float dy) => Concat(SKMatrix.CreateTranslation(dx, dy));
    public void RotateDegrees(float degrees) => Concat(SKMatrix.CreateRotationDegrees(degrees));
    public void Concat(SKMatrix m) => _matrix = SKMatrix.Concat(_matrix, m);
    public void SetMatrix(SKMatrix m) => _matrix = m;

    public void ClipPath(SKPath path, SKClipOperation op = SKClipOperation.Intersect, bool antialias = true)
    {
        var transformed = new SKPath();
        path.Transform(_matrix, transformed);
        var segs = transformed.Segments;
        if (op == SKClipOperation.Intersect)
        {
            _clip = segs.Count == 0 ? Array.Empty<RasterSegment>() : segs;
            _clipEvenOdd = path.FillType == SKPathFillType.EvenOdd;
        }
        else
        {
            _clip = null; // Difference 语义：移除区域；本兼容层保守放开（渲染器只使用 Intersect）
            _clipEvenOdd = false;
        }
    }

    public void DrawPath(SKPath path, SKPaint paint)
    {
        if (path.IsEmpty) return;
        if (CurrentGlyphShapeKey is not null && _clip is null
            && paint.Style == SKPaintStyle.Fill && paint.Shader?.Gradient is null && paint.PathEffect is null)
        {
            _commands.Add(new RasterCommand
            {
                Path = path.Segments,
                Paint = new RasterPaint(new RasterColor(paint.Color.Red, paint.Color.Green,
                    paint.Color.Blue, paint.Color.Alpha)),
                Transform = _matrix.ToRaster(),
                EvenOdd = path.FillType == SKPathFillType.EvenOdd,
                GlyphShapeKey = CurrentGlyphShapeKey
            });
            return;
        }
        RecordPath(path.GetTransformed(_matrix), path.FillType == SKPathFillType.EvenOdd, paint);
    }

    private void RecordPath(IReadOnlyList<RasterSegment> segs, bool evenOdd, SKPaint paint)
    {
        bool hasStroke = paint.Style != SKPaintStyle.Fill;
        bool hasFill = paint.Style != SKPaintStyle.Stroke;

        var paintColor = new RasterColor(paint.Color.Red, paint.Color.Green, paint.Color.Blue, paint.Color.Alpha);
        // 路径点已由局部坐标变换到像素坐标，渐变锚点必须同步变换，否则轴向 t 恒为 1（整块纯蓝/纯红）。
        var gradient = TransformGradient(paint.Shader?.Gradient, _matrix);
        var rasterPaint = new RasterPaint(paintColor, gradient);

        if (hasFill)
        {
            _commands.Add(new RasterCommand
            {
                Path = segs,
                Paint = rasterPaint,
                Clip = _clip,
                ClipIsPixel = true,
                ClipEvenOdd = _clipEvenOdd,
                Transform = RasterMatrix.Identity,
                EvenOdd = evenOdd
            });
        }
        if (hasStroke)
        {
            var cap = paint.StrokeCap switch
            {
                SKStrokeCap.Round => "round",
                SKStrokeCap.Square => "square",
                _ => "butt"
            };
            var join = paint.StrokeJoin switch
            {
                SKStrokeJoin.Round => "round",
                SKStrokeJoin.Bevel => "bevel",
                _ => "miter"
            };
            double[]? dash = paint.PathEffect?.Intervals
                .Select(v => (double)v).ToArray();
            // 路径点已变换到像素空间，线宽同样要按矩阵缩放（Skia 描边随 CTM 缩放）。
            double strokeScale = Math.Max(Math.Abs(_matrix.ScaleX), Math.Abs(_matrix.ScaleY));
            _commands.Add(new RasterCommand
            {
                Path = segs,
                Paint = rasterPaint,
                Clip = _clip,
                ClipIsPixel = true,
                ClipEvenOdd = _clipEvenOdd,
                EvenOdd = evenOdd,
                Stroke = new StrokeOptions(paint.StrokeWidth * strokeScale, rasterPaint, dash, paint.PathEffect?.Phase ?? 0, cap, join)
            });
        }
    }

    public void DrawRect(SKRect rect, SKPaint paint)
    {
        // 复用画布级临时路径：DrawRect 是高频调用，逐次 new SKPath 产生大量短命对象
        var path = _rectScratch;
        path.Reset();
        path.FillType = SKPathFillType.Winding;
        path.MoveTo(rect.Left, rect.Top);
        path.LineTo(rect.Right, rect.Top);
        path.LineTo(rect.Right, rect.Bottom);
        path.LineTo(rect.Left, rect.Bottom);
        path.Close();
        DrawPath(path, paint);
    }

    public void DrawBitmap(SKBitmap? bitmap, SKRect dest, SKPaint? paint = null)
    {
        if (bitmap is null) return;
        DrawImageCore(bitmap.Inner, dest, paint, flipY: false);
    }

    public void DrawBitmap(SKBitmap bitmap, float x, float y, SKPaint? paint = null)
        => DrawImageCore(bitmap.Inner, new SKRect(x, y, x + bitmap.Width, y + bitmap.Height), paint, flipY: false);

    public void DrawBitmap(SKBitmap bitmap, SKPoint p, SKPaint? paint = null)
        => DrawBitmap(bitmap, p.X, p.Y, paint);

    public void DrawImage(SKImage image, SKRect dest, SKPaint? paint = null)
        => DrawImageCore(new RasterBitmap(image.Width, image.Height, image.Pixels), dest, paint, flipY: false);

    private void DrawImageCore(RasterBitmap bitmap, SKRect dest, SKPaint? paint, bool flipY)
    {
        double sx = dest.Width / bitmap.Width;
        double sy = dest.Height / bitmap.Height;
        // Skia 语义：dest 矩形位于当前 CTM 的局部坐标系；点变换顺序为
        // bitmap 局部 → dest 单位(Scale) → dest 位置(Translate) → 像素(CTM)。
        // 即 m = CTM · Translate(dest.Left, dest.Top) · Scale(sx, sy)。
        // 旧实现把 Translate 放在 Scale 内层，dest.Left 非零时平移被 sx 放大导致图案飞出画布。
        var m = SKMatrix.Concat(_matrix, SKMatrix.CreateTranslation(dest.Left, dest.Top));
        m = SKMatrix.Concat(m, SKMatrix.CreateScale((float)sx, (float)sy));
        byte alpha = paint?.Color.Alpha ?? 255;
        RasterBitmap image = bitmap;
        if (alpha < 255)
        {
            image = new RasterBitmap(bitmap.Width, bitmap.Height, (byte[])bitmap.Pixels.Clone());
            for (int i = 3; i < image.Pixels.Length; i += 4)
                image.Pixels[i] = (byte)(image.Pixels[i] * alpha / 255);
        }
        // ClipPath 保存的段已是像素坐标，后端按 ClipIsPixel 直接采用，不再乘命令矩阵。
        _commands.Add(new RasterCommand
        {
            Image = SharedBitmap(image),
            Transform = m.ToRaster(),
            Clip = _clip,
            ClipIsPixel = true,
            ClipEvenOdd = _clipEvenOdd,
            Interpolate = paint?.FilterQuality != SKFilterQuality.None
        });
    }

    /// <summary>绘制调用只保存位图引用（生命周期由调用方/缓存持有），避免重复拷贝大图。</summary>
    private static RasterBitmap SharedBitmap(RasterBitmap bmp) => bmp;

    /// <summary>把已累积命令渲染到关联位图（Skia 立即模式语义）。由 SKBitmap 读取像素时按需触发。</summary>
    internal void FlushToTarget()
    {
        if (_target is null || _commands.Count == 0) return;
        long t0 = RenderProfiler.On ? RenderProfiler.Now() : 0;
        var page = ToPage();
        bool direct = page.PixelWidth == _target.Width && page.PixelHeight == _target.Height;
        if (direct)
        {
            // 直写目标缓冲：省去整页 RasterBitmap 分配（200DPI 约 15MB/页）与 Array.Copy。
            // Clear() 已同步填好背景，RenderCore 的 IsBackground 命令也会再清一次，语义等价。
            new ManagedRasterBackend().RenderIntoTarget(page, _target.Inner.Pixels);
        }
        else
        {
            var rendered = new ManagedRasterBackend().Render(page) ?? new RasterBitmap(_width, _height);
            if (rendered.Width == _target.Width && rendered.Height == _target.Height)
                Array.Copy(rendered.Pixels, _target.Inner.Pixels, rendered.Pixels.Length);
        }
        if (RenderProfiler.On)
            RenderProfiler.AddFlush(RenderProfiler.Now() - t0);
        // 一次性提交：清空命令，后续 GetPixel 不再重绘（避免逐像素 O(n²)）。
        _commands.Clear();
    }

    public void DrawText(string text, float x, float y, SKFont font, SKPaint paint)
    {
        var p = new SKPaint
        {
            Color = paint.Color, Style = paint.Style, Typeface = font.Typeface,
            TextSize = font.Size, TextScaleX = font.ScaleX, TextAlign = paint.TextAlign,
            StrokeWidth = paint.StrokeWidth, IsAntialias = paint.IsAntialias
        };
        DrawText(text, x, y, p);
    }

    public void DrawText(string text, float x, float y, SKPaint paint)
    {
        if (string.IsNullOrEmpty(text)) return;
        var font = new SKFont(paint.Typeface, paint.TextSize, paint.TextScaleX, 0);
        var ids = new ushort[text.Length];
        font.GetGlyphs(text, ids);
        var widths = new float[text.Length];
        font.GetGlyphWidths(ids, widths, Span<SKRect>.Empty);
        float penX = x;
        switch (paint.TextAlign)
        {
            case SKTextAlign.Center: penX -= font.MeasureText(text) / 2f; break;
            case SKTextAlign.Right: penX -= font.MeasureText(text); break;
        }
        for (int i = 0; i < ids.Length; i++)
        {
            DrawGlyph(font, ids[i], penX, y, paint);
            penX += widths[i];
        }
    }

    /// <summary>从 blob 的 run 绘制：每个 glyph 按位置或旋转矩阵放置。</summary>
    public void DrawText(SKTextBlob blob, float x, float y, SKPaint paint)
    {
        foreach (var run in blob.Runs)
        {
            for (int i = 0; i < run.GlyphIds.Length && i < run.Positions.Length; i++)
            {
                var p = run.Positions[i];
                if (run.Matrices is not null && i < run.Matrices.Length)
                {
                    var m = run.Matrices[i].ToMatrix();
                    var saved = _matrix;
                    _matrix = SKMatrix.Concat(_matrix, m);
                    // rotation-scale run 的矩阵已含译码平移到目标位置，不能再叠加 p.X/p.Y，
                    // 否则竖排字形坐标被平移两次（实测字距放大到 2em）。
                    DrawGlyph(run.Font, run.GlyphIds[i], 0, 0, paint);
                    _matrix = saved;
                }
                else
                {
                    DrawGlyph(run.Font, run.GlyphIds[i], x + p.X, y + p.Y, paint);
                }
            }
        }
    }

    private void DrawGlyph(SKFont font, ushort gid, float x, float y, SKPaint paint)
    {
        var face = ManagedSkiaFontEngine.GetFace(font.Typeface);
        if (face is null) return;
        var segs = face.GetSizedSegments(gid, font.Size);
        if (segs.Count == 0) return;
        var saved = _matrix;
        // 字形位置逐字不同，按 (segs, matrix) 做全局缓存永不命中且会滞留整页的段副本，
        // 因此字形路径不入缓存，直接变换（纯平移走快速路径，免逐点乘法）。
        var m = SKMatrix.Concat(_matrix, SKMatrix.CreateTranslation(x, y));
        // HScale（font.ScaleX）：字形轮廓在自身原点处横向缩放，推进宽度已在 GetGlyphWidths 中乘过 ScaleX。
        if (font.ScaleX != 1f && font.ScaleX > 0f)
            m = SKMatrix.Concat(m, SKMatrix.CreateScale(font.ScaleX, 1f));
        _matrix = m;
        // SVG 字形复用：同 (FontId, Size, gid) 的局部轮廓只在 <defs> 写一次，
        // 其余位置以 <use transform="matrix(...)"> 引用；仅纯填充/无裁剪/无渐变/无描边时启用。
        if (this is SKSvgCanvas && _clip is null && paint.Style == SKPaintStyle.Fill
            && paint.Shader?.Gradient is null && paint.PathEffect is null)
        {
            var rasterPaint = new RasterPaint(new RasterColor(paint.Color.Red, paint.Color.Green,
                paint.Color.Blue, paint.Color.Alpha));
            // FontId 对系统字体恒为 0，必须带族名；G:/P: 区分 DrawGlyph 与 DrawPath 两条轮廓来源，
            // 避免同字形不同缩放/取整实现互相串用。
            string key = string.Concat("G|", font.Typeface.FamilyName, "|",
                font.Typeface.FontId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "|", font.Size.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                "|", gid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            _commands.Add(new RasterCommand
            {
                Path = segs,
                Paint = rasterPaint,
                Transform = m.ToRaster(),
                GlyphShapeKey = key
            });
        }
        else
        {
            RecordPath(TransformSegments(segs, m), false, paint);
        }
        _matrix = saved;
    }

    public void DrawPicture(SKPicture picture)
    {
        foreach (var cmd in picture.Commands)
            _commands.Add(TransformCommand(cmd, _matrix));
    }

    public void DrawVertices(SKVertexMode mode, SKPoint[] positions, SKColor[] colors, SKPaint paint)
    {
        if (positions.Length < 3) return;
        var verts = new List<RasterMeshVertex>(positions.Length);
        for (int i = 0; i < positions.Length; i++)
        {
            var p = _matrix.MapPoint(positions[i]);
            var c = colors.Length > i ? colors[i] : paint.Color;
            verts.Add(new RasterMeshVertex(new RasterPoint(p.X, p.Y),
                new RasterColor(c.Red, c.Green, c.Blue, c.Alpha)));
        }
        var triangles = new List<RasterMeshTriangle>();
        int step = mode == SKVertexMode.TriangleStrip ? 1 : 3;
        if (mode == SKVertexMode.Triangles)
        {
            for (int i = 0; i + 2 < verts.Count; i += 3)
                triangles.Add(new RasterMeshTriangle(verts[i], verts[i + 1], verts[i + 2]));
        }
        else
        {
            for (int i = 0; i + 2 < verts.Count; i += step)
                triangles.Add(new RasterMeshTriangle(verts[i], verts[i + 1], verts[i + 2]));
        }
        var mesh = new RasterMesh { Triangles = triangles };
        _commands.Add(new RasterCommand
        {
            Paint = new RasterPaint(new RasterColor(255, 255, 255, 255),
                new RasterGradient(RasterGradientKind.Mesh, Array.Empty<RasterStop>(), Mesh: mesh)),
            Clip = _clip,
            ClipIsPixel = true,
            ClipEvenOdd = _clipEvenOdd
        });
    }

    public IReadOnlyList<RasterCommand> SnapshotCommands() => new List<RasterCommand>(_commands);

    public RasterPage ToPage() => new()
    {
        Width = _width, Height = _height, Dpi = 25.4, Commands = _commands
    };

    public RasterBitmap Render() => new ManagedRasterBackend().Render(ToPage()) ?? new RasterBitmap(_width, _height);

    internal static IReadOnlyList<RasterSegment> TransformSegments(IReadOnlyList<RasterSegment> segs, SKMatrix m)
    {
        var result = new RasterSegment[segs.Count];
        // 纯平移（占字形绘制绝大多数）只做加法，避免每点 4 次浮点乘加
        if (m.ScaleX == 1f && m.ScaleY == 1f && m.SkewX == 0f && m.SkewY == 0f)
        {
            double tx = m.TransX, ty = m.TransY;
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                result[i] = new RasterSegment(s.Verb, Shift(s.End), Shift(s.Control1), Shift(s.Control2));
            }
            RasterPoint Shift(RasterPoint p) => new(p.X + tx, p.Y + ty);
            return result;
        }
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            result[i] = new RasterSegment(s.Verb, MP(m, s.End), MP(m, s.Control1), MP(m, s.Control2));
        }
        return result;
    }

    private static RasterPoint MP(SKMatrix m, RasterPoint p)
    {
        var q = m.MapPoint(new SKPoint((float)p.X, (float)p.Y));
        return new RasterPoint(q.X, q.Y);
    }

    /// <summary>把渐变的起止点/圆心按当前矩阵变换到像素坐标（路径点已如此处理）。</summary>
    private static RasterGradient? TransformGradient(RasterGradient? g, SKMatrix m)
    {
        if (g is null || m == SKMatrix.Identity) return g;
        return g with
        {
            Start = MP(m, g.Start),
            End = MP(m, g.End),
            R0 = g.R0 * Math.Max(Math.Abs(m.ScaleX), Math.Abs(m.ScaleY)),
            R1 = g.R1 * Math.Max(Math.Abs(m.ScaleX), Math.Abs(m.ScaleY))
        };
    }

    private static RasterCommand TransformCommand(RasterCommand cmd, SKMatrix m)
    {
        if (cmd.Image is not null)
            return cmd with { Transform = m.ToRaster().Concat(cmd.Transform), Clip = cmd.Clip is null ? null : TransformSegments(cmd.Clip, m) };
        return cmd with
        {
            Path = cmd.Path is null ? null : TransformSegments(cmd.Path, m),
            Clip = cmd.Clip is null ? null : TransformSegments(cmd.Clip, m),
            Paint = cmd.Paint with { Gradient = TransformGradient(cmd.Paint.Gradient, m) },
            Stroke = cmd.Stroke?.Paint is null ? cmd.Stroke : cmd.Stroke with
            {
                Paint = cmd.Stroke.Paint with { Gradient = TransformGradient(cmd.Stroke.Paint.Gradient, m) }
            }
        };
    }

    public virtual void Dispose()
    {
        if (_target is not null)
        {
            FlushToTarget();
            _target.DetachCanvas(this);
        }
        GC.SuppressFinalize(this);
    }
}
