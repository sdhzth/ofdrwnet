using NetOfd.Converter;

namespace NetOfd.Converter.Icc;

/// <summary>
/// ICC profile 解析结果缓存（按 profile 内容哈希）。
/// <para>同一 OFD 文档的 ICC 只有一个，颜色/渐变/Gouraud 会反复调用，必须缓存解析结果避免重复开销。</para>
/// </summary>
public static class IccTransformCache
{
    // P1-性能：纳入带预算 LRU（原 ConcurrentDictionary 无界）。
    private static BoundedLruCache<string, Entry> Cache =
        new(CachePolicy.Default.MaxIccProfiles, static _ => 1, capacity: 64);

    /// <summary>诊断用：ICC 缓存当前条目数（P1-性能测试）。</summary>
    internal static int CacheCount => Cache.Count;

    /// <summary>按策略预算重建 ICC 缓存（P1-性能）。</summary>
    internal static void Configure(CachePolicy policy)
        => Cache.Reconfigure(policy.MaxIccProfiles);

    private sealed class Entry
    {
        public byte[] Bytes = Array.Empty<byte>();
        public IccProfile? Profile;
    }

    /// <summary>取 profile 解析结果；解析失败也缓存（避免反复尝试）。</summary>
    public static IccProfile? GetOrParse(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 132) return null;
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var entry = Cache.GetOrAdd(key, _ => new Entry
        {
            Bytes = bytes,
            Profile = IccProfile.TryCreate(bytes, out var p) ? p : null,
        });
        return entry.Profile;
    }

    /// <summary>是否可用该 profile 做 CMYK→sRGB（须含 A2B 变换）。</summary>
    public static bool TryCmykToRgb(byte[]? bytes, int c, int m, int y, int k, out int[] rgb)
    {
        rgb = new[] { 0, 0, 0 };
        var profile = GetOrParse(bytes);
        if (profile is null || profile.DataColourSpace.TrimEnd() != "CMYK") return false;
        var transform = profile.GetAToPcsTransform();
        if (transform is null || transform.InputChannels != 4) return false;
        var pcs = transform.Apply(new[] { c / 255.0, m / 255.0, y / 255.0, k / 255.0 });
        if (pcs.Length < 3) return false;
        double[] srgb = profile.Pcs.TrimEnd() switch
        {
            "Lab" => IccColorConverter.Lab16ToSrgb(pcs[0], pcs[1], pcs[2]),
            "XYZ" => IccColorConverter.XyzToSrgb(pcs[0], pcs[1], pcs[2]),
            _ => Array.Empty<double>()
        };
        if (srgb.Length != 3) return false;
        rgb = new[]
        {
            (int)Math.Round(Math.Clamp(srgb[0], 0, 1) * 255),
            (int)Math.Round(Math.Clamp(srgb[1], 0, 1) * 255),
            (int)Math.Round(Math.Clamp(srgb[2], 0, 1) * 255),
        };
        return true;
    }
}
