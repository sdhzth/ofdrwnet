using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.PageObj;
using NetOfd.Core.BasicType;
using NetOfd.Core.CompositeObj;
using NetOfd.Core.PageDescription.Color.colorSpace;
using NetOfd.Core.PageDescription.DrawParam;
using NetOfd.Core.PageDescription.Font;
using NetOfd.Core.Resources;
using NetOfd.Pkg.Container;
using System.Xml.Linq;

namespace NetOfd.Reader;

/// <summary>
/// 资源管理器（只读），解析 OFD 文档中引用的字体、图像、颜色空间等资源。
/// <para>
/// 资源来源覆盖 GB/T 48666-2026 §7.2 a) 规定的三类资源文件：
/// <list type="bullet">
/// <item>公共资源 —— <c>Doc_N/PublicRes.xml</c>（Document.xml → CommonData/PublicRes）；</item>
/// <item>文档资源 —— <c>Doc_N/DocumentRes.xml</c>（CommonData/DocumentRes）；</item>
/// <item>页面资源 —— <c>Doc_N/Pages/Page_M/PageRes.xml</c>（Page_M/Content.xml → PageRes）。</item>
/// </list>
/// 前两类由 CommonData 登记，第三类由各页 Content.xml 登记 —— 三者均会被解析并汇入同一资源池。
/// </para>
/// <para>
/// 对应 Java: org.ofdrw.reader.ResourceManage。Java 版仅加载前两类
/// （源码注释「页面资源，暂时忽略」），本页级资源支持为 .NET 侧补齐；
/// 路径解析语义（BaseLoc 规则）与 Java 的 <c>abs()</c> 及 ofdgo 的
/// <c>resolveResourcePath</c> 保持一致。
/// </para>
/// </summary>
public class ResourceManage
{
    private readonly DocDir _docDir;
    private readonly Document _document;

    private Dictionary<long, CT_Font>? _fontMap;
    private Dictionary<long, CT_MultiMedia>? _multiMediaMap;
    private Dictionary<long, CT_ColorSpace>? _colorSpaceMap;
    private Dictionary<long, CT_DrawParam>? _drawParamMap;
    /// <summary>绘制参数继承链解析缓存（对齐 Java GraphicsStateResolver.chainCache）。</summary>
    private System.Collections.Concurrent.ConcurrentDictionary<long, DrawParamResolution>? _drawParamResolvedCache;
    private Dictionary<long, CT_VectorG>? _compositeMap;

    /// <summary>解析结果包装：使 ConcurrentDictionary 可缓存"未找到"(null)结果。</summary>
    private readonly record struct DrawParamResolution(CT_DrawParam? Value);

    /// <summary>已枚举的资源文件清单（惰性构建，一次）</summary>
    private List<ResFile>? _resFiles;

    /// <summary>
    /// 多媒体 ID → 媒体文件的包内绝对路径。
    /// <para>键为 <see cref="CT_MultiMedia.ID"/>，值为按 BaseLoc 规则解析出的路径；
    /// Primary 为「资源文件目录/BaseLoc/MediaFile」，Fallback 为「资源文件目录/MediaFile」
    /// （BaseLoc 目录缺失时的宽容回退）。</para>
    /// </summary>
    private readonly Dictionary<long, (string Primary, string Fallback)> _mediaPaths = new();

    public ResourceManage(DocDir docDir, Document document)
    {
        _docDir = docDir;
        _document = document;
    }

    // ── 资源文件枚举 ─────────────────────────────────────────

    /// <summary>
    /// 已加载的资源文件：资源对象 + 所在目录 + BaseLoc（通用存储路径）。
    /// </summary>
    private sealed class ResFile
    {
        public ResFile(Res res, string dirPath, string? baseLoc)
        {
            Res = res;
            DirPath = dirPath;
            BaseLoc = baseLoc;
        }

        /// <summary>资源文件解析结果</summary>
        public Res Res { get; }

        /// <summary>资源文件所在目录（包内绝对路径，以 "/" 开头）</summary>
        public string DirPath { get; }

