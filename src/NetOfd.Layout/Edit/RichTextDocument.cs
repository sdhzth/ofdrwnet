using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NetOfd.Font;
using NetOfd.Font.Managed;
using NetOfd.Layout.Element;

namespace NetOfd.Layout.Edit;

/// <summary>
/// 富文本文档（run/段落模型），对应 Go <c>ofdgo_rich_text.go</c> 的 <c>RichText</c>。
/// <para>
/// 以 <see cref="Paragraph"/> + <see cref="Span"/> 作为底层样式载体（与 <c>OFDDoc</c> 渲染管线同源），
/// 提供 run 级增删改、样式套用、正则/字面替换与按宽度重排；
/// 重排时可注入 <see cref="SfntFont"/> 借助自研 <see cref="HarfbuzzShaper"/> 计算真实字形推进宽度，
/// 未提供字体时按字号 × 字符数估算（CJK=1em，ASCII=0.5em）。
/// </para>
/// </summary>
public sealed class RichTextDocument
{
    private readonly List<Paragraph> _paragraphs = new();

    /// <summary>段落列表（可空文档）。</summary>
    public IReadOnlyList<Paragraph> Paragraphs => _paragraphs;

    /// <summary>默认字体大小（磅值）。</summary>
    public double DefaultFontSize { get; set; } = 9.0;

    /// <summary>默认字体。</summary>
    public OFDFont DefaultFont { get; set; } = new OFDFont(FontName.SimSun);

    /// <summary>段落默认行距（mm）。</summary>
    public double DefaultLineSpace { get; set; } = 0;

    /// <summary>按字符数获取全文本（段落间以 \n 分隔）。</summary>
    public string PlainText => string.Join("\n", _paragraphs.Select(Flatten));

    /// <summary>创建空文档。</summary>
    public RichTextDocument() { }

    /// <summary>以纯文本初始化（按 \n 拆段）。</summary>
    public RichTextDocument(string text)
    {
        if (string.IsNullOrEmpty(text)) { _paragraphs.Add(new Paragraph()); return; }
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            _paragraphs.Add(new Paragraph(line) { DefaultFontSize = DefaultFontSize, DefaultFont = DefaultFont });
    }

