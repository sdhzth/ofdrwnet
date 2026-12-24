using NetOfd.PdfWriter;

namespace NetOfd.Converter;

/// <summary>
/// 自研 PDF 引擎与 OFD 渲染器之间的桥梁。
/// <para>
/// 坐标口径：OFD 对象空间（mm，Y 轴向下）→ PDF 页面空间（pt，Y 轴向上）。
/// 不做全局 cm 翻转（那会导致文字上下颠倒），而是把每个字形/路径点通过
/// <see cref="ToPdf"/> 转成 PDF 绝对坐标，字形矩阵保持正立。
/// </para>
/// <para>
/// 维护一份 2×3 变换矩阵（OFD 空间 mm），对应原 XGraphics 的
/// Save/Restore + ScaleTransform(PPM) + TranslateTransform(Boundary) + CTM。
/// </para>
/// </summary>
public sealed class NativePdfCanvas
{
    private readonly double _pageHeightPt;
    private readonly double _ppm;

    public PdfContentStream Content { get; }
    public PdfFontManager Fonts { get; }
    public PdfDocument Document { get; }
    public PdfPage Page { get; }
    public double PPM => _ppm;
    public double PageHeightPt => _pageHeightPt;

    /// <summary>当前 2×3 仿射矩阵（OFD 空间，mm）。a b c d e f。</summary>
    private double[] _m = { 1, 0, 0, 1, 0, 0 };
    private readonly Stack<double[]> _stack = new();

    public NativePdfCanvas(PdfDocument document, PdfPage page, PdfFontManager fonts,
        double pageHeightPt, double ppm,
        Dictionary<string, (PdfReference Reference, string Name)>? imageCache = null)
    {
        Document = document;
        Page = page;
        Fonts = fonts;
        _pageHeightPt = pageHeightPt;
        _ppm = ppm;
        Content = new PdfContentStream();
        ImageCache = imageCache ?? new();
    }

    public void Save() { _stack.Push((double[])_m.Clone()); Content.Save(); }
    public void Restore() { if (_stack.Count > 0) _m = _stack.Pop(); Content.Restore(); }

    public void Translate(double tx, double ty) => _m = Mul(_m, 1, 0, 0, 1, tx, ty);
    public void Scale(double sx, double sy) => _m = Mul(_m, sx, 0, 0, sy, 0, 0);
    public void Concat(double a, double b, double c, double d, double e, double f) => _m = Mul(_m, a, b, c, d, e, f);
    public void Rotate(double degrees)
    {
        double r = degrees * Math.PI / 180.0;
        Concat(Math.Cos(r), Math.Sin(r), -Math.Sin(r), Math.Cos(r), 0, 0);
    }

    /// <summary>OFD 对象空间点 → PDF 页面坐标（pt）。</summary>
    public (double x, double y) ToPdf(double x, double y)
    {
        double ox = _m[0] * x + _m[2] * y + _m[4];
        double oy = _m[1] * x + _m[3] * y + _m[5];
        return (ox * _ppm, _pageHeightPt - oy * _ppm);
    }

    /// <summary>
    /// 取当前矩阵线性部分在 PDF 空间的等效旋转角（度）。
    /// 用于文字方向：OFD 的 CTM 旋转经 Y 翻转后取反。
    /// </summary>
    public double GetPdfRotationDegrees()
    {
        // OFD CTM 线性 (a b c d)；PDF 中 Y 翻转 → (a, -b, -c, d)
        double a = _m[0], b = -_m[1];
        return Math.Atan2(b, a) * 180.0 / Math.PI;
    }

    /// <summary>当前矩阵的等效缩放（用于字号）。</summary>
    public double GetScale()
    {
        double sx = Math.Sqrt(_m[0] * _m[0] + _m[1] * _m[1]);
        double sy = Math.Sqrt(_m[2] * _m[2] + _m[3] * _m[3]);
        return Math.Max(sx, sy);
    }

    /// <summary>
    /// result = this · right（列向量约定：right 的 e/f 是绝对平移，不被 left 的线性部分缩放）。
    /// OFD 的 CTM 按列向量约定作用于对象坐标，故平移项直接累加。
    /// </summary>
    private static double[] Mul(double[] l, double a, double b, double c, double d, double e, double f)
    {
        return new double[]
        {
            l[0] * a + l[2] * b,
            l[1] * a + l[3] * b,
            l[0] * c + l[2] * d,
            l[1] * c + l[3] * d,
            l[0] * e + l[2] * f + l[4],
            l[1] * e + l[3] * f + l[5]
        };
    }

    /// <summary>文档级图像 XObject 缓存：相同字节的图像跨页复用同一个 PDF 对象。</summary>
    public Dictionary<string, (PdfReference Reference, string Name)> ImageCache { get; }

    /// <summary>
    /// 导出前并行预编码的图像缓存（原图字节 SHA256 → JPEG）。命中可跳过串行 decode+encode。
    /// 为 null 时走传统逐图处理路径。
    /// </summary>
    internal Dictionary<string, PreEncodedImage>? PreEncodedImages { get; set; }

    // ── 页面级资源登记（ExtGState / Pattern）────────────────────────

