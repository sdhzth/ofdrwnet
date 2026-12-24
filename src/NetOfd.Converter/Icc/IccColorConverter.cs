using System.Buffers.Binary;

namespace NetOfd.Converter.Icc;

/// <summary>
/// ICC A→PCS→sRGB 转换管线：把 ICC 解析出的 PCS（Lab16 / XYZ）转为 sRGB 8 位。
/// <para>
/// 无 profile / 解析失败 / 通道数不符时 <see cref="TryCmykToRgb"/> 返回 false，
/// 调用方（ColorConvert / OfdColorUtil）回退到 DeviceCMYK 简单公式。
/// </para>
/// </summary>
public static class IccColorConverter
{
    /// <summary>
    /// 用 ICC profile 把 CMYK（各分量 0..255）转换为 sRGB（0..255）。
    /// </summary>
    public static bool TryCmykToRgb(byte[]? profileBytes, int c, int m, int y, int k, out int[] rgb)
    {
        rgb = new[] { 0, 0, 0 };
        if (profileBytes is null || !IccProfile.TryCreate(profileBytes, out var profile)) return false;
        if (profile!.DataColourSpace.TrimEnd() != "CMYK") return false;
        var transform = profile.GetAToPcsTransform();
        if (transform is null || transform.InputChannels != 4) return false;

        var pcs = transform.Apply(new[] { c / 255.0, m / 255.0, y / 255.0, k / 255.0 });
        if (pcs.Length < 3) return false;

        double[] srgb = profile.Pcs.TrimEnd() switch
        {
            "Lab" => Lab16ToSrgb(pcs[0], pcs[1], pcs[2]),
            "XYZ" => XyzToSrgb(pcs[0], pcs[1], pcs[2]),
            _ => Array.Empty<double>()
        };
        if (srgb.Length != 3) return false;
        rgb = new[]
        {
            (int)Math.Round(Math.Clamp(srgb[0], 0, 1) * 255),
            (int)Math.Round(Math.Clamp(srgb[1], 0, 1) * 255),
            (int)Math.Round(Math.Clamp(srgb[2], 0, 1) * 255),
        };
        return true;
    }

    /// <summary>
    /// ICC PCS Lab16 编码 → sRGB。
    /// <para>
    /// ICC Lab 编码：L* = L16 × 100 / 65535；a*,b* = (a16 × 255 / 65535) − 128。
    /// D50 白点 → sRGB D65 采用 Bradford 适配矩阵。
    /// </para>
    /// </summary>
    internal static double[] Lab16ToSrgb(double l16, double a16, double b16)
    {
        double L = l16 * 100.0;
        double a = a16 * 255.0 - 128.0;
        double b = b16 * 255.0 - 128.0;

        double fy = (L + 16) / 116;
        double fy3 = fy * fy * fy;
        double y = fy3 > 216.0 / 24389.0 ? fy3 : L / 903.3;
        double fx = fy + a / 500.0;
        double fz = fy - b / 200.0;
        double x = fx * fx * fx > 216.0 / 24389.0 ? fx * fx * fx : (fx - 16.0 / 116.0) / 7.787;
        double z = fz * fz * fz > 216.0 / 24389.0 ? fz * fz * fz : (fz - 16.0 / 116.0) / 7.787;
        // PCS D50 白点
        x *= 0.96422; y *= 1.0; z *= 0.82521;
        return XyzD50ToSrgb(x, y, z);
    }

    /// <summary>把 ICC PCS XYZ（0..1 相对 PCS 白点）当作 D50 转 sRGB。</summary>
    internal static double[] XyzToSrgb(double x, double y, double z) => XyzD50ToSrgb(x, y, z);

    private static double[] XyzD50ToSrgb(double x, double y, double z)
    {
        // Bradford D50→D65 适配（ICC 常用 CAT16 之前的标准矩阵）
        const double ax = 0.8951, bx = 0.2664, cx = -0.1614;
        const double ay = -0.7502, by = 1.7135, cy = 0.0367;
        const double az = 0.0389, bz = -0.0685, cz = 1.0296;
        double[] d65 = { 0.95047, 1.0, 1.08883 };
        double[] d50 = { 0.96422, 1.0, 0.82521 };
        // 求 Bradford 锥响应
        double[] cone = new double[3];
        double[][] M = {
            new[] { ax, bx, cx },
            new[] { ay, by, cy },
            new[] { az, bz, cz },
        };
        for (int i = 0; i < 3; i++) cone[i] = M[i][0] * x + M[i][1] * y + M[i][2] * z;
        double[] coneW = new double[3];
        for (int i = 0; i < 3; i++) coneW[i] = M[i][0] * d50[0] + M[i][1] * d50[1] + M[i][2] * d50[2];
        double[] scale = new double[3];
        for (int i = 0; i < 3; i++) scale[i] = coneW[i] == 0 ? 1 : (M[i][0] * d65[0] + M[i][1] * d65[1] + M[i][2] * d65[2]) / coneW[i];
        for (int i = 0; i < 3; i++) cone[i] *= scale[i];
        // 逆 Bradford
        double det = ax * (by * cz - cy * bz) - bx * (ay * cz - cy * az) + cx * (ay * bz - by * az);
        double[] inv = new double[9];
        inv[0] = (by * cz - cy * bz) / det; inv[1] = (cx * bz - bx * cz) / det; inv[2] = (bx * cy - by * cx) / det;
        inv[3] = (cy * az - ay * cz) / det; inv[4] = (ax * cz - cx * az) / det; inv[5] = (cx * ay - ax * cy) / det;
        inv[6] = (ay * bz - by * az) / det; inv[7] = (bx * az - ax * bz) / det; inv[8] = (ax * by - ay * bx) / det;
        double xx = inv[0] * cone[0] + inv[1] * cone[1] + inv[2] * cone[2];
        double yy = inv[3] * cone[0] + inv[4] * cone[1] + inv[5] * cone[2];
        double zz = inv[6] * cone[0] + inv[7] * cone[1] + inv[8] * cone[2];
        // XYZ D65 → linear sRGB
        double r = 3.2404542 * xx - 1.5371385 * yy - 0.4985314 * zz;
        double g = -0.9692660 * xx + 1.8760108 * yy + 0.0415560 * zz;
        double bb = 0.0556434 * xx - 0.2040259 * yy + 1.0572252 * zz;
        return new[] { Gamma(r), Gamma(g), Gamma(bb) };
    }

    private static double Gamma(double v)
    {
        v = Math.Clamp(v, 0, 1);
        return v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
    }
}
