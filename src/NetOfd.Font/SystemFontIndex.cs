using System.Buffers.Binary;
using System.Text;

namespace NetOfd.Font;

/// <summary>
/// 跨平台系统字体定位与索引（纯托管，不依赖 GDI / fontconfig / System.Drawing）。
/// <para>
/// 目录优先级：NETOFD_FONTS 环境变量 → {应用目录}/fonts → 平台系统字体目录。系统目录包含
/// 用户级字体目录（Linux 的 <c>~/.local/share/fonts</c>、<c>~/.fonts</c>；macOS 的
/// <c>~/Library/Fonts</c>；Windows 的 <c>%LOCALAPPDATA%\Microsoft\Windows\Fonts</c>），
/// 并<b>递归</b>扫描子目录（如 fontconfig 的 <c>~/.local/share/fonts/hanzi-fonts/xxx/</c>、
/// Debian 的 <c>/usr/share/fonts/truetype/wqy/</c>）。
/// </para>
/// <para>
/// 两种定位方式：先按字体文件名（<c>simsun.ttc</c> / 族名同名文件），未命中再按字体内部
/// <c>name</c> 表登记的族名（含中文本地化名、英文名、PostScript 名）匹配——CI/容器环境
/// 常见字体文件名为 <c>FZ...TTF</c> 等与族名不同的情况。
/// </para>
/// </summary>
public static class SystemFontIndex
{
    private static readonly string[] s_extensions = [".ttf", ".otf", ".ttc", ".otc"];

    private sealed class Snapshot
    {
        public string Key = string.Empty;
        public List<string> Files = new();
        // "simsun.ttc" / "simsun" → 路径
        public Dictionary<string, string> ByFileName = new(StringComparer.OrdinalIgnoreCase);
        // 按需族名查询缓存（命中与未命中都缓存，避免重复读 name 表）
        public Dictionary<string, string?> ByFamilyQuery = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly object s_lock = new();
    private static Snapshot? s_snapshot;

    /// <summary>诊断开关：NETOFD_FONT_DIAG=1 时输出目录/索引诊断到标准错误。</summary>
    private static bool Diag => Environment.GetEnvironmentVariable("NETOFD_FONT_DIAG") == "1";

    /// <summary>
    /// 返回现有字体搜索目录（按优先级）。每次调用重新计算（NETOFD_FONTS 可能在运行时变化）。
    /// </summary>
    public static IReadOnlyList<string> GetSearchDirs()
    {
        var dirs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            dir = dir!.Trim().Trim('"');
            if (dir.Length == 0) return;
            if (!seen.Add(dir)) return;
            dirs.Add(dir);
        }

        // 1. 显式配置：NETOFD_FONTS（可以是多个目录，Path.PathSeparator / ';' 分隔）
        string? env = Environment.GetEnvironmentVariable("NETOFD_FONTS");
        if (!string.IsNullOrWhiteSpace(env))
        {
            foreach (var part in env!.Split([Path.PathSeparator, ';'], StringSplitOptions.RemoveEmptyEntries))
                Add(part);
        }

        // 2. 应用自带字体目录
        Add(Path.Combine(AppContext.BaseDirectory, "fonts"));

        // 测试/容器隔离：NETOFD_FONTS_IGNORE_SYSTEM=1 时只用 NETOFD_FONTS 与应用自带字体，
        // 不扫描宿主系统字体（用于在非目标系统上复现精简容器环境）。
        if (Environment.GetEnvironmentVariable("NETOFD_FONTS_IGNORE_SYSTEM") == "1")
            return dirs;