        /// <summary>Res/@BaseLoc（通用存储路径，可为空）</summary>
        public string? BaseLoc { get; }
    }

    /// <summary>
    /// 枚举文档中声明的全部资源文件：公共资源 + 文档资源 + 页面资源。
    /// </summary>
    // P1-F：兼容策略切换后，按旧策略比较器构造的资源列表必须重算。
    private int _resCacheVersion = VirtualContainer.CompatibilityVersion;
    private void EnsureResCacheCurrent()
    {
        if (_resCacheVersion == VirtualContainer.CompatibilityVersion) return;
        _resCacheVersion = VirtualContainer.CompatibilityVersion;
        _resFiles = null;
        _commonResFiles = null;
    }
    private List<ResFile> ResFiles
    {
        get { EnsureResCacheCurrent(); return _resFiles ??= EnumerateResFiles(); }
    }

    /// <summary>
    /// 只枚举公共/文档资源（不含页面资源）。字体/多媒体/颜色空间绝大多数定义在此；
    /// 逐页 PageRes 需解析全部页 Content.xml（308 页 OFD 实测 4.5s），
    /// 仅当上述资源池找不到目标 ID 时才按需回退到全量枚举。
    /// </summary>
    private List<ResFile> CommonResFiles
    {
        get { EnsureResCacheCurrent(); return _commonResFiles ??= EnumerateCommonResFiles(); }
    }
    private List<ResFile>? _commonResFiles;

    private List<ResFile> EnumerateCommonResFiles()
    {
        var result = new List<ResFile>();
        var seen = new HashSet<string>(VirtualContainer.Compatibility.PathComparison switch
        {
            StringComparison.Ordinal => StringComparer.Ordinal,
            _ => StringComparer.OrdinalIgnoreCase,
        });
        var commonData = _document.CommonData;
        if (commonData is not null)
        {
            foreach (var loc in commonData.PublicResList)
                AddResFile(result, seen, DocPkgPath, loc.Value);
            foreach (var loc in commonData.DocumentResList)
                AddResFile(result, seen, DocPkgPath, loc.Value);
        }
        return result;
    }

    /// <summary>字节级查找 ASCII 标记（大小写不敏感），用于 XML 便宜预筛。</summary>
    private static bool ContainsAscii(byte[] data, string token)
    {
        if (data.Length < token.Length) return false;
        byte first = (byte)char.ToLowerInvariant(token[0]);
        int j = 0;
        foreach (byte b in data)
        {
            byte lower = b >= 'A' && b <= 'Z' ? (byte)(b + 32) : b;
            if (lower == (byte)char.ToLowerInvariant(token[j]))
            {
                if (++j == token.Length) return true;
            }
            else j = lower == first ? 1 : 0;
        }
        return false;
    }

