namespace NetOfd.Emr;

/// <summary>
/// OCR 文本框（坐标以源图像像素为单位，原点左上）。
/// </summary>
public sealed class OcrTextLine
{
    /// <summary>文本框四点（左上、右上、右下、左下），像素坐标。</summary>
    public required IReadOnlyList<(int X, int Y)> Box { get; init; }

    /// <summary>识别文本。</summary>
    public required string Text { get; init; }

    /// <summary>识别置信度（0~1），可为 null（不提供评分的引擎）。</summary>
    public double? Score { get; init; }

    /// <summary>文本框外接矩形（像素）。</summary>
    public (int X, int Y, int W, int H) Bounds
    {
        get
        {
            if (Box.Count == 0) return (0, 0, 0, 0);
            int x0 = Box.Min(p => p.X), y0 = Box.Min(p => p.Y);
            int x1 = Box.Max(p => p.X), y1 = Box.Max(p => p.Y);
            return (x0, y0, x1 - x0, y1 - y0);
        }
    }
}

/// <summary>
/// 带坐标的 OCR 识别服务（GB/T 48666—2026 5.3.1b / 7.3e 双层版式）。
/// <para>
/// NetOfd 不绑定具体 OCR 引擎：调用方注入实现即可。内置实现
/// <see cref="OnnxOcrIpcBoxProvider"/> 通过进程调用 OnnxOcrIpc 的 JSON 协议。
/// </para>
/// </summary>
public interface IOcrBoxProvider
{
    /// <summary>识别图像，返回带坐标的文本行；无文字时返回空集合。</summary>
    IReadOnlyList<OcrTextLine> RecognizeWithBoxes(string imagePath);
}
