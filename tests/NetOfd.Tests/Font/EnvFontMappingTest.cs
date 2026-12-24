using System;
using System.IO;
using NetOfd.Font;
using NetOfd.Font.Managed;
using Xunit;

namespace NetOfd.Tests.Font;

/// <summary>对齐 Java EnvFont.setMapping/load 与 TrueTypeCollection.getFontAtIndex。</summary>
public class EnvFontMappingTest
{
    [Fact]
    public void SetMapping_OverridesLookup_AndSurvivesClearCache()
    {
        string font = @"C:\Windows\Fonts\arial.ttf";
        if (!File.Exists(font)) return; // 仅 Windows 验证

        EnvFont.ClearCache();
        EnvFont.SetMapping("netofd-test-alias", font);
        Assert.Equal(font, EnvFont.FindFontFile("netofd-test-alias"));
        EnvFont.ClearCache();
        Assert.Equal(font, EnvFont.FindFontFile("NETOFD-TEST-ALIAS"));
    }

    [Fact]
    public void Load_Directory_RegistersFontFileNames()
    {
        string dir = Path.Combine(Path.GetTempPath(), "netofd_font_map_dir");
        Directory.CreateDirectory(dir);
        string src = @"C:\Windows\Fonts\arial.ttf";
        if (!File.Exists(src)) return; // 仅 Windows 验证
        string dst = Path.Combine(dir, "NetOfdLoadProbe.ttf");
        File.Copy(src, dst, true);
        try
        {
            EnvFont.Load(dir);
            Assert.Equal(dst, EnvFont.FindFontFile("netofdloadprobe"));
        }
        finally { File.Delete(dst); }
    }

    [Fact]
    public void Ttc_FaceIndex_SelectsDifferentFace_AndRejectsOutOfRange()
    {
        string ttc = @"C:\Windows\Fonts\cambria.ttc";
        if (!File.Exists(ttc)) return; // 非 Windows 环境跳过
        byte[] data = File.ReadAllBytes(ttc);
        int count = SfntFont.GetFaceCount(data);
        Assert.True(count >= 2, $"cambria.ttc 应至少含 2 个 face，实际 {count}");

        var f0 = SfntFont.Parse(data, 0);
        var f1 = SfntFont.Parse(data, 1);
        Assert.True(f0.NumGlyphs > 0 && f1.NumGlyphs > 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => SfntFont.Parse(data, count));
        Assert.Throws<ArgumentOutOfRangeException>(() => SfntFont.Parse(File.ReadAllBytes(@"C:\Windows\Fonts\arial.ttf"), 1));
    }
}
