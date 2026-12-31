using NetOfd.Core.Rendering;

namespace NetOfd.Converter.ManagedSkia;

/// <summary>纯托管 RGBA8888 位图（Skia SKBitmap 兼容壳）。</summary>
public sealed class SKBitmap : IDisposable
{
    public RasterBitmap Inner { get; }
    public int Width => Inner.Width;
    public int Height => Inner.Height;
    public bool IsEmpty => Width == 0 || Height == 0;
    public SKColorType ColorType { get; }
    public SKAlphaType AlphaType { get; }

    public SKBitmap() : this(0, 0) { }
    public SKBitmap(int width, int height = 0, SKColorType colorType = SKColorType.Rgba8888, SKAlphaType alphaType = SKAlphaType.Premul)
    {
        Inner = new RasterBitmap(width, height);
        ColorType = colorType;
        AlphaType = alphaType;
    }
    public byte[] Pixels { get { _canvas?.FlushToTarget(); return Inner.Pixels; } }
    private SKCanvas? _canvas;
    internal void AttachCanvas(SKCanvas canvas) => _canvas = canvas;
    internal void DetachCanvas(SKCanvas canvas) { if (ReferenceEquals(_canvas, canvas)) _canvas = null; }
    /// <summary>纯托管像素视图（Skia PeekPixels 兼容）。</summary>
    public SKPixmap PeekPixels() { _canvas?.FlushToTarget(); return new(Inner); }
    public SKBitmap Copy() => new(new RasterBitmap(Width, Height, (byte[])Inner.Pixels.Clone()));
    public void InstallPixels(SKImageInfo info, byte[] pixels, int rowBytes = 0)
    {
        if (info.Width != Width || info.Height != Height)
            throw new ArgumentException("SKImageInfo 尺寸与位图不一致", nameof(info));
        if (pixels.Length != Inner.Pixels.Length)
            throw new ArgumentException("像素长度不匹配", nameof(pixels));
        Array.Copy(pixels, Inner.Pixels, pixels.Length);
    }

    private SKBitmap(RasterBitmap inner)
    {
        Inner = inner;
        ColorType = SKColorType.Rgba8888;
        AlphaType = SKAlphaType.Premul;
    }

    public static SKBitmap? Decode(byte[] data)
    {
        var bmp = ManagedImageUtil.Decode(data);
        return bmp is null ? null : new SKBitmap(bmp);
    }

    /// <summary>按目标设备像素尺寸解码；大图（尤其大尺寸底纹 JPEG）在 DCT 域缩放解码以降低内存峰值。</summary>
    public static SKBitmap? Decode(byte[] data, int targetWidth, int targetHeight)
    {
        var bmp = ManagedImageUtil.Decode(data, targetWidth, targetHeight);
        return bmp is null ? null : new SKBitmap(bmp);
    }

    public static SKBitmap? Decode(string path) => File.Exists(path) ? Decode(File.ReadAllBytes(path)) : null;

    public static SKBitmap? Decode(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return Decode(ms.ToArray());
    }

    public static SKBitmap FromImage(SKImage image) => new(new RasterBitmap(image.Width, image.Height, (byte[])image.Pixels.Clone()));

    public SKColor GetPixel(int x, int y)
    {
        _canvas?.FlushToTarget();
        var (r, g, b, a) = Inner.GetPixel(x, y);
        return new SKColor(r, g, b, a);
    }

    public void SetPixel(int x, int y, SKColor color)
    {
        int k = (y * Width + x) * 4;
        Inner.Pixels[k] = color.Red;
        Inner.Pixels[k + 1] = color.Green;
        Inner.Pixels[k + 2] = color.Blue;
        Inner.Pixels[k + 3] = color.Alpha;
    }

    public void Erase(SKColor color)
    {
        for (int i = 0; i < Inner.Pixels.Length; i += 4)
        {
            Inner.Pixels[i] = color.Red;
            Inner.Pixels[i + 1] = color.Green;
            Inner.Pixels[i + 2] = color.Blue;
            Inner.Pixels[i + 3] = color.Alpha;
        }
    }

    public SKData Encode(SKEncodedImageFormat format, int quality = 100)
        => SKData.Create(EncodeBytes(format, quality));

    public bool Encode(Stream stream, SKEncodedImageFormat format, int quality = 100)
    {
        var bytes = EncodeBytes(format, quality);
        stream.Write(bytes, 0, bytes.Length);
        return true;
    }

    internal byte[] EncodeBytes(SKEncodedImageFormat format, int quality)
        => format == SKEncodedImageFormat.Jpeg
            ? ManagedJpegEncoder.Encode(Inner, quality / 100.0)
            : ManagedPngEncoder.Encode(Inner);

    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>纯托管像素视图（Skia SKPixmap 兼容）。</summary>
public sealed class SKPixmap : IDisposable
{
    private readonly RasterBitmap _bitmap;
    public SKPixmap(RasterBitmap bitmap) => _bitmap = bitmap;
    public int Width => _bitmap.Width;
    public int Height => _bitmap.Height;
    public SKColor GetPixelColor(int x, int y)
    {
        var (r, g, b, a) = _bitmap.GetPixel(x, y);
        return new SKColor(r, g, b, a);
    }
    public SKData Encode(SKPngEncoderOptions options) => SKData.Create(ManagedPngEncoder.Encode(_bitmap));
    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>纯托管图像（Skia SKImage 兼容壳）。</summary>
public sealed class SKImage : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
    private SKImage(int width, int height, byte[] pixels) { Width = width; Height = height; Pixels = pixels; }

