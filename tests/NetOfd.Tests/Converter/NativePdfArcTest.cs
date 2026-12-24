using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using NetOfd.Converter;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// P0-P2 回归：原生 PDF 链路（<see cref="NativePdfExporter"/>）的椭圆弧必须按
/// 端点参数算法（圆心求解 + ≤90° 单位弧 + 三次贝塞尔）输出，而不是修复前
/// 「以起终点中点为心画 16 段折线」的错误近似。
/// <para>
/// 同时校验与 Skia 链路共享的 <see cref="OfdArcConverter"/> 在 large/sweep/旋转/
/// 半径过小校正下的几何正确性（终点精确、弧线偏离弦）。
/// </para>
/// </summary>
[Collection("PdfSerial")]
public class NativePdfArcTest
{
    // ── 1. 共享转换器几何正确性 ─────────────────────────────────────────

    [Fact]
    public void Arc_Semicircle_ShouldProduceTwoCubicSegmentsReachingEnd()
    {
        var segs = OfdArcConverter.ToCubicSegments(0, 0, 50, 50, 0, true, true, 100, 0);
        Assert.Equal(2, segs.Count); // 180° → 2×90°
        Assert.All(segs, s => Assert.False(s.IsLine));
        var last = segs[^1];
        Assert.True(Math.Abs(last.X3 - 100) < 1e-6 && Math.Abs(last.Y3) < 1e-6,
            $"终点应为 (100,0)，实际 ({last.X3},{last.Y3})");
        // 弧应偏离弦（y≈±50，取决于 sweep 方向）
        double maxAbsY = segs.Max(s => Math.Max(Math.Abs(s.Y1), Math.Abs(s.Y2)));
        Assert.True(maxAbsY > 40, $"弧应偏离弦，最大 |y|≈50，实际 {maxAbsY}");
    }

    [Fact]
    public void Arc_SweepFlag_ShouldMirrorArcAboveBelowChord()
    {
        // 同样端点 (0,0)→(100,0)，sweep=true 与 false 应分别位于弦的两侧
        var cw = OfdArcConverter.ToCubicSegments(0, 0, 50, 50, 0, false, true, 100, 0);
        var ccw = OfdArcConverter.ToCubicSegments(0, 0, 50, 50, 0, false, false, 100, 0);
        double SumY(IReadOnlyList<OfdArcConverter.CubicSegment> s) =>
            s.Sum(x => x.Y1 + x.Y2 + x.Y3);
        Assert.True(SumY(cw) * SumY(ccw) < 0,
            "sweep=true/false 应生成位于弦两侧的弧");
    }

    [Fact]
    public void Arc_TooSmallRadius_ShouldBeScaledAndStillReachEnd()
    {
        // 半径 1 远不足以容纳 100 的弦，规范要求按比例放大到 λ 修正
        var segs = OfdArcConverter.ToCubicSegments(0, 0, 1, 1, 0, false, true, 100, 0);
        var last = segs[^1];
        Assert.True(Math.Abs(last.X3 - 100) < 1e-6 && Math.Abs(last.Y3) < 1e-6,
            $"半径修正后终点仍应精确，实际 ({last.X3},{last.Y3})");
        Assert.True(segs.Count >= 2, "放大后圆心角接近 180°，应至少 2 段");
    }

    [Fact]
    public void Arc_RotatedEllipse_ShouldEndExactlyAtTarget()
    {
        // 旋转 30° 的椭圆弧，终点必须精确（旧实现用参数角叠加会漂移）
        var segs = OfdArcConverter.ToCubicSegments(10, 20, 80, 40, 30, true, false, 150, 90);
        var last = segs[^1];
        Assert.True(Math.Abs(last.X3 - 150) < 1e-6 && Math.Abs(last.Y3 - 90) < 1e-6,
            $"旋转椭圆弧终点应为 (150,90)，实际 ({last.X3},{last.Y3})");
    }

    [Fact]
    public void Arc_Degenerate_ShouldEmitSingleLine()
    {
        var segs = OfdArcConverter.ToCubicSegments(5, 5, 0, 10, 0, true, true, 50, 50);
        Assert.Single(segs);
        Assert.True(segs[0].IsLine);
        Assert.True(Math.Abs(segs[0].X3 - 50) < 1e-9 && Math.Abs(segs[0].Y3 - 50) < 1e-9);
    }

    // ── 2. 原生 PDF 导出流确实输出贝塞尔 ────────────────────────────────

