using System.Text;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.Doc.Permission;
using NetOfd.Core.BasicStructure.OFD;

namespace NetOfd.Layout.Edit;

/// <summary>
/// OFD 文档首选项/权限编辑器：在已有 Document.xml 中写入或移除
/// <c>VPreferences</c> / <c>Permissions</c> 节点。
/// <para>对应 Java: <c>Document.setVPreferences</c> / <c>Document.setPermissions</c>。</para>
/// <para>不改动页面、资源与签名描述；仅重写 Document.xml，因此不影响已有签名摘要
/// （签名引用的是页面/签名值文件，不含 Document.xml；若文档对 Document.xml 另有摘要引用，
/// 调用方应自行评估）。</para>
/// </summary>
public static class OfdPreferencesEditor
{
    // ── 字节重载 ──────────────────────────────────────────────
    public static byte[] SetVPreferences(byte[] inputOfd, CT_VPreferences preferences)
    {
        var map = ZipMapIO.ReadZip(inputOfd);
        SetVPreferencesCore(map, preferences);
        return ZipMapIO.WriteZipToBytes(map);
    }

    public static byte[] SetPermissions(byte[] inputOfd, CT_Permission permissions)
    {
        var map = ZipMapIO.ReadZip(inputOfd);
        SetPermissionsCore(map, permissions);
        return ZipMapIO.WriteZipToBytes(map);
    }

    public static byte[] SetPreferences(byte[] inputOfd, CT_VPreferences? preferences, CT_Permission? permissions)
    {
        var map = ZipMapIO.ReadZip(inputOfd);
        if (preferences is not null) SetVPreferencesCore(map, preferences);
        if (permissions is not null) SetPermissionsCore(map, permissions);
        return ZipMapIO.WriteZipToBytes(map);
    }

    // ── 文件重载 ──────────────────────────────────────────────
    public static void SetVPreferences(string inputPath, string outputPath, CT_VPreferences preferences)
    {
        var map = ZipMapIO.ReadZip(inputPath);
        SetVPreferencesCore(map, preferences);
        ZipMapIO.WriteZip(outputPath, map);
    }

    public static void SetPermissions(string inputPath, string outputPath, CT_Permission permissions)
    {
        var map = ZipMapIO.ReadZip(inputPath);
        SetPermissionsCore(map, permissions);
        ZipMapIO.WriteZip(outputPath, map);
    }

    public static void SetPreferences(string inputPath, string outputPath,
        CT_VPreferences? preferences, CT_Permission? permissions)
    {
        var map = ZipMapIO.ReadZip(inputPath);
        if (preferences is not null) SetVPreferencesCore(map, preferences);
        if (permissions is not null) SetPermissionsCore(map, permissions);
        ZipMapIO.WriteZip(outputPath, map);
    }

    // ── 会话核心 ──────────────────────────────────────────────
    internal static void SetVPreferencesCore(Dictionary<string, byte[]> map, CT_VPreferences preferences)
    {
        if (preferences is null) throw new ArgumentNullException(nameof(preferences));
        var (path, document) = LoadDocument(map);
        document.VPreferences = preferences;
        map[path] = ZipMapIO.ToUtf8Bytes(document.Element);
    }

    internal static void SetPermissionsCore(Dictionary<string, byte[]> map, CT_Permission permissions)
    {
        if (permissions is null) throw new ArgumentNullException(nameof(permissions));
        var (path, document) = LoadDocument(map);
        document.Permissions = permissions;
        map[path] = ZipMapIO.ToUtf8Bytes(document.Element);
    }

    internal static void RemoveVPreferencesCore(Dictionary<string, byte[]> map)
    {
        var (path, document) = LoadDocument(map);
        document.VPreferences = null;
        map[path] = ZipMapIO.ToUtf8Bytes(document.Element);
    }

    internal static void RemovePermissionsCore(Dictionary<string, byte[]> map)
    {
        var (path, document) = LoadDocument(map);
        document.Permissions = null;
        map[path] = ZipMapIO.ToUtf8Bytes(document.Element);
    }

    private static (string Path, Document Document) LoadDocument(Dictionary<string, byte[]> map)
    {
        if (!map.TryGetValue("OFD.xml", out var ofdBytes))
            throw new InvalidOperationException("错误的OFD结构，缺少 OFD.xml 文件");
        var ofdRoot = new OFDRoot(XDocument.Parse(Encoding.UTF8.GetString(ofdBytes)).Root!);
        var docLoc = ofdRoot.GetFirstDocBody()?.DocRoot?.Value ?? "Doc_0/Document.xml";
        var path = ZipMapIO.Normalize(docLoc);
        if (!map.TryGetValue(path, out var docBytes))
            throw new InvalidOperationException($"错误的OFD结构，缺少文档描述文件 {path}");
        return (path, new Document(XDocument.Parse(Encoding.UTF8.GetString(docBytes)).Root!));
    }
}
