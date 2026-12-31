using System;
using NetOfd.Core.Imaging;
using CoreImaging = NetOfd.Core.Imaging;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 兼容转发：实现已下沉至 <see cref="NetOfd.Core.Imaging"/>（供 Layout/Emr 共用，避免 Converter↔Layout 循环引用）。
/// </summary>
public static class ManagedJpegDecoder
{
    public static bool IsJpeg(ReadOnlySpan<byte> data) => CoreImaging.ManagedJpegDecoder.IsJpeg(data);
    public static RasterBitmap Decode(byte[] data) => CoreImaging.ManagedJpegDecoder.Decode(data);
    public static RasterBitmap Decode(byte[] data, int targetWidth, int targetHeight)
        => CoreImaging.ManagedJpegDecoder.Decode(data, targetWidth, targetHeight);
    public static int SelectScale(int width, int height, int targetWidth, int targetHeight)
        => CoreImaging.ManagedJpegDecoder.SelectScale(width, height, targetWidth, targetHeight);
}