    private static string Flatten(Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var s in p.Spans)
        {
            if (s.IsLineBreak) sb.Append('\n');
            else sb.Append(s.Content);
        }
        return sb.ToString();
    }

    // ── 段落 CRUD ────────────────────────────────────────────

    /// <summary>在末尾添加段落，返回其索引（0 起）。</summary>
    public int AddParagraph(string text = "")
    {
        var p = new Paragraph { DefaultFontSize = DefaultFontSize, DefaultFont = DefaultFont, LineSpace = DefaultLineSpace };
        if (text.Length > 0) p.AddText(text);
        _paragraphs.Add(p);
        return _paragraphs.Count - 1;
    }

    /// <summary>在 <paramref name="index"/> 处插入段落。</summary>
    public RichTextDocument InsertParagraph(int index, string text = "")
    {
        if (index < 0 || index > _paragraphs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var p = new Paragraph { DefaultFontSize = DefaultFontSize, DefaultFont = DefaultFont, LineSpace = DefaultLineSpace };
        if (text.Length > 0) p.AddText(text);
        _paragraphs.Insert(index, p);
        return this;
    }

    /// <summary>删除指定段落。</summary>
    public RichTextDocument RemoveParagraph(int index)
    {
        if (index < 0 || index >= _paragraphs.Count) throw new ArgumentOutOfRangeException(nameof(index));
        _paragraphs.RemoveAt(index);
        return this;
    }

    // ── Run 级编辑 ──────────────────────────────────────────

    /// <summary>向指定段落追加一个带样式的 run，返回该 Span。</summary>
    public Span AddRun(int paragraphIndex, string text, Action<Span>? configure = null)
    {
        var p = GetParagraph(paragraphIndex);
        var span = new Span(text);
        configure?.Invoke(span);
        p.Add(span);
        return span;
    }

    /// <summary>在指定段落的 run 索引处插入 run。</summary>
    public RichTextDocument InsertRun(int paragraphIndex, int runIndex, string text, Action<Span>? configure = null)
    {
        var p = GetParagraph(paragraphIndex);
        if (runIndex < 0 || runIndex > p.Spans.Count) throw new ArgumentOutOfRangeException(nameof(runIndex));
        var span = new Span(text);
        configure?.Invoke(span);
        InsertSpan(p, runIndex, span);
        return this;
    }

    /// <summary>删除指定段落的某个 run。</summary>
    public RichTextDocument RemoveRun(int paragraphIndex, int runIndex)
    {
        var p = GetParagraph(paragraphIndex);
        if (runIndex < 0 || runIndex >= p.Spans.Count) throw new ArgumentOutOfRangeException(nameof(runIndex));
        RemoveSpan(p, runIndex);
        return this;
    }

    /// <summary>对指定段落的某个 run 套用样式。</summary>
    public RichTextDocument ApplyFormat(int paragraphIndex, int runIndex, Action<Span> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var p = GetParagraph(paragraphIndex);
        if (runIndex < 0 || runIndex >= p.Spans.Count) throw new ArgumentOutOfRangeException(nameof(runIndex));
        configure(GetSpan(p, runIndex));
        return this;
    }

    /// <summary>全文替换（跨 run 边界时合并到首个命中 run，保留该 run 样式）。返回替换次数。</summary>
    public int ReplaceText(string oldValue, string newValue, StringComparison comparison = StringComparison.Ordinal)
    {
        if (string.IsNullOrEmpty(oldValue)) throw new ArgumentException("oldValue 不能为空", nameof(oldValue));
        int count = 0;
        for (int pi = 0; pi < _paragraphs.Count; pi++)
        {
            var p = _paragraphs[pi];
            for (int ri = 0; ri < p.Spans.Count; ri++)
            {
                var span = GetSpan(p, ri);
                if (span.IsLineBreak || span.Content is null) continue;
                int idx;
                while ((idx = span.Content.IndexOf(oldValue, comparison)) >= 0)
                {
                    span.Content = span.Content.Remove(idx, oldValue.Length).Insert(idx, newValue);
                    count++;
                    if (newValue.Length == 0 || oldValue.Length == 0) break;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// 按最大宽度（mm）重排为新的段落列表；每个 run 按字形宽度拆分为多行，
    /// 保留 run 样式，返回重排后的段落数。若 <paramref name="maxWidthMm"/> ≤ 0 则按原段落返回 0 变更。
    /// </summary>
    /// <param name="maxWidthMm">行最大宽度（mm）</param>
    /// <param name="shapingFont">可选：用于真实字形推进宽度计算的字体（自研 HarfbuzzShaper）</param>
    public int Reflow(double maxWidthMm, SfntFont? shapingFont = null)
    {
        if (double.IsNaN(maxWidthMm) || maxWidthMm <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxWidthMm));
        var result = new List<Paragraph>();
        foreach (var p in _paragraphs)
        {
            double currentWidth = 0;
            var line = NewLine(p);
            foreach (var span in p.Spans)
            {
                if (span.IsLineBreak)
                {
                    result.Add(line);
                    line = NewLine(p);
                    currentWidth = 0;
                    continue;
                }
                var text = span.Content ?? string.Empty;
                var start = 0;
                while (start < text.Length)
                {
                    // 二分找当前行可容纳的最长字符前缀
                    int lo = 1, hi = text.Length - start, take = 0;
                    while (lo <= hi)
                    {
                        int mid = lo + (hi - lo) / 2;
                        double w = MeasureRun(span, text.Substring(start, mid), shapingFont);
                        if (currentWidth + w <= maxWidthMm + 1e-6) { take = mid; lo = mid + 1; }
                        else hi = mid - 1;
                    }
                    if (take == 0) // 单字符已超宽：仍放入以免死循环/丢字
                        take = char.IsHighSurrogate(text[start]) && start + 1 < text.Length ? 2 : 1;
                    var piece = CloneSpan(span, text.Substring(start, take));
                    AddSpan(line, piece);
                    currentWidth += MeasureRun(span, piece.Content!, shapingFont);
                    start += take;
                    if (start < text.Length)
                    {
                        result.Add(line);
                        line = NewLine(p);
                        currentWidth = 0;
                    }
                }
            }
            result.Add(line);
        }
        _paragraphs.Clear();
        _paragraphs.AddRange(result);
        return result.Count;
    }

    /// <summary>对齐指定段落文本（Left/Center/Right/Justify 写入段落属性）。</summary>
    public RichTextDocument AlignParagraph(int paragraphIndex, TextAlign align)
    {
        GetParagraph(paragraphIndex).TextAlign = align;
        return this;
    }

    /// <summary>返回所有段落的渲染快照（深拷贝 Paragraph/Span，避免后续编辑影响已生成页面）。</summary>
    public IReadOnlyList<Paragraph> BuildParagraphs()
        => _paragraphs.Select(p =>
        {
            var copy = new Paragraph
            {
                DefaultFont = p.DefaultFont,
                DefaultFontSize = p.DefaultFontSize,
                LineSpace = p.LineSpace,
                FirstLineIndent = p.FirstLineIndent,
                FirstLineIndentWidth = p.FirstLineIndentWidth,
                TextAlign = p.TextAlign,
                Width = p.Width,
                Height = p.Height
            };
            foreach (var s in p.Spans) AddSpan(copy, CloneSpan(s, s.Content));
            return copy;
        }).ToList();

    // ── 内部 ────────────────────────────────────────────────

    private Paragraph GetParagraph(int index)
        => index >= 0 && index < _paragraphs.Count ? _paragraphs[index]
            : throw new ArgumentOutOfRangeException(nameof(index));

    private static Span GetSpan(Paragraph p, int index) => p.Spans.ElementAt(index);

    private static void InsertSpan(Paragraph p, int index, Span span)
    {
        var list = (List<Span>)p.Spans;
        list.Insert(index, span);
    }

    private static void RemoveSpan(Paragraph p, int index)
    {
        var list = (List<Span>)p.Spans;
        list.RemoveAt(index);
    }

    private static void AddSpan(Paragraph p, Span span) => ((List<Span>)p.Spans).Add(span);

    private static Paragraph NewLine(Paragraph src) => new()
    {
        DefaultFont = src.DefaultFont,
        DefaultFontSize = src.DefaultFontSize,
        LineSpace = src.LineSpace,
        FirstLineIndent = src.FirstLineIndent,
        FirstLineIndentWidth = src.FirstLineIndentWidth,
        TextAlign = src.TextAlign,
        Width = src.Width,
        Height = src.Height
    };

    private static Span CloneSpan(Span src, string? content) => new()
    {
        Content = content,
        Font = src.Font,
        FontSize = src.FontSize,
        Bold = src.Bold,
        Italic = src.Italic,
        Underline = src.Underline,
        UnderlineOffset = src.UnderlineOffset,
        UnderlineWidth = src.UnderlineWidth,
        Weight = src.Weight,
        StrikeThrough = src.StrikeThrough,
        LetterSpacing = src.LetterSpacing,
        Color = src.Color,
        Fill = src.Fill,
        Stroke = src.Stroke
    };

    private static double MeasureRun(Span span, string text, SfntFont? font)
    {
        double fontSizePt = span.FontSize > 0 ? span.FontSize : 9.0;
        // pt → mm（ParagraphRender 采用 ×25.4/72 换算）
        double emMm = fontSizePt * 25.4 / 72.0;
        double letter = span.LetterSpacing;
        if (font is not null)
        {
            var shaped = HarfbuzzShaper.Shape(font, text);
            double total = 0;
            foreach (var g in shaped.Glyphs)
                total += (double)g.XAdvance / Math.Max(1, (int)font.UnitsPerEm) * emMm + letter;
            return total;
        }
        double w = 0;
        foreach (var ch in text)
            w += (IsWide(ch) ? 1.0 : 0.5) * emMm + letter;
        return w;
    }

    /// <summary>
    /// 将 <see cref="Paragraph"/> 作为 <see cref="NetOfd.Layout.Element.Canvas.IDrawer"/> 绘制到已有页的绝对 mm 坐标系
    /// （供 <c>OfdEditSession.AddRichText/ReplaceRichText</c> 使用）。
    /// </summary>
    public sealed class ParagraphDrawer : NetOfd.Layout.Element.Canvas.IDrawer
    {
        private readonly Paragraph _paragraph;
        private readonly double _originX;
        private readonly double _originY;

        /// <summary>以段落自身位置为原点构造绘制器。</summary>
        public ParagraphDrawer(Paragraph paragraph)
            : this(paragraph, paragraph.X ?? 0, paragraph.Y ?? 0) { }

        /// <summary>以指定绝对 mm 原点构造绘制器。</summary>
        public ParagraphDrawer(Paragraph paragraph, double originX, double originY)
        {
            _paragraph = paragraph ?? throw new ArgumentNullException(nameof(paragraph));
            _originX = originX;
            _originY = originY;
        }

        /// <inheritdoc/>
        public void Draw(NetOfd.Layout.Element.Canvas.DrawContext ctx)
        {
            double x = _originX, y = _originY;
            double defaultPt = _paragraph.DefaultFontSize > 0 ? _paragraph.DefaultFontSize : 9.0;
            string defaultFamily = _paragraph.DefaultFont?.FamilyName ?? "SimSun";
            foreach (var span in _paragraph.Spans)
            {
                if (span.IsLineBreak)
                {
                    x = _originX;
                    y += (span.FontSize > 0 ? span.FontSize : defaultPt) * 25.4 / 72.0 * 1.2
                         + Math.Max(0, _paragraph.LineSpace);
                    continue;
                }
                var text = span.Content;
                if (string.IsNullOrEmpty(text)) continue;
                double pt = span.FontSize > 0 ? span.FontSize : defaultPt;
                double emMm = pt * 25.4 / 72.0;
                string family = span.Font?.FamilyName ?? defaultFamily;
                string bold = span.Bold || (span.Weight ?? 400) >= 600 ? " Bold" : "";
                string italic = span.Italic ? " Italic" : "";
                ctx.Font = $"{emMm.ToString(System.Globalization.CultureInfo.InvariantCulture)}mm {family}{bold}{italic}";
                ctx.FillStyle = span.Color is null ? "#000000" : (object)span.Color;
                ctx.FillText(text, x, y);
                // 简单按字符宽度推进（CJK=1em，ASCII=0.5em），与 RichTextDocument.Reflow 估算一致
                double w = 0;
                foreach (var ch in text) w += (IsWide(ch) ? 1.0 : 0.5) * emMm + span.LetterSpacing;
                x += w;
            }
        }
    }

    private static bool IsWide(char c)
        => c >= 0x2E80 && c <= 0x9FFF || c >= 0xAC00 && c <= 0xD7AF ||
           c >= 0xF900 && c <= 0xFAFF || c >= 0xFE30 && c <= 0xFE4F ||
           c >= 0xFF00 && c <= 0xFF60 || c >= 0xFFE0 && c <= 0xFFE6;
}
