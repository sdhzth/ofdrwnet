namespace NetOfd.Tests;

/// <summary>
/// Java ofdrw 跨语言语料根目录解析（供所有 corpus 测试共用）。
/// <para>
/// 优先级：① 环境变量 <c>NETOFD_CORPUS_ROOT</c>（CI 用它指向浅克隆 ofdrw 仓库）；
/// ② 测试程序集目录逐级向上查找同级 <c>ofdrw-master</c>；③ 历史默认路径
/// <c>E:/电子病历/ofdrw-master</c>（本机开发兼容）。
/// </para>
/// 注意：始终返回非空路径——历史测试用 <c>File.Exists</c> 自行 skip；这样即使
/// CI 无语料也只会按原逻辑跳过并输出说明，而不是硬编码到不存在的 Windows 路径。
/// </summary>
internal static class TestCorpus
{
    internal static string Root
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("NETOFD_CORPUS_ROOT");
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "ofdrw-master");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }

            // 历史本机默认（保留以兼容开发机；CI 上不存在时各测试自行 skip）
            return "E:/电子病历/ofdrw-master";
        }
    }

    /// <summary>reader 模块测试资源目录。</summary>
    internal static string ReaderRes => Path.Combine(Root, "ofdrw-reader/src/test/resources");
    /// <summary>layout 模块测试资源目录。</summary>
    internal static string LayoutRes => Path.Combine(Root, "ofdrw-layout/src/test/resources");
}
