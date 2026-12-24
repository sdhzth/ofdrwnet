using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Core.BasicType;

namespace NetOfd.Reader;

/// <summary>
/// 文档内原始图片资源描述（对齐 Go ofdgo <c>ImageInfo</c>）。
/// <para>不含对象裁剪/旋转/透明度/显示尺寸，不代表页面合成后的外观；独立蒙版保留为独立资源。</para>
/// </summary>
/// <param name="Id">图片资源标识（十进制字符串，兼容非标准标识原值）</param>
/// <param name="Name">文件名（Location 的最后一段）</param>
/// <param name="Format">媒体格式（JPEG/PNG/TIFF/JBIG2 ...）</param>
/// <param name="Location">包内绝对路径</param>
public sealed record ImageInfo(string Id, string Name, string? Format, string Location);

/// <summary>
/// P1-R12：图像资源提取 API（对齐 Go ofdgo <c>Reader.Images/Image/OpenImage/WriteImages</c>）。
/// <para>复用 <see cref="ResourceManage"/> 已有的资源文件枚举与 BaseLoc 解析，不重复实现路径逻辑。</para>
/// </summary>
public static class ImageCatalog
{
    /// <summary>列出文档/页面/模板声明的全部图片资源（不解码像素、不加载注释与签名，同一 ID 只返回一次）。</summary>
    public static IReadOnlyList<ImageInfo> GetImages(this ResourceManage resources)
    {
        var map = resources.GetMultiMediaMap();
        var result = new List<ImageInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mm in map.Values)
        {
            if (!string.Equals(mm.Type, "Image", StringComparison.OrdinalIgnoreCase)) continue;
            var location = resources.GetMediaFilePath(mm.ID.Value);
            if (string.IsNullOrEmpty(location)) continue;
            var name = Path.GetFileName(location.Replace('\\', '/'));
            var info = new ImageInfo(mm.ID.Value.ToString(), name, mm.Format, location);
            if (seen.Add(info.Id)) result.Add(info);
        }
        return result;
    }

    /// <summary>按 ID 查找图片；未找到返回 null。ID 支持十进制字符串或长整型文本。</summary>
    public static ImageInfo? GetImage(this ResourceManage resources, string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (!long.TryParse(id, out var numeric))
            return resources.GetImages().FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));
        var mm = resources.GetMultiMedia(numeric);
        if (mm is null || !string.Equals(mm.Type, "Image", StringComparison.OrdinalIgnoreCase)) return null;
        var location = resources.GetMediaFilePath(numeric);
        if (string.IsNullOrEmpty(location)) return null;
        return new ImageInfo(numeric.ToString(), Path.GetFileName(location.Replace('\\', '/')), mm.Format, location);
    }

    /// <summary>按数字 ID 查找图片。</summary>
    public static ImageInfo? GetImage(this ResourceManage resources, long id) => resources.GetImage(id.ToString());

    /// <summary>
    /// 打开原始图片资源流（不解码、不重采样、不重新压缩；JBIG2 也返回原始字节）。
    /// 调用方负责关闭并完整读取以校验数据。
    /// </summary>
    public static Stream OpenImage(this ResourceManage resources, string id)
    {
        var info = resources.GetImage(id) ?? throw new FileNotFoundException($"图片资源 {id} 不存在");
        var bytes = resources.GetRawImageData(long.Parse(info.Id))
            ?? throw new FileNotFoundException($"图片资源 {id} 的文件缺失: {info.Location}");
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>将原始图片逐个写入 ZIP（不修改编码，序号避免同名覆盖）。省略 ids 时导出全部。</summary>
    /// <param name="resources">资源管理器</param>
    /// <param name="output">目标流（ZIP 完成后保持打开，由调用方关闭）</param>
    /// <param name="ids">资源标识，省略则导出全部</param>
    public static void WriteImages(this ResourceManage resources, Stream output, params string[] ids)
    {
        var items = new List<ImageInfo>();
        if (ids is null || ids.Length == 0)
        {
            items.AddRange(resources.GetImages());
        }
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                var info = resources.GetImage(id)
                    ?? throw new FileNotFoundException($"图片资源 {id} 不存在");
                if (seen.Add(info.Id)) items.Add(info);
            }
        }
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        for (int i = 0; i < items.Count; i++)
        {
            var safeName = SanitizeFileName(items[i].Name);
            var entry = zip.CreateEntry($"{i + 1:0000}-{safeName}", CompressionLevel.NoCompression);
            using var dest = entry.Open();
            using var src = resources.OpenImage(items[i].Id);
            src.CopyTo(dest);
        }
    }

    /// <summary>替换 Windows/Unix 文件名非法字符，防止 ZIP 条目名注入。</summary>
    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
        var result = sb.ToString();
        return result.Length == 0 ? "image" : result;
    }
}
