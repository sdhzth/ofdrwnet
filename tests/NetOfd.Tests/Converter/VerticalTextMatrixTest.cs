using NetOfd.Converter.ManagedSkia;
using Xunit;

namespace NetOfd.Tests.Converter;

/// <summary>
/// 竖排字形矩阵回归：SKRotationScaleMatrix.CreateDegrees 的字段顺序曾把 ScaleY/SkewY 写反，
/// 导致竖排字形全部退化为 y = x + tx 的斜线（面积覆盖下面积=0 → 整页 0 像素）。
/// </summary>
public class VerticalTextMatrixTest
{
    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(180f)]
    [InlineData(270f)]
    public void RotationScaleMatrix_CreateDegrees_IsProperRotation(float deg)
    {
        const float tx = 10f, ty = 20f;
        var m = SKRotationScaleMatrix.CreateDegrees(1f, deg, tx, ty, 0, 0).ToMatrix();
        double rad = deg * System.Math.PI / 180.0;
        float c = (float)System.Math.Cos(rad), s = (float)System.Math.Sin(rad);

        // 线性部分必须是正交旋转 [[c,-s],[s,c]]，不能出现 [[c,0],[c,0]] 这类退化
        Assert.Equal(c, m.ScaleX, 4);
        Assert.Equal(-s, m.SkewX, 4);
        Assert.Equal(s, m.SkewY, 4);
        Assert.Equal(c, m.ScaleY, 4);
        Assert.Equal(tx, m.TransX, 4);
        Assert.Equal(ty, m.TransY, 4);

        // 平移正确：原点绕 (0,0) 旋转后加 (tx,ty)；单位向量旋转后长度保持 1
        var o = m.MapPoint(new SKPoint(0, 0));
        Assert.Equal(tx, o.X, 3);
        Assert.Equal(ty, o.Y, 3);
        var e = m.MapPoint(new SKPoint(1, 0));
        double len = System.Math.Sqrt((e.X - tx) * (e.X - tx) + (e.Y - ty) * (e.Y - ty));
        Assert.Equal(1.0, len, 3);
    }
}
