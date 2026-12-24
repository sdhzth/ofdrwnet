namespace NetOfd.Sign;

/// <summary>
/// P1-PERF4：验签性能策略（进程级）。
/// <para>
/// 多签名文档逐个验签是独立的 CPU 密集任务，启用并行可显著缩短总耗时；
/// 同一被引用文件在多个签名的 References 中重复出现时，摘要结果按内容缓存复用。
/// </para>
/// </summary>
public static class SignatureVerificationOptions
{
    private static bool s_parallel = true;

    /// <summary>是否并行验证多个签名（默认 true）。单签名文档无影响。</summary>
    public static bool ParallelEnabled { get => s_parallel; set => s_parallel = value; }

    /// <summary>
    /// 并行度上限（0 = 用处理器核心数）。避免大量签名时创建过多 SM2 验签上下文。
    /// </summary>
    public static int MaxDegreeOfParallelism { get; set; }
}