    private readonly Dictionary<string, string> _pageResCache = new();
    private int _resCounter;

    /// <summary>
    /// 向当前页登记一个资源字典对象并返回资源名（GS0 / P0…）。
    /// <para>按 <paramref name="dedupKey"/> 去重：同页内相同键复用同一资源。</para>
    /// </summary>
    public string AddPageResource(string category, PdfDictionary dict, string dedupKey)
    {
        if (_pageResCache.TryGetValue(category + "|" + dedupKey, out var cached)) return cached;
        string name = category switch
        {
            "ExtGState" => $"GS{_resCounter++}",
            _ => $"P{_resCounter++}",
        };
        Page.AddResource(category, name, Document.Add(dict));
        _pageResCache[category + "|" + dedupKey] = name;
        return name;
    }

    /// <summary>
    /// 设置当前不透明度（0~1）：登记 ExtGState（/CA /ca 同值）并写入 gs 指令。
    /// ≥0.999 视为不透明，不写 ca/CA（对齐 Java ofdrw 2.5.x「未声明不透明」语义，
    /// 避免把「未设置」当成显式透明而引入半透明渲染开销）。
    /// </summary>
    public void SetAlpha(double alpha) => SetGraphicsState(alpha, null);

    /// <summary>
    /// P1-P7：设置混合模式（ExtGState /BM）。Normal 为 PDF 缺省，无需写出。
    /// </summary>
    public void SetBlendMode(string pdfBlendName) => SetGraphicsState(1.0, pdfBlendName);

    /// <summary>
    /// P1-P7：设置不透明度与混合模式到同一 ExtGState（避免同一图元写两次 gs 导致后者覆盖前者）。
    /// <para>alpha ≥ 0.999 且 blend 为 Normal/空时整体不写（保持旧行为）。</para>
    /// </summary>
    /// <param name="alpha">不透明度 0~1；≥0.999 视为不透明。</param>
    /// <param name="blendName">PDF /BM 名称；null / Normal 表示不写。</param>
    public void SetGraphicsState(double alpha, string? blendName)
    {
        alpha = Math.Clamp(alpha, 0.0, 1.0);
        bool hasAlpha = alpha < 0.999;
        bool hasBlend = !string.IsNullOrEmpty(blendName)
            && !blendName.Equals(OfdBlendMode.Normal, StringComparison.OrdinalIgnoreCase);
        if (!hasAlpha && !hasBlend) return;

        // 量化到 1/1000 去重，避免 ExtGState 对象爆炸
        string key = "alpha:" + (hasAlpha ? Math.Round(alpha, 3).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) : "-")
            + "|bm:" + (hasBlend ? blendName : "-");
        var dict = new PdfDictionary().Set("Type", "ExtGState");
        if (hasAlpha) dict.Set("CA", alpha).Set("ca", alpha);
        if (hasBlend) dict.Set("BM", blendName!);
        string name = AddPageResource("ExtGState", dict, key);
        Content.SetAlpha(name);
    }

    /// <summary>
    /// 登记一个渐变底纹 Pattern（PatternType 2 = Shading Pattern），返回资源名。
    /// <para>Coords 已由调用方经 <see cref="ToPdf"/> 换算为页面绝对坐标（pt），
    /// 与「图案坐标系 = 绘制时的用户空间」一致。</para>
    /// </summary>
    public string RegisterShadingPattern(PdfDictionary shading, string dedupKey)
    {
        var pattern = new PdfDictionary()
            .Set("Type", "Pattern")
            .Set("PatternType", 2)
            .Set("Shading", shading);
        return AddPageResource("Pattern", pattern, dedupKey);
    }

    /// <summary>
    /// P1-P8：登记一个以流对象形式存在的 Shading（Type 4 Gouraud 等），返回 Pattern 资源名。
    /// </summary>
    public string RegisterShadingPattern(PdfReference shadingStreamRef, string dedupKey)
    {
        string cacheKey = "Pattern|" + dedupKey;
        if (_pageResCache.TryGetValue(cacheKey, out var cached)) return cached;
        string name = $"P{_resCounter++}";
        var pattern = new PdfDictionary()
            .Set("Type", "Pattern")
            .Set("PatternType", 2)
            .Set("Shading", shadingStreamRef);
        var reference = Document.Add(pattern);
        Page.AddResource("Pattern", name, reference);
        _pageResCache[cacheKey] = name;
        return name;
    }

    /// <summary>
    /// P1-P5：登记一个 Tiling Pattern（PatternType 1，本身是一个带 Pattern 字典的流对象），返回资源名。
    /// <para>与渐变 Pattern 登记共用 P{_resCounter++} 命名与去重缓存，不冲突。</para>
    /// </summary>
    public string RegisterTilingPattern(PdfReference streamRef, string dedupKey)
    {
        string cacheKey = "Pattern|" + dedupKey;
        if (_pageResCache.TryGetValue(cacheKey, out var cached)) return cached;
        string name = $"P{_resCounter++}";
        Page.AddResource("Pattern", name, streamRef);
        _pageResCache[cacheKey] = name;
        return name;
    }

    public byte[] ToBytes() => Content.ToBytes();
}
