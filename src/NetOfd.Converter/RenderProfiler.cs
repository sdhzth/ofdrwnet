using System.Diagnostics;

namespace NetOfd.Converter;

/// <summary>诊断用耗时统计（NETOFD_PROFILE=1 时开启，进程退出时输出到 stderr）。</summary>
internal static class RenderProfiler
{
    private static readonly bool s_on = Environment.GetEnvironmentVariable("NETOFD_PROFILE") == "1";
    private static long s_renderTicks, s_rasterTicks, s_flattenTicks, s_fillTicks, s_strokeTicks, s_imageTicks, s_bgTicks, s_bitmapTicks, s_pngTicks, s_renderToTicks;
    private static long s_renderCount, s_cmds, s_fills, s_strokes, s_images, s_strokeSegs;
    private static long s_flushTicks, s_flushCount;
    private static long s_recordTicks, s_pageCount;

    public static bool On => s_on;

    static RenderProfiler()
    {
        if (!s_on) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
    }

    public static long Now() => Stopwatch.GetTimestamp();
    public static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // 按 bbox 面积分桶（2 的幂）：填充耗时分布 / 渐变 / 裁剪
    private static readonly long[] s_fillBucketTicks = new long[24];
    private static readonly long[] s_fillBucketCount = new long[24];
    private static long s_fillPoints, s_fillClipTicks, s_fillGradTicks, s_fillGradCount;
    private static readonly long[] s_imgBucketTicks = new long[24];
    private static readonly long[] s_imgBucketCount = new long[24];
    private static long s_topCount;
    private static readonly (long Ticks, string Info)[] s_top = new (long, string)[16];

    public static void AddFillDetail(double area, int points, bool grad, bool clip, bool evenOdd, long ticks, byte alpha = 255)
    {
        int b = area <= 0 ? 0 : Math.Min(23, (int)Math.Log2(area));
        s_fillBucketTicks[b] += ticks; s_fillBucketCount[b]++;
        s_fillPoints += points;
        if (clip) s_fillClipTicks += ticks;
        if (grad) { s_fillGradTicks += ticks; s_fillGradCount++; }
        TrackTop(ticks, $"fill area={area:F0} pts={points} grad={grad} clip={clip} eo={evenOdd} a={alpha}");
    }

    public static void AddImageDetail(double area, long ticks)
    {
        int b = area <= 0 ? 0 : Math.Min(23, (int)Math.Log2(area));
        s_imgBucketTicks[b] += ticks; s_imgBucketCount[b]++;
        TrackTop(ticks, $"image area={area:F0}");
    }

    public static void AddStrokeDetail(double area, int segs, long ticks)
        => TrackTop(ticks, $"stroke area={area:F0} segs={segs}");

    private static void TrackTop(long ticks, string info)
    {
        // 插排维护 top N（诊断用，允许开销）
        int pos = (int)Math.Min(s_topCount, s_top.Length - 1);
        if (s_topCount >= s_top.Length && ticks <= s_top[s_top.Length - 1].Ticks) return;
        if (s_topCount < s_top.Length) s_topCount++;
        while (pos > 0 && s_top[pos - 1].Ticks < ticks) { s_top[pos] = s_top[pos - 1]; pos--; }
        s_top[pos] = (ticks, info);
    }

    public static void AddRender(long t) { s_renderTicks += t; s_renderCount++; }
    public static void AddRaster(long t) => s_rasterTicks += t;
    public static void AddRecord(long t) { s_recordTicks += t; s_pageCount++; }
    public static void AddFlatten(long t) => s_flattenTicks += t;
    public static void AddFill(long t) { s_fillTicks += t; s_fills++; }
    public static void AddStroke(long t, long segs) { s_strokeTicks += t; s_strokes++; s_strokeSegs += segs; }
    public static void AddImage(long t) { s_imageTicks += t; s_images++; }
    public static void AddBg(long t) => s_bgTicks += t;
    public static void AddBitmap(long t) => s_bitmapTicks += t;
    public static void AddRenderTo(long t) => s_renderToTicks += t;
    public static void AddPng(long t) => s_pngTicks += t;
    public static void AddCmd() => s_cmds++;
    public static void AddFlush(long render) { s_flushTicks += render; s_flushCount++; }

    private static void Dump()
    {
        Console.Error.WriteLine($"[prof] pages={s_pageCount} renderCalls={s_renderCount} cmds={s_cmds} fills={s_fills} strokes={s_strokes} strokeSegs={s_strokeSegs} images={s_images}");
        Console.Error.WriteLine($"[prof] makePage.render={Ms(s_renderTicks):F0}ms raster+copy={Ms(s_rasterTicks):F0}ms recordInRender={Ms(s_recordTicks):F0}ms renderToTotal={Ms(s_renderToTicks):F0}ms bitmap+clear={Ms(s_bitmapTicks):F0}ms flush={Ms(s_flushTicks):F0}ms flushCalls={s_flushCount}");
        Console.Error.WriteLine($"[prof] RenderCore total~={Ms(s_rasterTicks):F0}ms | bg={Ms(s_bgTicks):F0} flatten={Ms(s_flattenTicks):F0} fill={Ms(s_fillTicks):F0} stroke={Ms(s_strokeTicks):F0} image={Ms(s_imageTicks):F0}");
        Console.Error.WriteLine("[prof] fill buckets (area<2^b): " + string.Join(", ",
            Enumerable.Range(0, 24).Where(i => s_fillBucketCount[i] > 0).Select(i => $"b{i}:{s_fillBucketCount[i]}x/{Ms(s_fillBucketTicks[i]):F0}ms")));
        Console.Error.WriteLine($"[prof] fills pts={s_fillPoints} clipTicks={Ms(s_fillClipTicks):F0}ms gradCount={s_fillGradCount} gradTicks={Ms(s_fillGradTicks):F0}ms");
        Console.Error.WriteLine("[prof] image buckets: " + string.Join(", ",
            Enumerable.Range(0, 24).Where(i => s_imgBucketCount[i] > 0).Select(i => $"b{i}:{s_imgBucketCount[i]}x/{Ms(s_imgBucketTicks[i]):F0}ms")));
        Console.Error.WriteLine("[prof] top:");
        foreach (var (ticks, info) in s_top)
            if (ticks > 0) Console.Error.WriteLine($"   {Ms(ticks):F0}ms {info}");
    }
}
