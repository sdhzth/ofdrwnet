using System;
using System.Linq;
using NetOfd.Converter;
using NetOfd.Core.Rendering;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 自研纯托管 mesh shader：不依赖任何 SkiaSharp 版本特有 API（无 DrawVertices / 顶点着色器）。
/// </summary>
public class MeshRasterizerTest
{
    private static RasterMeshTriangle Tri(RasterColor a, RasterColor b, RasterColor c) => new(
        new RasterMeshVertex(new RasterPoint(0, 0), a),
        new RasterMeshVertex(new RasterPoint(10, 0), b),
        new RasterMeshVertex(new RasterPoint(5, 10), c));

    [Fact]
    public void InterpolatesVertexColors_NoSkiaApi()
    {
        var mesh = new RasterMesh
        {
            Triangles = new[] { Tri(
                new RasterColor(255, 0, 0, 255),
                new RasterColor(0, 0, 255, 255),
                new RasterColor(0, 255, 0, 255)) }
        };
        // 20×20 像素，scale=2（10mm→20px），三角形覆盖 (0,0)-(20,20)
        var bmp = MeshRasterizer.Rasterize(mesh, 20, 20,
            new MeshRasterizer.Transform(2, 0, 0));
        Assert.Equal(20, bmp.Width);
        // 顶点变换后为 A(0,0)=红、B(20,0)=蓝、C(10,20)=绿。
        // 采样点 (4,4)/(16,4) 靠上：左偏红、右偏蓝（内部 BGRA：索引 +0=B, +2=R）。
        int leftR = bmp.Pixels[(4 * 20 + 4) * 4 + 2];
        int rightR = bmp.Pixels[(4 * 20 + 16) * 4 + 2];
        int rightB = bmp.Pixels[(4 * 20 + 16) * 4 + 0];
        Assert.True(leftR > rightR);
        Assert.True(rightB > 100);
        // 绿色顶点在 (10,20)，采样点 (10,18) 重心权约 0.925，G≈236；
        // 原 (10,14) 权重仅约 0.725（G≈185），故不能用 >200 的断言。
        int bottomG = bmp.Pixels[(18 * 20 + 10) * 4 + 1];
        Assert.True(bottomG > 200);
    }

    [Fact]
    public void TriangleOutsideViewport_IsClipped()
    {
        var mesh = new RasterMesh { Triangles = new[] { Tri(
            new RasterColor(255, 0, 0, 255), new RasterColor(255, 0, 0, 255), new RasterColor(255, 0, 0, 255)) } };
        var bmp = MeshRasterizer.Rasterize(mesh, 8, 8, new MeshRasterizer.Transform(1, 100, 100));
        Assert.All(bmp.Pixels, p => Assert.Equal(0, p)); // 完全在视口外：保持透明
    }

    [Fact]
    public void BackColor_FillsWholeTarget()
    {
        var mesh = new RasterMesh { BackColor = new RasterColor(10, 20, 30, 255) };
        var bmp = MeshRasterizer.Rasterize(mesh, 3, 3, new MeshRasterizer.Transform(1, 0, 0));
        // 内部 BGRA：R=10,G=20,B=30
        Assert.Equal((byte)30, bmp.Pixels[0]);
        Assert.Equal((byte)20, bmp.Pixels[1]);
        Assert.Equal((byte)10, bmp.Pixels[2]);
        Assert.Equal((byte)255, bmp.Pixels[3]);
    }
}