    [Fact]
    public void NativePdf_Semicircle_ShouldEmitBezierNotPolyline()
    {
        var ofd = BuildArcOfd("M 0 0 A 50 50 0 1 1 100 0 Z");
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
            exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var content = DecompressContentStreams(pdf);
        // 修复前：16 段折线（16 个 ' l'），无 ' c'；修复后：2 段三次贝塞尔
        int curves = CountToken(content, 'c');
        int lines = CountToken(content, 'l');
        Assert.True(curves >= 2, $"半圆应输出 ≥2 段三次贝塞尔（'c'），实际 curves={curves}, lines={lines}");
        Assert.True(curves > lines, $"贝塞尔段应多于折线段，实际 curves={curves}, lines={lines}");
    }

    [Fact]
    public void NativePdf_FullCircle_ShouldEmitFourBezierSegments()
    {
        var ofd = BuildArcOfd("M 100 50 A 50 50 0 1 1 100 150 A 50 50 0 1 1 100 50 Z");
        byte[] pdf;
        using (var ms = new MemoryStream())
        {
            using var exporter = new NativePdfExporter(ofd);
            exporter.Export(ms);
            pdf = ms.ToArray();
        }
        var content = DecompressContentStreams(pdf);
        // 整圆 = 2×180° → 4×90° → 4 段三次贝塞尔
        Assert.True(CountToken(content, 'c') >= 4,
            $"整圆应输出 ≥4 段三次贝塞尔，实际内容: {Truncate(content, 300)}");
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static int CountToken(string s, char op)
    {
        int n = 0;
        for (int i = 0; i < s.Length; i++)
            if (s[i] == op && (i == 0 || char.IsWhiteSpace(s[i - 1]))) n++;
        return n;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private static string DecompressContentStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
        var bytes = pdf;
        for (int i = 0; i < bytes.Length - 6; i++)
        {
            if (bytes[i] != 's' || bytes[i + 1] != 't' || bytes[i + 2] != 'r' ||
                bytes[i + 3] != 'e' || bytes[i + 4] != 'a' || bytes[i + 5] != 'm') continue;
            int dataStart = i + 6;
            if (dataStart < bytes.Length && bytes[dataStart] == '\r') dataStart++;
            if (dataStart < bytes.Length && bytes[dataStart] == '\n') dataStart++;
            // 定位到 "endstream"，不能在压缩二进制中误找第一个 'e'
            int end = -1;
            for (int j = dataStart; j <= bytes.Length - 9; j++)
                if (bytes[j] == 'e' && bytes[j + 1] == 'n' && bytes[j + 2] == 'd' &&
                    bytes[j + 3] == 's' && bytes[j + 4] == 't' && bytes[j + 5] == 'r' &&
                    bytes[j + 6] == 'e' && bytes[j + 7] == 'a' && bytes[j + 8] == 'm') { end = j; break; }
            if (end < 0) continue;
            try
            {
                using var input = new MemoryStream(bytes, dataStart, end - dataStart - 1);
                using var z = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                sb.AppendLine(Encoding.ASCII.GetString(output.ToArray()));
            }
            catch { /* 非 Flate 流跳过 */ }
        }
        return sb.ToString();
    }

    private static string BuildArcOfd(string abbreviatedData)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netofd_native_pdf_arc_tests");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "arc_" + Guid.NewGuid().ToString("N") + ".ofd");

        string Esc(string s) => s.Replace("\"", "&quot;");
        var ofdXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<OFD><DocBody><DocInfo/><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>";
        var documentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Document><CommonData MaxUnitID=\"100\">" +
            "<PageArea>0 0 210 297</PageArea>" +
            "<PublicRes>Doc_0/PublicRes.xml</PublicRes>" +
            "<DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData>" +
            "<Pages><Page ID=\"1\" BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>";
        var publicResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        var documentResXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Res/>";
        var contentXml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<Page><Area><PhysicalBox>0 0 210 297</PhysicalBox></Area>" +
            "<Content><Layer ID=\"2\">" +
            "<PathObject ID=\"3\" Boundary=\"0 0 210 297\" Fill=\"true\" Stroke=\"false\">" +
            "<AbbreviatedData>" + Esc(abbreviatedData) + "</AbbreviatedData>" +
            "<FillColor Value=\"0 0 0\"/></PathObject>" +
            "</Layer></Content></Page>";

        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["OFD.xml"] = Encoding.UTF8.GetBytes(ofdXml),
            ["Doc_0/Document.xml"] = Encoding.UTF8.GetBytes(documentXml),
            ["Doc_0/PublicRes.xml"] = Encoding.UTF8.GetBytes(publicResXml),
            ["Doc_0/DocumentRes.xml"] = Encoding.UTF8.GetBytes(documentResXml),
            ["Doc_0/Pages/Page_0/Content.xml"] = Encoding.UTF8.GetBytes(contentXml),
        };
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var kv in map)
            {
                using var s = zip.CreateEntry(kv.Key).Open();
                s.Write(kv.Value, 0, kv.Value.Length);
            }
        return path;
    }
}
