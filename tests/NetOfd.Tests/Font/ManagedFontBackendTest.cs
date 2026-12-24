using NetOfd.Core.Rendering;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>纯托管字体后端接入 IFontBackend / 注册表验证。</summary>
public class ManagedFontBackendTest
{
    [Fact]
    public void Shape_Chinese_ProducesRealGlyphOutlines()
    {
        var backend = new ManagedFontBackend();
        var run = backend.Shape(new FontKey("Sans"), "中文", 12);
        Assert.NotNull(run);
        Assert.Equal(2, run!.Glyphs.Count);
        foreach (var g in run.Glyphs)
        {
            Assert.True(g.GlyphId != 0);
            Assert.NotEmpty(g.Segments);
            Assert.Contains(g.Segments, s => s.Verb == RasterVerb.Move);
            Assert.Contains(g.Segments, s => s.Verb == RasterVerb.Line);
            Assert.True(g.Advance > 0);
        }
    }

    /// <summary>
    /// CFF 回归：思源 OTF 的西文字形走 LocalSubrs(op19)+callsubr(op10)+SubrBias(107)。
    /// 曾经 Private Subrs 误读为 op51、SubrBias 首档写成 0，导致 A/B/a 轮廓全丢。
    /// </summary>
    [Fact]
    public void Shape_Latin_ProducesRealGlyphOutlines()
    {
        var backend = new ManagedFontBackend();
        foreach (string text in new[] { "A", "B", "a", "电子病历" })
        {
            var run = backend.Shape(new FontKey("Sans"), text, 12);
            Assert.NotNull(run);
            Assert.Equal(text.Length, run!.Glyphs.Count);
            foreach (var g in run.Glyphs)
            {
                Assert.True(g.Segments.Count > 4, $"'{text}' 字形轮廓退化：{g.Segments.Count} 段");
                Assert.Contains(g.Segments, s => s.Verb == RasterVerb.Move);
                Assert.True(g.Advance > 0);
            }
        }
    }

    [Fact]
    public void Shape_EmptyText_ReturnsEmptyRun()
    {
        var run = new ManagedFontBackend().Shape(new FontKey("Sans"), "", 12);
        Assert.NotNull(run);
        Assert.Empty(run!.Glyphs);
    }

    [Fact]
    public void Registry_ManagedFonts_ExposesFontsCapability()
    {
        DefaultRenderBackends.RegisterManagedFonts();
        var backends = RenderBackendRegistry.Create(DefaultRenderBackends.ManagedFonts);
        Assert.NotNull(backends.Fonts);
        Assert.Equal("managed-font", backends.Fonts!.Name);
        Assert.True(backends.Info().CanShapeFonts);
        Assert.True(backends.Info().CanRenderEps);
    }
}
