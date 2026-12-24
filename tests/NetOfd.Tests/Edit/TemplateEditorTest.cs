using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using NetOfd.Core.BasicStructure.PageObj.Layer;
using NetOfd.Layout;
using NetOfd.Layout.Edit;
using NetOfd.Layout.Element;
using Xunit;

namespace NetOfd.Tests.Edit;

/// <summary>K4：模板编辑 API（对齐 Go ofdgo Editor 模板族）。</summary>
public class TemplateEditorTest
{
    private static byte[] Build()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tpl_{Guid.NewGuid():N}.ofd");
        using (var doc = new OFDDoc(path))
        {
            for (int i = 0; i < 2; i++)
            {
                doc.AddPage();
                doc.Add(new Paragraph($"K4 第{i + 1}页"));
            }
            doc.Close();
        }
        return File.ReadAllBytes(path);
    }

    private static XElement PageXml(byte[] ofd, int page)
    {
        var map = ZipMapIO.ReadZip(ofd);
        var loc = $"Doc_0/Pages/Page_{page}/Content.xml";
        return XElement.Parse(Encoding.UTF8.GetString(map[loc]));
    }

    [Fact]
    public void CreateBindSetZOrderUnbindRenameDelete()
    {
        var src = Build();
        var map = ZipMapIO.ReadZip(src);

        var id = OfdTemplateEditor.CreateFromPage(map, 0, "K4 模板", LayerType.Background_Template);
        Assert.True(id > 0);
        var tpl = Assert.Single(OfdTemplateEditor.List(map));
        Assert.Equal(id, tpl.Id);
        Assert.Equal("K4 模板", tpl.Name);
        Assert.Equal(LayerType.Background_Template, tpl.ZOrder);
        Assert.EndsWith("/Content.xml", tpl.BaseLoc);

        OfdTemplateEditor.Bind(map, 1, id, LayerType.Foreground_Template);
        var refNode = PageXml(ZipMapIO.WriteZipToBytes(map), 1).Descendants()
            .Single(e => e.Name.LocalName == "Template");
        Assert.Equal(id.ToString(), refNode.Attribute("TemplateID")!.Value);
        Assert.Equal("Foreground_Template", refNode.Attribute("ZOrder")!.Value);

        Assert.True(OfdTemplateEditor.SetPageZOrder(map, 1, id, LayerType.Body_Template));
        refNode = PageXml(ZipMapIO.WriteZipToBytes(map), 1).Descendants()
            .Single(e => e.Name.LocalName == "Template");
        Assert.Equal("Body_Template", refNode.Attribute("ZOrder")!.Value);

        Assert.True(OfdTemplateEditor.Rename(map, id, "重命名模板"));
        Assert.Equal("重命名模板", Assert.Single(OfdTemplateEditor.List(map)).Name);

        Assert.True(OfdTemplateEditor.Unbind(map, 1, id));
        Assert.DoesNotContain(PageXml(ZipMapIO.WriteZipToBytes(map), 1).Descendants(),
            e => e.Name.LocalName == "Template");

        Assert.True(OfdTemplateEditor.Delete(map, id));
        Assert.Empty(OfdTemplateEditor.List(map));
        Assert.DoesNotContain(map.Keys, k => k.Contains($"/Tpl_{id}/"));
    }

    [Fact]
    public void Bind_UnknownTemplate_Throws()
    {
        var map = ZipMapIO.ReadZip(Build());
        Assert.Throws<InvalidOperationException>(() => OfdTemplateEditor.Bind(map, 0, 9999, LayerType.Background));
        Assert.Throws<ArgumentOutOfRangeException>(() => OfdTemplateEditor.Bind(map, 99, 1, LayerType.Background));
    }

    [Fact]
    public void DoubleBind_IsIdempotent()
    {
        var map = ZipMapIO.ReadZip(Build());
        var id = OfdTemplateEditor.CreateFromPage(map, 0, null, LayerType.Background);
        OfdTemplateEditor.Bind(map, 0, id, LayerType.Background);
        OfdTemplateEditor.Bind(map, 0, id, LayerType.Foreground);
        var page = PageXml(ZipMapIO.WriteZipToBytes(map), 0);
        Assert.Single(page.Descendants(), e => e.Name.LocalName == "Template");
    }
}
