using System.Text;

namespace NetOfd.Font.Managed;

/// <summary>
/// 纯托管字体宽度度量：cmap(字符→GID) + hhea/hmtx(推进宽度)。
/// 完全不依赖 SkiaSharp / System.Drawing / 平台字体 API，Windows/Linux/macOS 结果一致。
/// <para>
/// 与 OFDFont 原有的 Skia 度量一致性：原实现用 <c>SKPaint.MeasureText</c> 在 TextSize=1000 下
/// 测量单字符，返回的正是该字符在 unitsPerEm 坐标系下的 advance（含字距调整为零的单字符场景），
/// 因此 <c>hmtx.advance / unitsPerEm</c> 与之一一对应。
/// </para>
/// </summary>
public sealed class FontMetrics
{
    private readonly SfntFont _font;
    private readonly CmapTable _cmap;
    private readonly int _numberOfHMetrics;
    private readonly int _hmtxOffset;
    private readonly int _hmtxLength;

    private FontMetrics(SfntFont font, CmapTable cmap, int numberOfHMetrics,
        int hmtxOffset, int hmtxLength)
    {
        _font = font;
        _cmap = cmap;
        _numberOfHMetrics = numberOfHMetrics;
        _hmtxOffset = hmtxOffset;
        _hmtxLength = hmtxLength;
    }

    /// <summary>从已解析的 sfnt 字体创建度量器；cmap/hhea/hmtx 缺失时返回 null。</summary>
    public static FontMetrics? TryCreate(SfntFont font)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (!font.Has("cmap") || !font.Has("hhea") || !font.Has("hmtx")) return null;
        var (hheaData, hheaOff, _) = font.Table("hhea");
        // hhea.numberOfHMetrics 位于表起点 +34
        if (hheaOff + 36 > hheaData.Length) return null;
        int n = SfntFont.U16(hheaData, hheaOff + 34);
        if (n <= 0) return null;
        var (hmtxData, hmtxOff, hmtxLen) = font.Table("hmtx");
        return new FontMetrics(font, CmapTable.Parse(font), n, hmtxOff, hmtxLen);
    }

    /// <summary>返回字符相对于字体大小的推进宽度比例（0~1，1em=1.0）；缺字回退 0.5。</summary>
    public double GetAdvanceRatio(char c)
    {
        ushort gid = _cmap.GlyphIndex(c);
        if (gid == 0) return 0.5;
        int advance = GetAdvance(gid);
        if (advance <= 0) return 0.5;
        return advance / (double)_font.UnitsPerEm;
    }

    /// <summary>返回 GID 的 advance（font units）；hmtx 短表按最后一项填充。</summary>
    private int GetAdvance(ushort gid)
    {
        if (gid >= _font.NumGlyphs) return 0;
        var (data, _, _) = _font.Table("hmtx");
        int index = gid < _numberOfHMetrics ? gid : _numberOfHMetrics - 1;
        int p = _hmtxOffset + index * 4;
        if (p + 2 > _hmtxOffset + _hmtxLength || p + 2 > data.Length) return 0;
        return SfntFont.U16(data, p);
    }

    /// <summary>测量字符串总推进宽度比例（em）。</summary>
    public double MeasureRatio(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double sum = 0;
        foreach (char c in text) sum += GetAdvanceRatio(c);
        return sum;
    }
}
