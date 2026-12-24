using System;
using NetOfd.Core.Imaging;
using CoreImaging = NetOfd.Core.Imaging;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 兼容转发：实现已下沉至 <see cref="NetOfd.Core.Imaging"/>（供 Layout/Emr 共用，避免 Converter↔Layout 循环引用）。
/// </summary>
public static class ManagedPngDecoder
{
    public static bool IsPng(ReadOnlySpan<byte> data) => CoreImaging.ManagedPngDecoder.IsPng(data);
    public static RasterBitmap? Decode(byte[] data) => CoreImaging.ManagedPngDecoder.Decode(data);
}