        // 3. 平台系统字体目录
        if (OperatingSystem.IsWindows())
        {
            Add(Environment.GetFolderPath(Environment.SpecialFolder.Fonts));
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Fonts"));
        }
        else if (OperatingSystem.IsMacOS())
        {
            Add("/System/Library/Fonts");
            Add("/Library/Fonts");
            Add("/Network/Library/Fonts");
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Fonts"));
        }
        else // Linux / 其他 Unix
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
                home = Environment.GetEnvironmentVariable("HOME") ?? string.Empty;
            // XDG：$XDG_DATA_HOME/fonts（默认 ~/.local/share/fonts）与旧的 ~/.fonts
            string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg)) Add(Path.Combine(xdg!, "fonts"));
            if (!string.IsNullOrEmpty(home))
            {
                Add(Path.Combine(home, ".local", "share", "fonts"));
                Add(Path.Combine(home, ".fonts"));
            }
            Add("/usr/share/fonts");
            Add("/usr/local/share/fonts");
            // 某些发行版把用户字体放这里（root 部署场景）
            Add("/root/.local/share/fonts");
        }

        return dirs;
    }

    /// <summary>清空索引缓存（测试或安装新字体后调用）。</summary>
    public static void ClearCache()
    {
        lock (s_lock) s_snapshot = null;
    }

    private static Snapshot GetSnapshot()
    {
        // 只在目录存在性变化时重建；列目录开销需限制在真正用到字体时一次。
        var existing = new List<string>();
        foreach (var d in GetSearchDirs())
        {
            try { if (Directory.Exists(d)) existing.Add(d); } catch { }
        }
        string key = string.Join("|", existing);
        var snap = s_snapshot;
        if (snap is not null && snap.Key == key) return snap;

        lock (s_lock)
        {
            if (s_snapshot is not null && s_snapshot.Key == key) return s_snapshot;
            var files = new List<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in existing)
                CollectFontFiles(dir, files, visited, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                string fileName = Path.GetFileName(file);
                byName.TryAdd(fileName, file);
                string stem = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrEmpty(stem)) byName.TryAdd(stem, file);
            }

            s_snapshot = new Snapshot { Key = key, Files = files, ByFileName = byName };
            if (Diag)
                Console.Error.WriteLine($"[font] dirs={existing.Count} files={files.Count}");
            return s_snapshot;
        }
    }

    private static void CollectFontFiles(string dir, List<string> files, HashSet<string> visitedDirs, int depth, HashSet<string> active)
    {
        if (depth > 10) return;
        string full;
        try { full = Path.GetFullPath(dir); } catch { return; }
        if (!visitedDirs.Add(full)) return;
        try
        {
            var info = new DirectoryInfo(full);
            if (!info.Exists) return;
        }
        catch { return; }
        active.Add(full);
        try
        {
            foreach (var f in Directory.EnumerateFiles(full))
            {
                if (IsFontFile(f)) files.Add(f);
            }
            foreach (var d in Directory.EnumerateDirectories(full))
            {
                // 避免符号链接成环：解析目标路径并入 visited 判断
                string target = d;
                try
                {
                    var di = new DirectoryInfo(d);
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        var resolved = di.ResolveLinkTarget(returnFinalTarget: true);
                        if (resolved is not null) target = resolved.FullName;
                    }
                }
                catch { }
                if (active.Contains(target)) continue;
                CollectFontFiles(target, files, visitedDirs, depth + 1, active);
            }
        }
        catch { /* 目录不可读：跳过 */ }
        finally
        {
            active.Remove(full);
        }
    }

    private static bool IsFontFile(string path)
    {
        string ext = Path.GetExtension(path);
        foreach (var e in s_extensions)
            if (ext.Equals(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>按字体文件名（可带或不带扩展名，如 "simsun.ttc" / "SimSun"）递归查找系统字体路径。</summary>
    public static string? FindByFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string name = fileName!.Trim();
        var snap = GetSnapshot();
        if (snap.ByFileName.TryGetValue(name, out var path)) return path;
        if (Path.GetExtension(name).Length == 0)
        {
            foreach (var ext in s_extensions)
                if (snap.ByFileName.TryGetValue(name + ext, out path)) return path;
        }
        return null;
    }

    /// <summary>
    /// 按字体内部族名（英文/中文/PostScript 名）查找系统字体路径。
    /// <para>
    /// 两级懒加载：先按文件名/主名猜候选，再按需只读候选文件的 <c>name</c> 表，
    /// 命中常规字重即停；不再一次性解析全部字体文件（精简/CI 环境常装数十 MB 中文字体集合）。
    /// </para>
    /// </summary>
    public static string? FindByFamily(string? family)
    {
        if (string.IsNullOrWhiteSpace(family)) return null;
        string key = family!.Trim().ToLowerInvariant();
        var snap = GetSnapshot();
        lock (s_lock)
        {
            if (snap.ByFamilyQuery.TryGetValue(key, out var cached)) return cached;
            var found = FindFamilyOnDemand(snap.Files, key);
            snap.ByFamilyQuery[key] = found;
            if (Diag) Console.Error.WriteLine($"[font] family '{key}' -> {(found is null ? "MISS" : Path.GetFileName(found))}");
            return found;
        }
    }

    private static string? FindFamilyOnDemand(List<string> files, string key)
    {
        string compact = key.Replace(" ", string.Empty);
        // 优先检查文件名/主名与族名相同的文件（如 SimHei → simhei.ttf）
        string? anyHit = null;
        bool checkedPreferred = false;
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var file in files)
            {
                bool preferred = FileNameMatchesFamily(file, key, compact);
                if (preferred != (pass == 0)) continue;
                if (pass == 1 && checkedPreferred && anyHit is not null) return anyHit;
                var faces = ReadFontFaces(file);
                if (faces is null || faces.Count == 0) continue;
                foreach (var (names, subfamily) in faces)
                {
                    bool isRegular = IsRegularSubfamily(subfamily);
                    foreach (var n in names)
                    {
                        if (string.IsNullOrWhiteSpace(n)) continue;
                        string nk = n.Trim().ToLowerInvariant();
                        if (nk.Length == 0) continue;
                        if (nk == key || (compact.Length > 0 && nk.Replace(" ", string.Empty) == compact))
                        {
                            if (isRegular) return file; // 常规字重优先，命中即停
                            anyHit ??= file;
                        }
                    }
                }
                if (pass == 0) checkedPreferred = true;
            }
        }
        return anyHit;
    }

    private static bool FileNameMatchesFamily(string file, string key, string compact)
    {
        string stem = Path.GetFileNameWithoutExtension(file);
        if (stem.Length == 0) return false;
        string s = stem.ToLowerInvariant();
        return s == key || (compact.Length > 0 && s.Replace(" ", string.Empty) == compact);
    }

    /// <summary>
    /// 先按文件名候选查找，再按字体内部族名查找。
    /// </summary>
    public static string? Find(string? family, IEnumerable<string>? candidateFileNames = null)
    {
        if (candidateFileNames is not null)
        {
            foreach (var name in candidateFileNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var p = FindByFileName(name);
                if (p is not null) return p;
            }
        }
        return FindByFamily(family);
    }

    private static bool IsRegularSubfamily(string? subfamily)
    {
        if (string.IsNullOrWhiteSpace(subfamily)) return true;
        string s = subfamily!.Trim().ToLowerInvariant();
        if (s.Contains("bold") || s.Contains("italic") || s.Contains("oblique")
            || s.Contains("black") || s.Contains("heavy") || s.Contains("light")
            || s.Contains("medium") || s.Contains("semibold") || s.Contains("condensed")
            || s.Contains("thin") || s.Contains("粗") || s.Contains("斜"))
            return false;
        return true;
    }

    private readonly record struct RawNameRecord(int NameId, int PlatformId, int LanguageId, string Value);

    /// <summary>
    /// 读取字体文件 name 表中登记的首个族名（支持 sfnt 与 TTC，只读 name 表）。
    /// 用于测试按「字体自身登记的族名」验证 <see cref="FindByFamily"/>，避免假设 CI 安装了特定族名。
    /// </summary>
    public static string? GetPrimaryFamilyName(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var faces = ReadFontFaces(path!);
        foreach (var face in faces ?? Enumerable.Empty<(List<string> Names, string? Subfamily)>())
            foreach (var name in face.Names)
                if (!string.IsNullOrWhiteSpace(name)) return name;
        return null;
    }

    /// <summary>读取字体文件内所有 face 的族名（支持 sfnt 与 TTC 集合，只读 name 表，不加载全文件）。</summary>
    private static List<(List<string> Names, string? Subfamily)>? ReadFontFaces(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                4096, FileOptions.RandomAccess);
            Span<byte> head = stackalloc byte[12];
            if (fs.Read(head) < 12) return null;
            bool ttcf = head[0] == (byte)'t' && head[1] == (byte)'t' && head[2] == (byte)'c' && head[3] == (byte)'f';
            var result = new List<(List<string>, string?)>();
            if (ttcf)
            {
                int numFonts = BinaryPrimitives.ReadInt32BigEndian(head.Slice(8, 4));
                if (numFonts < 1) return null;
                if (numFonts > 64) numFonts = 64;
                var offsets = new byte[numFonts * 4];
                fs.Position = 12;
                if (ReadFully(fs, offsets) < offsets.Length) return null;
                for (int i = 0; i < numFonts; i++)
                {
                    uint off = BinaryPrimitives.ReadUInt32BigEndian(offsets.AsSpan(i * 4, 4));
                    var face = ReadFace(fs, off);
                    if (face is not null) result.Add(face.Value);
                }
            }
            else
            {
                var face = ReadFace(fs, 0);
                if (face is not null) result.Add(face.Value);
            }
            return result;
        }
        catch
        {
            return null;
        }
    }

    private static (List<string> Names, string? Subfamily)? ReadFace(FileStream fs, long tableDirOffset)
    {
        try
        {
            fs.Position = tableDirOffset;
            byte[] dir = new byte[12];
            if (ReadFully(fs, dir) < 12) return null;
            uint version = BinaryPrimitives.ReadUInt32BigEndian(dir.AsSpan(0, 4));
            if (version == 0x74746366) return null; // 嵌套 TTC 不支持
            int numTables = BinaryPrimitives.ReadUInt16BigEndian(dir.AsSpan(4, 2));
            if (numTables <= 0 || numTables > 4096) return null;
            byte[] records = new byte[numTables * 16];
            if (ReadFully(fs, records) < records.Length) return null;
            int nameOffset = -1, nameLength = 0;
            for (int i = 0; i < numTables; i++)
            {
                var rec = records.AsSpan(i * 16, 16);
                if (rec[0] == (byte)'n' && rec[1] == (byte)'a' && rec[2] == (byte)'m' && rec[3] == (byte)'e')
                {
                    nameOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(8, 4));
                    nameLength = (int)BinaryPrimitives.ReadUInt32BigEndian(rec.Slice(12, 4));
                    break;
                }
            }
            if (nameOffset < 0 || nameLength < 6 || nameLength > 1 << 20) return null;
            fs.Position = nameOffset;
            byte[] table = new byte[nameLength];
            if (ReadFully(fs, table) < nameLength) return null;
            return ParseNameTable(table);
        }
        catch
        {
            return null;
        }
    }

    private static (List<string> Names, string? Subfamily)? ParseNameTable(byte[] table)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(2, 2));
        int stringOffset = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(4, 2));
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? subfamily = null;
        for (int i = 0; i < count; i++)
        {
            int p = 6 + i * 12;
            if (p + 12 > table.Length) break;
            int platformId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p, 2));
            int languageId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 4, 2));
            int nameId = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 6, 2));
            int length = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 8, 2));
            int offset = BinaryPrimitives.ReadUInt16BigEndian(table.AsSpan(p + 10, 2));
            if (nameId is not (1 or 2 or 4 or 6 or 16 or 17)) continue;
            int start = stringOffset + offset;
            if (start < 0 || length <= 0 || start + length > table.Length) continue;
            string? value = Decode(platformId, length, table.AsSpan(start, length));
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (nameId is 2 && (platformId == 3 || platformId == 0))
            {
                subfamily ??= value;
                continue;
            }
            if (nameId is 17 && (platformId == 3 || platformId == 0))
            {
                subfamily ??= value;
                continue;
            }
            if (seen.Add(value!)) names.Add(value!);
        }
        return (names, subfamily);
    }

    private static string? Decode(int platformId, int length, ReadOnlySpan<byte> bytes)
    {
        if (platformId == 0 || platformId == 3)
        {
            if ((length & 1) != 0) length--;
            if (length <= 0) return null;
            return Encoding.BigEndianUnicode.GetString(bytes[..length]);
        }
        if (platformId == 1)
        {
            // Mac Roman：ASCII 兼容；非 ASCII 字节用 Latin1 近似（只影响族名匹配的罕见情况）
            return Encoding.Latin1.GetString(bytes[..length]);
        }
        return null;
    }

    private static int ReadFully(Stream s, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = s.Read(buffer, total, buffer.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