    private List<ResFile> EnumerateResFiles()
    {
        var result = new List<ResFile>();
        var seen = new HashSet<string>(VirtualContainer.Compatibility.PathComparison switch
        {
            StringComparison.Ordinal => StringComparer.Ordinal,
            _ => StringComparer.OrdinalIgnoreCase,
        });

        // ① 公共资源 / 文档资源（登记在 Document.xml 的 CommonData 中）
        var commonData = _document.CommonData;
        if (commonData is not null)
        {
            foreach (var loc in commonData.PublicResList)
                AddResFile(result, seen, DocPkgPath, loc.Value);
            foreach (var loc in commonData.DocumentResList)
                AddResFile(result, seen, DocPkgPath, loc.Value);
        }

        // ② 页面资源（登记在 Page_M/Content.xml 的 <ofd:PageRes> 中，路径相对该页目录）
        var pages = _document.Pages?.GetPages();
        if (pages is not null)
        {
            foreach (var page in pages)
            {
                if (page.BaseLoc is null) continue;

                string contentPath = CombinePkg(DocPkgPath, page.BaseLoc.Value, DocPkgName);
                var (container, fileName) = ResolveInPackage(contentPath);
                if (container is null) continue;

                // 先按原始字节快速筛选：绝大多数页没有 PageRes，
                // 避免 308 次 XElement.Load（实测 4.1s，占全量字体表构建的绝大部分）。
                byte[]? raw = container.GetRaw(fileName);
                if (raw is null || raw.Length == 0) continue;
                if (!ContainsAscii(raw, "PageRes")) continue;

                XElement? contentEl;
                try { contentEl = container.GetFile(fileName); }
                catch { continue; }
                if (contentEl is null) continue;

                XNamespace ofdNs = contentEl.Name.Namespace;
                var pageResLocs = contentEl.Elements(ofdNs + "PageRes")
                    .Select(e => e.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
                if (pageResLocs.Count == 0) continue;

                string pageDir = DirOfPath(contentPath);
                foreach (var loc in pageResLocs)
                    AddResFile(result, seen, pageDir, loc);
            }
        }

        return result;
    }

    /// <summary>
    /// 加载一个资源文件并加入清单（失败静默跳过，不影响其它资源）。
    /// </summary>
    /// <param name="result">资源文件清单（追加）</param>
    /// <param name="seen">已处理路径集合（去重）</param>
    /// <param name="baseAbs">基准目录（包内绝对路径）</param>
    /// <param name="loc">资源文件声明路径（相对基准目录，或以 "/" 开头的包内绝对路径）</param>
    private void AddResFile(List<ResFile> result, HashSet<string> seen, string baseAbs, string loc)
    {
        if (string.IsNullOrWhiteSpace(loc)) return;

        // 候选 1：按基准目录拼接的标准解；候选 2：仅文件名（兼容「Doc_N/xxx.xml」等非规范写法）
        var candidates = new List<string> { CombinePkg(baseAbs, loc, DocPkgName) };
        string fileNameOnly = Path.GetFileName(loc.Replace('\\', '/'));
        if (fileNameOnly.Length > 0)
        {
            string alt = CombinePkg(baseAbs, fileNameOnly, DocPkgName);
            if (!candidates.Contains(alt, VirtualContainer.Compatibility.PathComparison switch
            {
                StringComparison.Ordinal => StringComparer.Ordinal,
                _ => StringComparer.OrdinalIgnoreCase,
            })) candidates.Add(alt);
        }

        foreach (var path in candidates)
        {
            if (!seen.Add(path)) continue;

            var (container, name) = ResolveInPackage(path);
            if (container is null) continue;

            XElement? el;
            try { el = container.GetFile(name); }
            catch { continue; }
            if (el is null) continue;

            try
            {
                var res = new Res(el);
                // 所在目录取「声明的基准目录」——而非解析后的路径，
                // 以便资源内的相对文件路径（MediaFile/FontFile）按声明基准推算。
                result.Add(new ResFile(res, baseAbs, res.BaseLoc?.Value));
            }
            catch
            {
                // 资源文件内容非法时跳过该文件（宽容策略，同 Java loadResFile）
            }
            break;   // 命中即止
        }
    }

    // ── 字体资源 ─────────────────────────────────────────────

    private bool _fontMapIncludesPageRes;

    /// <summary>获取所有字体（ID → CT_Font）。含页面资源，按需构建一次。</summary>
    public Dictionary<long, CT_Font> GetFontMap()
    {
        if (_fontMap is null)
        {
            _fontMap = new Dictionary<long, CT_Font>();
            AddFonts(_fontMap, CommonResFiles, _fontSources);
        }
        if (!_fontMapIncludesPageRes)
        {
            // 页面资源按需补充：跳过已处理的公共/文档资源文件对象，只解析 PageRes 部分。
            // 直接走 ResFiles 会重复构建，但仅在确有页面级字体时才发生（罕见）。
            foreach (var resFile in ResFiles)
            {
                if (CommonResFiles.Contains(resFile)) continue;
                AddFonts(_fontMap, new[] { resFile }, _fontSources);
            }
            _fontMapIncludesPageRes = true;
        }
        return _fontMap;
    }

    /// <summary>CT_Font 对象 → 其所在资源文件（用于解析 FontFile 相对路径）。引用相等：同一字体对象始终来自同一资源文件。</summary>
    private readonly Dictionary<CT_Font, ResFile> _fontSources = new(ReferenceEqualityComparer.Instance);

    private static void AddFonts(Dictionary<long, CT_Font> map, IEnumerable<ResFile> files, Dictionary<CT_Font, ResFile>? sources = null)
    {
        foreach (var resFile in files)
            foreach (var font in resFile.Res.GetFonts())
            {
                map[font.ID.Value] = font;
                if (sources is not null) sources[font] = resFile;
            }
    }

    /// <summary>
    /// 按 ID 获取字体：先查公共/文档资源（几乎全部命中），未命中才懒构建含逐页 PageRes 的全量字体表。
    /// </summary>
    public CT_Font? GetFont(long id)
    {
        if (_fontMap is not null)
        {
            var hit = _fontMap.GetValueOrDefault(id);
            if (hit is not null || _fontMapIncludesPageRes) return hit;
        }
        else
        {
            _fontMap = new Dictionary<long, CT_Font>();
            AddFonts(_fontMap, CommonResFiles, _fontSources);
            var hit = _fontMap.GetValueOrDefault(id);
            if (hit is not null) return hit;
        }
        // 公共/文档资源未命中：可能定义在页面级 PageRes，触发一次全量解析
        return GetFontMap().GetValueOrDefault(id);
    }

    // ── 图像资源 ─────────────────────────────────────────────

    private bool _multiMediaMapIncludesPageRes;

    /// <summary>获取所有多媒体资源（ID → CT_MultiMedia）。公共/文档资源优先，页面资源按需补充。</summary>
    public Dictionary<long, CT_MultiMedia> GetMultiMediaMap()
    {
        if (_multiMediaMap is null)
        {
            _multiMediaMap = new Dictionary<long, CT_MultiMedia>();
            AddMultiMedia(_multiMediaMap, CommonResFiles);
        }
        if (!_multiMediaMapIncludesPageRes)
        {
            foreach (var resFile in ResFiles)
            {
                if (CommonResFiles.Contains(resFile)) continue;
                AddMultiMedia(_multiMediaMap, new[] { resFile });
            }
            _multiMediaMapIncludesPageRes = true;
        }
        return _multiMediaMap;
    }

    private void AddMultiMedia(Dictionary<long, CT_MultiMedia> map, IEnumerable<ResFile> files)
    {
        foreach (var resFile in files)
        {
            foreach (var mm in resFile.Res.GetMultiMedias())
            {
                map[mm.ID.Value] = mm;
                if (mm.MediaFile is not null)
                {
                    string primary = ResolveResFilePath(resFile.DirPath, resFile.BaseLoc, mm.MediaFile.Value);
                    string fallback = ResolveResFilePath(resFile.DirPath, null, mm.MediaFile.Value);
                    if (primary.Length > 0)
                        _mediaPaths[mm.ID.Value] = (primary, fallback);
                }
            }
        }
    }

    /// <summary>按 ID 获取多媒体资源</summary>
    public CT_MultiMedia? GetMultiMedia(long id)
    {
        GetMultiMediaMap().TryGetValue(id, out var mm);
        return mm;
    }

    /// <summary>
    /// 获取媒体文件在包内的绝对路径（已按 Res/@BaseLoc 规则解析）。
    /// <para>资源未登记或未声明 MediaFile 时返回 null。</para>
    /// </summary>
    public string? GetMediaFilePath(long id)
    {
        GetMultiMediaMap();
        return _mediaPaths.TryGetValue(id, out var paths) ? paths.Primary : null;
    }

    /// <summary>获取图像资源的二进制数据</summary>
    public byte[]? GetImageData(CT_MultiMedia mm)
    {
        if (mm.MediaFile is null) return null;

        // ① 按解析出的包内绝对路径取字节
        //    （支持页级 Page_M/Res/ 资源，以及文档级 BaseLoc="Res" 组合）
        GetMultiMediaMap();
        if (_mediaPaths.TryGetValue(mm.ID.Value, out var paths))
        {
            var bytes = GetRawByPath(paths.Primary);
            if (bytes is not null) return DecodeIfNeeded(bytes);

            // BaseLoc 指向的目录缺失时回退到「资源文件目录/MediaFile」（宽容策略）
            if (!string.Equals(paths.Fallback, paths.Primary, StringComparison.Ordinal))
            {
                bytes = GetRawByPath(paths.Fallback);
                if (bytes is not null) return DecodeIfNeeded(bytes);
            }
        }

        // ② 回退：文档级 Res 目录（保持历史行为）
        var resDir = _docDir.ObtainRes();
        return DecodeIfNeeded(resDir.GetResource(mm.MediaFile.GetFileName()));
    }

    /// <summary>
    /// 获取图像资源的原始字节（不解码 JBIG2、不重编码）——供 P1-R12 原始流提取使用。
    /// </summary>
    public byte[]? GetRawImageData(long id)
    {
        GetMultiMediaMap();
        if (_mediaPaths.TryGetValue(id, out var paths))
        {
            var bytes = GetRawByPath(paths.Primary);
            if (bytes is not null) return bytes;
            if (!string.Equals(paths.Fallback, paths.Primary, StringComparison.Ordinal))
            {
                bytes = GetRawByPath(paths.Fallback);
                if (bytes is not null) return bytes;
            }
        }
        if (_multiMediaMap is not null && _multiMediaMap.TryGetValue(id, out var mm) && mm.MediaFile is not null)
            return _docDir.ObtainRes().GetResource(mm.MediaFile.GetFileName());
        return null;
    }

    /// <summary>J1：JBIG2 原始字节解码为 PNG（Java ResourceManage.readJB2 等价点）；非 JBIG2 原样返回。</summary>
    private static byte[]? DecodeIfNeeded(byte[]? raw)
    {
        if (raw is null || !Jb2ImageDecoder.IsJbig2(raw)) return raw;
        return Jb2ImageDecoder.TryDecodeToPng(raw) ?? raw;
    }

    // ── 颜色空间资源 ─────────────────────────────────────────

    private bool _colorSpaceMapIncludesPageRes;
    /// <summary>颜色空间 ID → 其所在资源文件（用于解析 Profile 相对路径）。</summary>
    private readonly Dictionary<long, ResFile> _colorSpaceSources = new();

    /// <summary>获取所有颜色空间（ID → CT_ColorSpace）。公共/文档资源优先，页面资源按需补充。</summary>
    public Dictionary<long, CT_ColorSpace> GetColorSpaceMap()
    {
        if (_colorSpaceMap is null)
        {
            _colorSpaceMap = new Dictionary<long, CT_ColorSpace>();
            AddColorSpaces(_colorSpaceMap, CommonResFiles);
        }
        if (!_colorSpaceMapIncludesPageRes)
        {
            foreach (var resFile in ResFiles)
            {
                if (CommonResFiles.Contains(resFile)) continue;
                AddColorSpaces(_colorSpaceMap, new[] { resFile });
            }
            _colorSpaceMapIncludesPageRes = true;
        }
        return _colorSpaceMap;
    }

    private void AddColorSpaces(Dictionary<long, CT_ColorSpace> map, IEnumerable<ResFile> files)
    {
        foreach (var resFile in files)
            foreach (var cs in resFile.Res.GetColorSpaces())
                if (cs.ID is not null)
                {
                    map[(long)cs.ID] = cs;
                    _colorSpaceSources[(long)cs.ID] = resFile;
                }
    }

    /// <summary>
    /// 读取颜色空间引用的 ICC Profile 字节（用于完整 ICC→sRGB 转换）。
    /// <para>Profile 路径按与 MediaFile 相同的 Res/@BaseLoc 规则解析；文件缺失/读取失败返回 null。</para>
    /// </summary>
    public byte[]? GetColorSpaceProfileBytes(STRefID? id)
    {
        if (id is null) return null;
        long key = (long)id;
        var profile = GetColorSpace(id)?.Profile;
        if (string.IsNullOrWhiteSpace(profile) || !_colorSpaceSources.TryGetValue(key, out var resFile))
            return null;
        var path = ResolveResFilePath(resFile.DirPath, resFile.BaseLoc, profile!);
        if (path.Length == 0) return null;
        var bytes = GetRawByPath(path);
        if (bytes is not null) return bytes;
        var fallback = ResolveResFilePath(resFile.DirPath, null, profile!);
        return fallback == path ? null : GetRawByPath(fallback);
    }

    /// <summary>
    /// 读取字体资源引用 <c>FontFile</c> 的字节（用于内嵌/子集字体的位图渲染，对齐 Go MatchFontFiles / Java AWTMaker）。
    /// <para>路径按与 MediaFile/Profile 相同的 Res/@BaseLoc 规则解析；文件缺失/读取失败返回 null。</para>
    /// </summary>
    // 内嵌字体字节按 CT_Font 实例缓存：渲染每个文字图元都会请求同一字体的子集字节，
    // 未缓存时每次都要走路径解析 + 读盘 + 重新分配 byte[]（既慢又让上层按字节引用的
    // 哈希/类型面缓存全部失效）。字体字节不可变，直接共享引用安全。
    private readonly System.Collections.Concurrent.ConcurrentDictionary<CT_Font, byte[]?> _fontFileBytesCache
        = new(ReferenceEqualityComparer.Instance);

    public byte[]? GetFontFileBytes(CT_Font font)
    {
        if (_fontFileBytesCache.TryGetValue(font, out var cached)) return cached;
        var file = font.FontFile;
        if (string.IsNullOrWhiteSpace(file?.Value) || !_fontSources.TryGetValue(font, out var resFile))
            return null;
        var path = ResolveResFilePath(resFile.DirPath, resFile.BaseLoc, file!.Value);
        if (path.Length == 0) return null;
        var bytes = GetRawByPath(path);
        if (bytes is null)
        {
            var fallback = ResolveResFilePath(resFile.DirPath, null, file.Value);
            bytes = fallback == path ? null : GetRawByPath(fallback);
        }
        // 仅在解析出字节后写缓存（资源文件表可能尚未就绪时不要固化 null）
        if (bytes is not null) _fontFileBytesCache[font] = bytes;
        return bytes;
    }

    /// <summary>
    /// 按 ID 获取颜色空间；ID 为 null 时返回 null（调用方按默认 RGB 处理）。
    /// </summary>
    public CT_ColorSpace? GetColorSpace(STRefID? id)
    {
        if (id is null) return null;
        GetColorSpaceMap().TryGetValue((long)id, out var cs);
        return cs;
    }

    // ── 绘制参数资源（DrawParam：透明度 / 可见性 / 混合模式）──

    private bool _drawParamMapIncludesPageRes;

    /// <summary>获取所有绘制参数（ID → CT_DrawParam）。公共/文档资源优先，页面资源按需补充。</summary>
    public Dictionary<long, CT_DrawParam> GetDrawParamMap()
    {
        if (_drawParamMap is null)
        {
            _drawParamMap = new Dictionary<long, CT_DrawParam>();
            AddDrawParams(_drawParamMap, CommonResFiles);
        }
        if (!_drawParamMapIncludesPageRes)
        {
            foreach (var resFile in ResFiles)
            {
                if (CommonResFiles.Contains(resFile)) continue;
                AddDrawParams(_drawParamMap, new[] { resFile });
            }
            _drawParamMapIncludesPageRes = true;
        }
        return _drawParamMap;
    }

    private static void AddDrawParams(Dictionary<long, CT_DrawParam> map, IEnumerable<ResFile> files)
    {
        foreach (var resFile in files)
            foreach (var dp in resFile.Res.GetDrawParams())
                if (long.TryParse(dp.Id, out var id)) map[id] = dp;
    }

    /// <summary>
    /// 按 ID 获取绘制参数；ID 为 null 时返回 null。
    /// </summary>
    public CT_DrawParam? GetDrawParam(STRefID? id)
    {
        if (id is null) return null;
        GetDrawParamMap().TryGetValue((long)id, out var dp);
        return dp;
    }

    /// <summary>
    /// 按 ID 解析绘制参数并沿 ParentID 链合并继承属性（GB/T 33190 §8.1.2）。
    /// 返回的合并结果不写入资源池。
    /// </summary>
    public CT_DrawParam? GetDrawParamResolved(STRefID? id)
    {
        if (id is null) return null;
        long key = (long)id;
        _drawParamResolvedCache ??= new System.Collections.Concurrent.ConcurrentDictionary<long, DrawParamResolution>();
        // 同一 reader 内资源池稳定；缓存完整继承链结果，避免每个图元重复重建字典。
        return _drawParamResolvedCache.GetOrAdd(key, k =>
            new DrawParamResolution(DrawParamResolver.Resolve(GetDrawParamMap().Values, new STRefID(k)))).Value;
    }

    // ── 矢量图像资源（CompositeGraphicUnit：复合对象引用）─────

    private bool _compositeMapIncludesPageRes;

    private static void AddComposites(Dictionary<long, CT_VectorG> map, IEnumerable<ResFile> files)
    {
        foreach (var resFile in files)
            foreach (var vg in resFile.Res.GetCompositeGraphicUnits())
                if (vg.ID is not null) map[(long)vg.ID] = vg;
    }

    /// <summary>获取所有矢量图像资源（ID → CT_VectorG）。公共/文档资源优先，页面资源按需补充。</summary>
    public Dictionary<long, CT_VectorG> GetCompositeGraphicUnitMap()
    {
        if (_compositeMap is null)
        {
            _compositeMap = new Dictionary<long, CT_VectorG>();
            AddComposites(_compositeMap, CommonResFiles);
        }
        if (!_compositeMapIncludesPageRes)
        {
            foreach (var resFile in ResFiles)
            {
                if (CommonResFiles.Contains(resFile)) continue;
                AddComposites(_compositeMap, new[] { resFile });
            }
            _compositeMapIncludesPageRes = true;
        }
        return _compositeMap;
    }

    /// <summary>
    /// 按 ID 获取矢量图像资源（复合对象 <c>CompositeObject</c> 经 <c>ResourceID</c> 引用）；
    /// ID 为 null 或不存在时返回 null。
    /// </summary>
    public CT_VectorG? GetCompositeGraphicUnit(STRefID? id)
    {
        if (id is null) return null;
        GetCompositeGraphicUnitMap().TryGetValue((long)id, out var vg);
        return vg;
    }

    // ── 包内路径工具 ─────────────────────────────────────────

    /// <summary>
    /// 文档目录在包内的绝对路径（如 <c>/Doc_0</c>）；
    /// 未挂载于包根时为空串（此时所有路径以文档目录为基准）。
    /// </summary>
    private string DocPkgPath
    {
        get
        {
            if (_docDir.Parent is null) return string.Empty;
            string abs = _docDir.GetAbsolutePath();     // 形如 "/ROOT/Doc_0"
            const string rootPrefix = "/ROOT";
            return abs.StartsWith(rootPrefix, StringComparison.Ordinal)
                ? abs[rootPrefix.Length..]
                : abs;
        }
    }

    /// <summary>文档目录名（如 <c>Doc_0</c>）；未挂载于包根时为空串。</summary>
    private string DocPkgName
    {
        get
        {
            string p = DocPkgPath.TrimEnd('/');
            int idx = p.LastIndexOf('/');
            return idx < 0 ? p : p[(idx + 1)..];
        }
    }

    /// <summary>规范化包内路径（消除 "." 与 ".."，统一以 "/" 开头）。</summary>
    private static string NormalizeAbs(string path)
    {
        var parts = new List<string>();
        foreach (var seg in path.Replace('\\', '/').Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(seg);
        }
        return "/" + string.Join("/", parts);
    }

    /// <summary>
    /// 以基准目录拼接包内绝对路径：
    /// <list type="bullet">
    /// <item>loc 以 "/" 开头 → 视为包内绝对路径，直接采用；</item>
    /// <item>loc 以文档目录名开头（如 <c>Doc_0/PublicRes.xml</c>）→ 视为包根相对路径，
    ///       避免与基准目录拼接后出现 <c>Doc_0/Doc_0/…</c> 前缀重复；</item>
    /// <item>其余 → 相对基准目录拼接。</item>
    /// </list>
    /// </summary>
    private static string CombinePkg(string baseAbs, string loc, string docName)
    {
        string p = (loc ?? string.Empty).Trim().Replace('\\', '/');
        if (p.Length == 0) return NormalizeAbs(baseAbs);
        if (p.StartsWith('/')) return NormalizeAbs(p);

        if (docName.Length > 0 &&
            (VirtualContainer.Compatibility.PathEquals(p, docName) ||
             VirtualContainer.Compatibility.PathStartsWith(p, docName + "/")))
        {
            return NormalizeAbs("/" + p);
        }

        return NormalizeAbs(baseAbs.TrimEnd('/') + "/" + p);
    }

    /// <summary>取路径所在目录（包内绝对路径，以 "/" 结尾或为 "/"）。</summary>
    private static string DirOfPath(string path)
    {
        string p = path.Replace('\\', '/').TrimEnd('/');
        int idx = p.LastIndexOf('/');
        return idx < 0 ? "/" : p[..(idx + 1)];
    }

    /// <summary>
    /// 解析资源文件内声明的文件路径（GB/T 33190-2016 §7.9 BaseLoc 规则）：
    /// <list type="bullet">
    /// <item>声明为绝对路径（以 "/" 开头）→ 直接采用；</item>
    /// <item>BaseLoc 为绝对路径 → 以 BaseLoc 为基准；</item>
    /// <item>BaseLoc 为相对路径 → 以「资源文件目录/BaseLoc」为基准；</item>
    /// <item>无 BaseLoc → 以资源文件所在目录为基准。</item>
    /// </list>
    /// 对齐 Java ofdrw <c>ResourceManage#abs</c> 与 ofdgo <c>resolveResourcePath</c>。
    /// </summary>
    private static string ResolveResFilePath(string resDir, string? baseLoc, string loc)
    {
        string p = (loc ?? string.Empty).Trim().Replace('\\', '/');
        if (p.Length == 0) return string.Empty;
        if (p.StartsWith('/')) return NormalizeAbs(p);

        string dir = resDir;
        if (!string.IsNullOrWhiteSpace(baseLoc))
        {
            string b = baseLoc.Trim().Replace('\\', '/');
            dir = b.StartsWith('/')
                ? NormalizeAbs(b)
                : NormalizeAbs(dir.TrimEnd('/') + "/" + b);
        }
        return NormalizeAbs(dir.TrimEnd('/') + "/" + p);
    }

    /// <summary>
    /// 将包内绝对路径解析为「容器 + 文件名」。
    /// <para>挂载于包根时以包根为基准，否则以文档目录为基准。</para>
    /// </summary>
    private (VirtualContainer? Container, string FileName) ResolveInPackage(string absPath)
    {
        var parts = absPath.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return (null, string.Empty);

        VirtualContainer current = _docDir.Parent ?? _docDir;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var child = current.GetContainer(parts[i]);
            if (child is null) return (null, string.Empty);
            current = child;
        }
        return (current, parts[^1]);
    }

    /// <summary>按包内绝对路径读取二进制内容（图像等）。</summary>
    private byte[]? GetRawByPath(string absPath)
    {
        var (container, fileName) = ResolveInPackage(absPath);
        return container?.GetRaw(fileName);
    }
}
