using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core;
using NetOfd.Core.BasicStructure.Doc;
using NetOfd.Core.BasicStructure.Doc.Permission;
using NetOfd.Core.BasicStructure.Doc.VPreferences;
using ZoomLayout = NetOfd.Core.BasicStructure.Doc.VPreferences.PageLayout;
using NetOfd.Layout;
using NetOfd.Layout.Edit;
using NetOfd.Reader;
using Xunit;

namespace NetOfd.Tests.Edit;

/// <summary>
/// K5：文档视图首选项（VPreferences）与权限声明（Permissions）写入 API。
/// 对齐 Java Document.setVPreferences / setPermissions。
/// </summary>
public class PreferencesEditTest
{
    private static byte[] BuildBase()
    {
        string path = Path.Combine(Path.GetTempPath(), $"pref_base_{Guid.NewGuid():N}.ofd");
        using (var doc = new OFDDoc(path))
        {
            doc.AddPage();
            doc.Add(new NetOfd.Layout.Element.Paragraph("K5 首选项基线"));
            doc.Close();
        }
        return File.ReadAllBytes(path);
    }

    private static XElement DocumentXml(byte[] ofd)
    {
        using var ms = new MemoryStream(ofd);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        var entry = zip.GetEntry("Doc_0/Document.xml")!;
        using var s = entry.Open();
        return XDocument.Load(s).Root!;
    }

    private static Document DocumentModel(byte[] ofd) => new(DocumentXml(ofd));

    [Fact]
    public void SetVPreferences_WritesAndReadsBack_WithStandardOrder()
    {
        var src = BuildBase();
        var pref = new CT_VPreferences();
        pref.PageMode = PageMode.UseOutlines;
        pref.PageLayout = ZoomLayout.TwoColumnL;
        pref.HideToolbar = true;
        pref.SetZoomScale(1.25);

        var bytes = OfdPreferencesEditor.SetVPreferences(src, pref);
        var doc = DocumentModel(bytes);

        Assert.NotNull(doc.VPreferences);
        Assert.Equal(PageMode.UseOutlines, doc.VPreferences!.PageMode);
        Assert.Equal(ZoomLayout.TwoColumnL, doc.VPreferences.PageLayout);
        Assert.True(doc.VPreferences.HideToolbar);
        Assert.NotNull(doc.VPreferences.GetZoomScale());
        Assert.Equal("1.25", doc.VPreferences.GetZoomScale()!.Element.Value);

        // 标准顺序：VPreferences 必须位于 Pages 之前
        var names = DocumentXml(bytes).Elements().Select(e => e.Name.LocalName).ToList();
        Assert.True(names.IndexOf("VPreferences") < names.IndexOf("Pages"));
        // 页面内容不被破坏
        Assert.Single(DocumentXml(bytes).Descendants(), e => e.Name.LocalName == "Page");
    }

    [Fact]
    public void SetPermissions_WritesAndReaderReadsBack()
    {
        var src = BuildBase();
        var perm = new CT_Permission();
        perm.Edit = false;
        perm.Export = false;
        perm.CopyText = false;
        perm.SetPrint(false, 0);
        perm.SetValidPeriod("2026-01-01T00:00:00", "2026-12-31T23:59:59");

        var bytes = OfdPreferencesEditor.SetPermissions(src, perm);
        var doc = DocumentModel(bytes);

        Assert.NotNull(doc.Permissions);
        Assert.False(doc.Permissions!.Edit);
        Assert.False(doc.Permissions.Export);
        Assert.False(doc.Permissions.CopyText);
        Assert.False(doc.Permissions.PrintPermission!.Printable);
        Assert.Equal(0, doc.Permissions.PrintPermission.Copies);
        Assert.Equal("2026-01-01T00:00:00", doc.Permissions.ValidPeriod!.StartDate);

        // Reader 便捷 API 也能读回
        string path = Path.Combine(Path.GetTempPath(), $"pref_{Guid.NewGuid():N}.ofd");
        File.WriteAllBytes(path, bytes);
        using var reader = new OFDReader(path);
        var perms = reader.Permissions();
        Assert.True(perms.Declared);
        Assert.False(perms.Edit);
        Assert.False(perms.Printable);
        Assert.Equal("2026-12-31T23:59:59", perms.ValidTo);
    }

    [Fact]
    public void SetPreferences_SessionApi_ReplacesWithoutDuplicateNodes()
    {
        var src = BuildBase();
        using (var session = OfdEditSession.Open(src))
        {
            session.SetPreferences(
                new CT_VPreferences { HideMenubar = true },
                new CT_Permission { Edit = false, Watermark = false });
            session.SetPermissions(new CT_Permission { Edit = true });  // 再次写入应替换而非追加
            var bytes = session.Save();

            var doc = DocumentModel(bytes);
            Assert.NotNull(doc.VPreferences);
            Assert.True(doc.VPreferences!.HideMenubar);
            Assert.True(doc.Permissions!.Edit);
            Assert.True(doc.Permissions.Watermark); // 默认 true
            Assert.Single(DocumentXml(bytes).Elements(), e => e.Name.LocalName == "Permissions");
            Assert.Single(DocumentXml(bytes).Elements(), e => e.Name.LocalName == "VPreferences");
        }
    }

    [Fact]
    public void Remove_Preferences_And_Permissions()
    {
        var src = BuildBase();
        var pref = new CT_VPreferences { HideWindowUI = true };
        var perm = new CT_Permission { Signature = false };
        var bytes = OfdPreferencesEditor.SetPreferences(src, pref, perm);

        using (var session = OfdEditSession.Open(bytes))
        {
            session.RemoveVPreferences();
            session.RemovePermissions();
            bytes = session.Save();
        }

        var doc = DocumentModel(bytes);
        Assert.Null(doc.VPreferences);
        Assert.Null(doc.Permissions);
        Assert.DoesNotContain(DocumentXml(bytes).Elements(), e => e.Name.LocalName == "VPreferences");
        Assert.DoesNotContain(DocumentXml(bytes).Elements(), e => e.Name.LocalName == "Permissions");
        Assert.Single(DocumentXml(bytes).Descendants(), e => e.Name.LocalName == "Page");
    }

    [Fact]
    public void Model_RoundTrip_StandaloneXml()
    {
        var perm = new CT_Permission();
        perm.Annot = false;
        perm.Signature = false;
        perm.PrintPermission = new Print(true, 3);
        perm.ValidPeriod = new ValidPeriod(null, "2027-01-01T00:00:00");

        var xml = perm.Element.ToString();
        var parsed = new CT_Permission(XDocument.Parse(xml).Root!);
        Assert.False(parsed.Annot);
        Assert.False(parsed.Signature);
        Assert.True(parsed.PrintPermission!.Printable);
        Assert.Equal(3, parsed.PrintPermission.Copies);
        Assert.Null(parsed.ValidPeriod!.StartDate);
        Assert.Equal("2027-01-01T00:00:00", parsed.ValidPeriod.EndDate);
    }
}
