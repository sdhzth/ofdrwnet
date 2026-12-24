using System;
using System.Collections.Generic;
using NetOfd.Core.Rendering;

namespace NetOfd.Converter;

/// <summary>
/// 纯托管 Gouraud 三角网格光栅化器（用户要求：自研 mesh shader、跨平台）。
/// <para>
/// 扫描线 + 重心坐标插值顶点色，输出后端无关 <see cref="RasterBitmap"/>（内部 BGRA8888）。
/// 不调用任何平台图形 API，Windows/Linux/macOS/浏览器行为完全一致。
/// </para>
/// </summary>
public static class MeshRasterizer
{
    /// <summary>坐标变换：毫米（页面局部）→ 像素。</summary>
    public readonly record struct Transform(double Scale, double OffsetX, double OffsetY);

    public static RasterBitmap Rasterize(RasterMesh mesh, int width, int height = 0, Transform transform = default)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        var result = new RasterBitmap(width, height);
        double scale = transform.Scale > 0 ? transform.Scale : 1;
        if (mesh.BackColor is { } back)
        {
            var c = ToBgra(back);
            for (int i = 0; i < result.Pixels.Length; i += 4)
            {
                result.Pixels[i] = c.B; result.Pixels[i + 1] = c.G; result.Pixels[i + 2] = c.R; result.Pixels[i + 3] = c.A;
            }
        }
        foreach (var tri in mesh.Triangles)
        {
            var a = Project(tri.A, transform, scale);
            var b = Project(tri.B, transform, scale);
            var c = Project(tri.C, transform, scale);
            FillTriangle(result, a, b, c);
        }
        return result;
    }

    private readonly record struct Vertex(double X, double Y, RasterColor Color);

    private static Vertex Project(RasterMeshVertex v, Transform t, double scale)
        => new(v.Position.X * scale + t.OffsetX, v.Position.Y * scale + t.OffsetY, v.Color);

    private static void FillTriangle(RasterBitmap dst, Vertex a, Vertex b, Vertex c)
    {
        double det = (b.Y - c.Y) * (a.X - c.X) + (c.X - b.X) * (a.Y - c.Y);
        if (Math.Abs(det) < 1e-12) return;
        double invDet = 1.0 / det;
        int y0 = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y))));
        int y1 = Math.Min(dst.Height - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
        for (int y = y0; y <= y1; y++)
        {
            double py = y + 0.5;
            int x0 = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X))));
            int x1 = Math.Min(dst.Width - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
            for (int x = x0; x <= x1; x++)
            {
                double px = x + 0.5;
                double w0 = ((b.Y - c.Y) * (px - c.X) + (c.X - b.X) * (py - c.Y)) * invDet;
                double w1 = ((c.Y - a.Y) * (px - c.X) + (a.X - c.X) * (py - c.Y)) * invDet;
                double w2 = 1 - w0 - w1;
                // top-left 规则：负权重容差仅在边界，允许极小误差
                if (w0 < -1e-9 || w1 < -1e-9 || w2 < -1e-9) continue;
                w0 = Math.Max(0, w0); w1 = Math.Max(0, w1); w2 = Math.Max(0, w2);
                double sum = w0 + w1 + w2;
                if (sum <= 0) continue;
                w0 /= sum; w1 /= sum; w2 /= sum;
                int r = Clamp(w0 * a.Color.R + w1 * b.Color.R + w2 * c.Color.R);
                int g = Clamp(w0 * a.Color.G + w1 * b.Color.G + w2 * c.Color.G);
                int bl = Clamp(w0 * a.Color.B + w1 * b.Color.B + w2 * c.Color.B);
                int al = Clamp(w0 * a.Color.A + w1 * b.Color.A + w2 * c.Color.A);
                int idx = (y * dst.Width + x) * 4;
                if (al >= 255)
                {
                    dst.Pixels[idx] = (byte)bl; dst.Pixels[idx + 1] = (byte)g; dst.Pixels[idx + 2] = (byte)r; dst.Pixels[idx + 3] = 255;
                }
                else
                {
                    double sa = al / 255.0;
                    dst.Pixels[idx] = Blend(dst.Pixels[idx], bl, sa);
                    dst.Pixels[idx + 1] = Blend(dst.Pixels[idx + 1], g, sa);
                    dst.Pixels[idx + 2] = Blend(dst.Pixels[idx + 2], r, sa);
                    dst.Pixels[idx + 3] = (byte)Math.Clamp(dst.Pixels[idx + 3] + al, 0, 255);
                }
            }
        }
    }

    private static void Scan(Vertex a, Vertex b, double py, ref double left, ref double right)
    {
        if (a.Y == b.Y) return;
        double t = (py - a.Y) / (b.Y - a.Y);
        if (t < 0 || t > 1) return;
        double x = a.X + (b.X - a.X) * t;
        if (x < left) left = x;
        if (x > right) right = x;
    }

    private static int Clamp(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
    private static byte Blend(byte dst, int src, double sa)
        => (byte)Math.Clamp(Math.Round(dst * (1 - sa) + src * sa), 0, 255);

    private static (byte B, byte G, byte R, byte A) ToBgra(RasterColor c) => (c.B, c.G, c.R, c.A);
}