    public static SKImage? FromEncodedData(byte[] data)
    {
        var bmp = ManagedImageUtil.Decode(data);
        return bmp is null ? null : new SKImage(bmp.Width, bmp.Height, bmp.Pixels);
    }

    public static SKImage? FromEncodedData(SKData data) => FromEncodedData(data.Bytes);

    public static SKImage FromBitmap(SKBitmap bmp) => new(bmp.Width, bmp.Height, (byte[])bmp.Inner.Pixels.Clone());
    public bool ReadPixels(SKImageInfo info, byte[] pixels, int srcX = 0, int srcY = 0)
    {
        if (info.Width != Width || info.Height != Height || pixels.Length < Width * Height * 4) return false;
        Array.Copy(Pixels, 0, pixels, 0, Math.Min(pixels.Length, Pixels.Length));
        return true;
    }
    public SKData Encode(SKEncodedImageFormat format, int quality = 100)
        => SKData.Create(format == SKEncodedImageFormat.Jpeg
            ? ManagedJpegEncoder.Encode(new RasterBitmap(Width, Height, Pixels), quality / 100.0)
            : ManagedPngEncoder.Encode(new RasterBitmap(Width, Height, Pixels)));
    public void Dispose() { GC.SuppressFinalize(this); }
}

/// <summary>文本 blob（Skia 兼容）：保留 run 的 glyphId / 位置 / 旋转矩阵，由画布展开为路径绘制。</summary>
public sealed class SKTextBlob : IDisposable
{
    public sealed record Run(ushort[] GlyphIds, SKPoint[] Positions, SKRotationScaleMatrix[]? Matrices, SKFont Font);
    public List<Run> Runs { get; } = new();
    public void Dispose() { GC.SuppressFinalize(this); }
}

public sealed class SKTextBlobBuilder : IDisposable
{
    private readonly SKTextBlob _blob = new();
    private readonly SKFont _font;
    public SKTextBlobBuilder() : this(new SKFont()) { }
    public SKTextBlobBuilder(SKFont font) { _font = font; }

    public SKTextBlobBuilderPositionedRun AllocatePositionedRun(SKFont font, int count)
    {
        var run = new SKTextBlob.Run(new ushort[count], new SKPoint[count], null, font);
        _blob.Runs.Add(run);
        return new SKTextBlobBuilderPositionedRun(run);
    }

    public void AddRotationScaleRun(ushort[] glyphIds, SKFont font, SKRotationScaleMatrix[] matrices)
    {
        var pts = new SKPoint[matrices.Length];
        for (int i = 0; i < matrices.Length; i++) pts[i] = new SKPoint(matrices[i].TransX, matrices[i].TransY);
        _blob.Runs.Add(new SKTextBlob.Run(glyphIds, pts, matrices, font));
    }

    public SKTextBlob Build() => _blob;
    public void Dispose() { GC.SuppressFinalize(this); }
}

public sealed class SKTextBlobBuilderPositionedRun
{
    private readonly SKTextBlob.Run _run;
    public SKTextBlobBuilderPositionedRun(SKTextBlob.Run run) => _run = run;
    public void SetPosition(int index, SKPoint p) => _run.Positions[index] = p;
    public ushort[] Buffer => _run.GlyphIds;
    public SKPoint[] Positions => _run.Positions;
    public void SetGlyphs(ushort[] glyphs) => Array.Copy(glyphs, _run.GlyphIds, Math.Min(glyphs.Length, _run.GlyphIds.Length));
    public void SetPositions(SKPoint[] positions) => Array.Copy(positions, _run.Positions, Math.Min(positions.Length, _run.Positions.Length));
}

/// <summary>录制画布（Skia SKPictureRecorder 兼容壳）。</summary>
public sealed class SKPictureRecorder : IDisposable
{
    private SKCanvas? _canvas;
    public SKCanvas BeginRecording(SKRect bounds)
    {
        _canvas?.Dispose();
        _canvas = new SKCanvas((int)MathF.Ceiling(bounds.Width), (int)MathF.Ceiling(bounds.Height));
        return _canvas;
    }
    public SKPicture EndRecording()
    {
        var pic = new SKPicture(_canvas?.SnapshotCommands() ?? new List<RasterCommand>());
        _canvas?.Dispose();
        _canvas = null;
        return pic;
    }
    public void Dispose() { _canvas?.Dispose(); GC.SuppressFinalize(this); }
}

/// <summary>录制好的绘制命令序列。</summary>
public sealed class SKPicture : IDisposable
{
    public IReadOnlyList<RasterCommand> Commands { get; }
    public SKPicture(IReadOnlyList<RasterCommand> commands) => Commands = commands;
    public void Dispose() { GC.SuppressFinalize(this); }
}
