using System.Globalization;
using System.Linq;
using System.Text;

namespace NetOfd.PdfWriter;

/// <summary>
/// PDF 内容流构造器。生成 BT/Tf/Tm/Tj 文本指令、路径指令、XObject 绘制与图形状态。
/// <para>坐标口径：调用方给出 PDF 页面坐标（pt，原点左下、Y 轴向上）。</para>
/// </summary>
public sealed class PdfContentStream
{
    private readonly StringBuilder _sb = new();
    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private void Emit(string s) => _sb.Append(s).Append('\n');

    /// <summary>保存图形状态 q。</summary>
    public PdfContentStream Save() { Emit("q"); return this; }
    /// <summary>恢复图形状态 Q。</summary>
    public PdfContentStream Restore() { Emit("Q"); return this; }

    /// <summary>设置透明度（需 ExtGState 资源，调用方先登记）。</summary>
    public PdfContentStream SetAlpha(string gsName) { Emit($"/{gsName} gs"); return this; }

    /// <summary>设置非描边色（RGB 0~1）。</summary>
    public PdfContentStream SetFillColor(double r, double g, double b) { Emit($"{N(r)} {N(g)} {N(b)} rg"); return this; }
    /// <summary>设置描边色（RGB 0~1）。</summary>
    public PdfContentStream SetStrokeColor(double r, double g, double b) { Emit($"{N(r)} {N(g)} {N(b)} RG"); return this; }

    /// <summary>
    /// 设置填充色为图案（渐变底纹）：/Pattern cs + /Name scn。
    /// 资源须先经 <c>Page.AddResource("Pattern", …)</c> 登记。
    /// </summary>
    public PdfContentStream SetPatternFillColor(string resourceName)
    {
        Emit("/Pattern cs");
        Emit($"/{resourceName} scn");
        return this;
    }

    /// <summary>设置线宽。</summary>
    public PdfContentStream SetLineWidth(double w) { Emit($"{N(w)} w"); return this; }

    /// <summary>设置线条端点 / 连接样式：1=圆头圆角，2=方头斜接。</summary>
    public PdfContentStream SetLineCap(int cap) { Emit($"{cap} J"); return this; }
    public PdfContentStream SetLineJoin(int join) { Emit($"{join} j"); return this; }

    /// <summary>
    /// 拼接变换矩阵：cm a b c d e f。调用方传 PDF 坐标系（Y 向上）的 6 参数。
    /// </summary>
    public PdfContentStream Concat(double a, double b, double c, double d, double e, double f)
    {
        Emit($"{N(a)} {N(b)} {N(c)} {N(d)} {N(e)} {N(f)} cm");
        return this;
    }

    // ── 文本 ────────────────────────────────────────────────────────────

    /// <summary>开始文本对象。</summary>
    public PdfContentStream BeginText() { Emit("BT"); return this; }
    /// <summary>结束文本对象。</summary>
    public PdfContentStream EndText() { Emit("ET"); return this; }

    /// <summary>设置字体和字号：/F1 12 Tf。</summary>
    public PdfContentStream SetFont(string resourceName, double size)
    {
        Emit($"/{resourceName} {N(size)} Tf");
        return this;
    }

    /// <summary>设置文本矩阵：a b c d e f Tm（字形原点绝对定位）。</summary>
    public PdfContentStream SetTextMatrix(double a, double b, double c, double d, double e, double f)
    {
        Emit($"{N(a)} {N(b)} {N(c)} {N(d)} {N(e)} {N(f)} Tm");
        return this;
    }

    /// <summary>绘制 CID 文本串（2 字节）：&lt;XXXX&gt; Tj。</summary>
    public PdfContentStream ShowCids(IEnumerable<int> cids)
    {
        var sb = new StringBuilder("<");
        foreach (int cid in cids) sb.Append(((cid >> 8) & 0xFF).ToString("X2")).Append((cid & 0xFF).ToString("X2"));
        sb.Append("> Tj");
        Emit(sb.ToString());
        return this;
    }

    /// <summary>用 TJ 数组绘制文本并施加字距修正（单位 1/1000 em）。</summary>
    public PdfContentStream ShowCidsWithAdjustments(IEnumerable<(int cid, double adjust1000)> runs)
    {
        var sb = new StringBuilder("[");
        bool first = true;
        foreach (var (cid, adjust) in runs)
        {
            if (!first) sb.Append(' ');
            first = false;
            sb.Append('<').Append(((cid >> 8) & 0xFF).ToString("X2")).Append((cid & 0xFF).ToString("X2")).Append('>');
            if (Math.Abs(adjust) > 0.01) sb.Append(N(-adjust)); // TJ 正数使字距缩小
        }
        sb.Append("] TJ");
        Emit(sb.ToString());
        return this;
    }

    /// <summary>设置文本渲染模式：0=填充，1=描边，2=填充+描边（模拟粗体）。</summary>
    public PdfContentStream SetTextRenderingMode(int mode) { Emit($"{mode} Tr"); return this; }

    // ── 路径 ────────────────────────────────────────────────────────────

    public PdfContentStream MoveTo(double x, double y) { Emit($"{N(x)} {N(y)} m"); return this; }
    public PdfContentStream LineTo(double x, double y) { Emit($"{N(x)} {N(y)} l"); return this; }
    public PdfContentStream CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    { Emit($"{N(x1)} {N(y1)} {N(x2)} {N(y2)} {N(x3)} {N(y3)} c"); return this; }
    public PdfContentStream ClosePath() { Emit("h"); return this; }
    public PdfContentStream Fill() { Emit("f"); return this; }
    public PdfContentStream FillEvenOdd() { Emit("f*"); return this; }
    public PdfContentStream Stroke() { Emit("S"); return this; }
    public PdfContentStream FillAndStroke() { Emit("B"); return this; }
    /// <summary>填充+描边（奇偶规则）：B*。</summary>
    public PdfContentStream FillAndStrokeEvenOdd() { Emit("B*"); return this; }
    /// <summary>斜接限制：MiterLimit（默认 10）。</summary>
    public PdfContentStream SetMiterLimit(double limit) { Emit($"{N(limit)} M"); return this; }
    /// <summary>
    /// 虚线样式：[array] phase d。array 为空表示复位为实线（避免继承上一图元虚线）。
    /// </summary>
    public PdfContentStream SetLineDashPattern(IReadOnlyList<double> array, double phase)
    {
        if (array is null || array.Count == 0) Emit($"[] {N(phase)} d");
        else Emit($"[{string.Join(" ", array.Select(v => N(v)))}] {N(phase)} d");
        return this;
    }

    /// <summary>绘制矩形：x y w h re。</summary>
    public PdfContentStream Rectangle(double x, double y, double w, double h)
    { Emit($"{N(x)} {N(y)} {N(w)} {N(h)} re"); return this; }

    // ── 图像 ────────────────────────────────────────────────────────────

    /// <summary>绘制 XObject：/Im1 Do。</summary>
    public PdfContentStream DrawXObject(string resourceName) { Emit($"/{resourceName} Do"); return this; }

    /// <summary>裁剪路径（非零环绕规则）。</summary>
    public PdfContentStream Clip() { Emit("W n"); return this; }
    /// <summary>裁剪路径（奇偶环绕规则）。</summary>
    public PdfContentStream ClipEvenOdd() { Emit("W* n"); return this; }

    public byte[] ToBytes() => Encoding.ASCII.GetBytes(_sb.ToString());
}
