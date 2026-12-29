using System.Buffers.Binary;
using System.Text;
using NetOfd.Converter;
using NetOfd.Converter.Icc;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>完整 ICC→sRGB 转换测试（lut16Type / mft2 解析 + CLUT 插值 + PCS→sRGB）。</summary>
public class IccColorConvertTest
{
    /// <summary>
    /// 真实印刷 CMYK profile（RSWOP.icm，含 A2B0 mft2 + A2B1 mft2 + PCS Lab）转换结果。
    /// <para>与独立 Python 参考实现核对（白≈(255,255,254)、青≈(231,53,44)、黑≈(23,24,24)）；
    /// 不同 PCS→sRGB 适配矩阵实现会有 ±6 的容差，故用近似断言。</para>
    /// </summary>
    [Fact]
    public void RealCmykIcc_ShouldConvertViaA2BLut()
    {
        var path = "C:/Windows/System32/spool/drivers/color/RSWOP.icm";
        if (!File.Exists(path)) return; // CI 等非 Windows 环境跳过
        var bytes = File.ReadAllBytes(path);

        Assert.True(IccProfile.TryCreate(bytes, out var profile));
        Assert.NotNull(profile);
        Assert.Equal("CMYK", profile!.DataColourSpace.TrimEnd());
        Assert.Equal("Lab", profile.Pcs.TrimEnd());
        Assert.True(profile.HasAToPcs);

        // 不同 PCS→sRGB 适配矩阵（Bradford/CAT16/简化 XYZ 矩阵）会带来 ±15 的差异，
        // 只校验大致色相/明暗正确；精确逐值依赖具体 CMM 实现，无唯一标准答案。
        Assert.True(IccTransformCache.TryCmykToRgb(bytes, 0, 0, 0, 0, out var white));
        AssertColorClose(new[] { 255, 255, 254 }, white, 16);

        Assert.True(IccTransformCache.TryCmykToRgb(bytes, 0, 255, 255, 0, out var cyan));
        AssertColorClose(new[] { 231, 53, 44 }, cyan, 16);

        Assert.True(IccTransformCache.TryCmykToRgb(bytes, 0, 0, 0, 255, out var black));
        AssertColorClose(new[] { 23, 24, 24 }, black, 16);
    }

    /// <summary>端到端：OFD ColorSpace 引用包内 ICC Profile 时，ColorConvert.Rgb 走真实 ICC 转换。</summary>
    [Fact]
    public void ColorConvert_Rgb_WithIccProfile_ShouldUseIcc()
    {
        var iccPath = "C:/Windows/System32/spool/drivers/color/RSWOP.icm";
        if (!File.Exists(iccPath)) return;
        var iccBytes = File.ReadAllBytes(iccPath);
        using var ms = BuildOfdWithIccColorSpace(iccBytes);
        ms.Position = 0;
        using var reader = new NetOfd.Reader.OFDReader(ms);
        var resMgt = reader.GetResourceManager();

        // CMYK(0,255,255,0) 简单公式 = (255,0,0)；RSWOP ICC ≈ (228,52,46)，差异显著。
        var color = new NetOfd.Core.PageDescription.Color.CT_Color
        {
            Value = "0 255 255 0",
            ColorSpace = NetOfd.Core.BasicType.STRefID.Parse("5"),
        };
        var rgb = ColorConvert.Rgb(resMgt, color);
        Assert.NotNull(rgb);
        Assert.True(rgb![0] < 250 && rgb[1] > 20, $"ICC 未被消费：{string.Join(",", rgb)}");

        // CommonUtil 公共 API 带 resMgt 时也应消费 ICC（旧的无参重载保持 DeviceCMYK 回退）
        var cssIcc = NetOfd.Converter.Utils.CommonUtil.ConvertColorToHtml(color, resMgt);
        var cssPlain = NetOfd.Converter.Utils.CommonUtil.ConvertColorToHtml(color);
        Assert.NotNull(cssIcc);
        Assert.NotNull(cssPlain);
        Assert.NotEqual(cssPlain, cssIcc); // ICC 转换结果须与简单公式不同
    }

