namespace NetOfd.Converter;

/// <summary>文件名占位符取值基准（对齐 Java CanvasImageExporter.IndexBase）。</summary>
public enum ImageIndexBase
{
    /// <summary>代入原文档页码（默认）。</summary>
    Page,
    /// <summary>代入本次导出的顺序号（0,1,2…）。</summary>
    Sequence,
}

/// <summary>最近一次 <see cref="ImageExporter.Export"/> 的单页尺寸与参数快照（对齐 Java CanvasImageExporter.ImageInfo）。</summary>
public readonly record struct ExportedImageInfo(
    int PageIndex,
    string Path,
    int Width,
    int Height,
    string Format,
    int Rotation,
    double Ppm,
    long MaxPixels);
