using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace NetOfd.Tool;

/// <summary>
/// OFD 未用资源裁剪（对齐 Go ofdgo <c>compactResourceReferences</c> 的安全子集）。
/// <para>
/// 仅删除 <c>**/Res/**</c> 下未被任何包内 XML 以文件名引用的资源文件。出于安全，遇到下列任一情况
/// 整体跳过（原样返回）：签名描述文件、版本文件（Versions.xml / Version_N）、多文档（多个 Doc_N）。
/// 这样不会破坏签名摘要引用、历史版本资源与多文档共享资源。
/// </para>
/// </summary>
public static class OfdResourcePruner
{
    /// <summary>裁剪未引用资源，返回新 OFD 字节（无需裁剪时返回原字节引用）。</summary>
    public static byte[] Prune(byte[] inputOfd)
    {
        var map = OfdZip.ReadZip(inputOfd);
        var count = PruneCore(map);
        return count == 0 ? inputOfd : OfdZip.WriteZip(map);
    }

    /// <summary>裁剪未引用资源并写出文件；返回删除的条目数。</summary>
    public static int Prune(string inputPath, string outputPath)
    {
        var map = OfdZip.ReadZip(inputPath);
        var count = PruneCore(map);
        File.WriteAllBytes(outputPath, OfdZip.WriteZip(map));
        return count;
    }

    private static int PruneCore(Dictionary<string, byte[]> map)
    {
        // 安全闸门：签名/版本/多文档一律跳过，避免破坏摘要引用与历史版本。
        if (map.Keys.Any(k => k.EndsWith("Signature.xml", StringComparison.OrdinalIgnoreCase)
            || k.EndsWith("Signatures.xml", StringComparison.OrdinalIgnoreCase)
            || k.EndsWith("Versions.xml", StringComparison.OrdinalIgnoreCase)
            || k.Contains("/Version_", StringComparison.OrdinalIgnoreCase)))
            return 0;
        var docRoots = map.Keys.Count(k => k.EndsWith("/Document.xml", StringComparison.OrdinalIgnoreCase)
            || k.Equals("Document.xml", StringComparison.OrdinalIgnoreCase));
        if (docRoots > 1) return 0;

        // 收集所有 XML 中出现的 token（属性值 + 元素文本）：文件名/相对 loc 均会被覆盖。
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in map.Where(kv => kv.Key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            XElement root;
            try
            {
                using var ms = new MemoryStream(kv.Value);
                root = XElement.Load(ms);
            }
            catch { continue; }
            foreach (var el in root.DescendantsAndSelf())
            {
                foreach (var a in el.Attributes())
                {
                    AddTokens(referenced, a.Value);
                    // 属性名本身（如 ImageMask="11"）也加入，避免误判为孤立资源名
                    AddTokens(referenced, a.Name.LocalName);
                }
                if (!el.HasElements && !string.IsNullOrWhiteSpace(el.Value)) AddTokens(referenced, el.Value);
            }
        }

        int removed = 0;
        foreach (var key in map.Keys.Where(k =>
            k.IndexOf("/Res/", StringComparison.OrdinalIgnoreCase) >= 0
            || k.StartsWith("Res/", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var name = Path.GetFileName(key.Replace('\\', '/'));
            if (string.IsNullOrEmpty(name)) continue;
            if (referenced.Contains(name)) continue;
            if (map.Remove(key)) removed++;
        }
        return removed;
    }

    private static void AddTokens(HashSet<string> set, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var token in text.Split(new[] { '/', '\\', ' ', '\t', '\r', '\n', '"', '\'', ',' },
                     StringSplitOptions.RemoveEmptyEntries))
            {
                set.Add(token);
                var dot = token.LastIndexOf('.');
                if (dot > 0) set.Add(token.Substring(dot + 1));
            }
    }
}