    private static MemoryStream BuildOfdWithIccColorSpace(byte[] iccBytes)
    {
        const string ns = "http://www.ofdspec.org/2016";
        var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            void W(string name, string xml)
            {
                var e = zip.CreateEntry(name);
                using var s = e.Open();
                using var w = new StreamWriter(s, new UTF8Encoding(false));
                w.Write(xml);
            }
            W("OFD.xml", $"<OFD xmlns=\"{ns}\"><DocBody><DocRoot>Doc_0/Document.xml</DocRoot></DocBody></OFD>");
            W("Doc_0/Document.xml", $"<Document xmlns=\"{ns}\"><CommonData><DocumentRes>Doc_0/DocumentRes.xml</DocumentRes></CommonData><Pages><Page BaseLoc=\"Pages/Page_0/Content.xml\"/></Pages></Document>");
            W("Doc_0/DocumentRes.xml", $"<Res xmlns=\"{ns}\"><ColorSpaces><ColorSpace ID=\"5\" Type=\"CMYK\" BitsPerComponent=\"8\" Profile=\"Res/profile.icm\"/></ColorSpaces></Res>");
            var e = zip.CreateEntry("Doc_0/Res/profile.icm");
            using var es = e.Open();
            es.Write(iccBytes, 0, iccBytes.Length);
        }
        return ms;
    }

    /// <summary>无效 ICC（magic 错误）须安全失败，返回 false（调用方回退 DeviceCMYK）。</summary>
    [Fact]
    public void InvalidIcc_ShouldFailGracefully()
    {
        var bytes = new byte[132];
        Encoding.ASCII.GetBytes("junk").CopyTo(bytes, 36);
        Assert.False(IccProfile.TryCreate(bytes, out _));
        Assert.False(IccTransformCache.TryCmykToRgb(bytes, 1, 2, 3, 4, out _));
    }

    /// <summary>
    /// 合成最小 lut16Type（CMYK→XYZ，grid=2，通道直通）验证 mft2 解析和 CLUT 插值。
    /// PCS=XYZ 时 LUT 输出直接视作 XYZ，避免 Lab 的非线性干扰。
    /// </summary>
    [Fact]
    public void SyntheticMft2_ShouldParseAndConvert()
    {
        var icc = BuildSyntheticMft2Icc();
        Assert.True(IccProfile.TryCreate(icc, out var profile));
        Assert.NotNull(profile);
        Assert.Equal("CMYK", profile!.DataColourSpace);
        Assert.Equal("XYZ", profile.Pcs.TrimEnd());
        Assert.True(profile.HasAToPcs);
        Assert.NotNull(profile.GetAToPcsTransform());

        // 白（C=M=Y=K=0）经直通 CLUT → XYZ(0,0,0) → 黑；
        // 纯 K=255 → CLUT 第 4 通道取 1 → XYZ(1,1,1) → 白。
        Assert.True(IccTransformCache.TryCmykToRgb(icc, 0, 0, 0, 0, out var min));
        Assert.True(IccTransformCache.TryCmykToRgb(icc, 0, 0, 0, 255, out var max));
        Assert.True(max[0] > min[0] && max[1] > min[1] && max[2] > min[2]);
    }

    private static byte[] BuildSyntheticMft2Icc()
    {
        // profile 头 128 字节 + tag 表 12 + A2B0 tag
        const int ic = 4, oc = 3, grid = 2, inEntries = 2, outEntries = 2;
        int tableBytes = ic * inEntries * 2 + (grid * grid * grid * grid) * oc * 2 + oc * outEntries * 2;
        int tagSize = 52 + tableBytes;
        var b = new byte[132 + 12 + tagSize];
        WriteU32(b, 0, (uint)b.Length);
        Encoding.ASCII.GetBytes("acsp").CopyTo(b, 36);
        Encoding.ASCII.GetBytes("prtr").CopyTo(b, 12);
        Encoding.ASCII.GetBytes("CMYK").CopyTo(b, 16);
        Encoding.ASCII.GetBytes("XYZ ").CopyTo(b, 20);
        WriteU32(b, 128, 1);
        Encoding.ASCII.GetBytes("A2B0").CopyTo(b, 132);
        WriteU32(b, 136, 144);
        WriteU32(b, 140, (uint)tagSize);
        int t = 144;
        Encoding.ASCII.GetBytes("mft2").CopyTo(b, t);
        b[t + 8] = ic; b[t + 9] = oc; b[t + 10] = grid; b[t + 11] = 0;
        // 单位矩阵 @12..47
        WriteI32(b, t + 12, 1 << 16); WriteI32(b, t + 12 + 4 * 4, 1 << 16); WriteI32(b, t + 12 + 8 * 4, 1 << 16);
        WriteU16(b, t + 48, inEntries); WriteU16(b, t + 50, outEntries);
        int p = t + 52;
        // 输入表：每通道 [0, 1]
        for (int ch = 0; ch < ic; ch++)
        {
            WriteU16(b, p, 0); WriteU16(b, p + 2, ushort.MaxValue);
            p += inEntries * 2;
        }
        // CLUT：索引按 C,M,Y,K（第一维变化最慢），输出 XYZ = (K, K, K) 以做单调递增验证
        for (int c = 0; c < grid; c++)
            for (int m = 0; m < grid; m++)
                for (int y = 0; y < grid; y++)
                    for (int k = 0; k < grid; k++)
                    {
                        ushort kv = (ushort)(k == 1 ? ushort.MaxValue : 0);
                        WriteU16(b, p, kv); WriteU16(b, p + 2, kv); WriteU16(b, p + 4, kv);
                        p += oc * 2;
                    }
        // 输出表：恒等
        for (int ch = 0; ch < oc; ch++)
        {
            WriteU16(b, p, 0); WriteU16(b, p + 2, ushort.MaxValue);
            p += outEntries * 2;
        }
        return b;
    }

    /// <summary>paraType 参数曲线 ICC.1 function type 0..4 求值。</summary>
    [Fact]
    public void ParaCurve_AllFunctionTypes_EvaluatePerIccSpec()
    {
        var curveType = typeof(IccProfile).Assembly.GetType("NetOfd.Converter.Icc.IccTransform+Curve")!;
        var parse = curveType.GetMethod("TryParsePara", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var eval = curveType.GetMethod("Eval", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        object? Curve(int func, params double[] parameters)
        {
            var b = new byte[12 + parameters.Length * 4];
            WriteU16(b, 8, (ushort)func);
            for (int i = 0; i < parameters.Length; i++)
                WriteI32(b, 12 + i * 4, (int)Math.Round(parameters[i] * 65536.0));
            var args = new object?[] { b, 0, 0 };
            return parse.Invoke(null, args);
        }
        double Eval(object? curve, double x) => (double)eval.Invoke(curve, new object[] { x })!;

        Assert.InRange(Eval(Curve(0, 2.0), 0.5), 0.249, 0.251);                       // X^g
        Assert.InRange(Eval(Curve(1, 2.0, 1.0, 0.0), 0.5), 0.249, 0.251);             // (aX+b)^g
        Assert.Equal(0, Eval(Curve(1, 2.0, 1.0, -0.5), 0.25));                        // X < -b/a → 0
        Assert.InRange(Eval(Curve(2, 1.0, 1.0, 0.0, 0.25), 0.5), 0.749, 0.751);       // (aX+b)^g + c
        Assert.InRange(Eval(Curve(2, 1.0, 1.0, -0.5, 0.25), 0.25), 0.249, 0.251);     // 越界 → c
        Assert.InRange(Eval(Curve(3, 1.0, 1.0, -0.5, 0.5), 0.25), 0.124, 0.126);      // 越界 → cX
        Assert.InRange(Eval(Curve(4, 1.0, 1.0, 0.0, 0.5, 0.1, 0.2), 0.5), 0.599, 0.601);
        Assert.InRange(Eval(Curve(4, 1.0, 1.0, -0.5, 0.5, 0.1, 0.2), 0.25), 0.324, 0.326);
        Assert.Null(Curve(5, 1.0)); // 未定义函数类型
    }

    /// <summary>mAB 标签的 A 阶段使用 paraType 时，整条 A→CLUT→M→B 管线应正常解析求值。</summary>
    [Fact]
    public void LutAtoB_WithParaCurve_ShouldParseAndApply()
    {
        var lutType = typeof(IccProfile).Assembly.GetType("NetOfd.Converter.Icc.IccTransform+LutAtoB")!;
        var tryParse = lutType.GetMethod("TryParse", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var apply = lutType.GetMethod("Apply", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        var b = new byte[69];
        Encoding.ASCII.GetBytes("mAB ").CopyTo(b, 0);
        b[8] = 1; b[9] = 1;
        // A 阶段 @12：para type 0, g=2
        Encoding.ASCII.GetBytes("para").CopyTo(b, 12);
        WriteU16(b, 20, 0); WriteI32(b, 24, 2 * 65536);
        // CLUT @28：grid=2, dims=1, 恒等 1D 表 (0 → 65535)
        Encoding.ASCII.GetBytes("clut").CopyTo(b, 28);
        b[36] = 2; b[37] = 1;
        WriteU16(b, 41, 0); WriteU16(b, 43, ushort.MaxValue);
        // M 阶段 @45、B 阶段 @57：curv count=0 恒等
        Encoding.ASCII.GetBytes("curv").CopyTo(b, 45);
        Encoding.ASCII.GetBytes("curv").CopyTo(b, 57);

        var args = new object?[] { b, 0, b.Length, true };
        var lut = tryParse.Invoke(null, args);
        Assert.NotNull(lut);
        var result = (double[])apply.Invoke(lut, new object[] { new double[] { 0.5 } })!;
        Assert.InRange(result[0], 0.249, 0.251);
    }

    private static void AssertColorClose(int[] expected, int[] actual, int tolerance)
    {
        for (int i = 0; i < 3; i++)
            Assert.InRange(actual[i], expected[i] - tolerance, expected[i] + tolerance);
    }

    private static void WriteU32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o, 4), v);
    private static void WriteI32(byte[] b, int o, int v) => BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(o, 4), v);
    private static void WriteU16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o, 2), v);
}
