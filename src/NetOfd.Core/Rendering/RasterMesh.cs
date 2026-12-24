using System;
using System.Collections.Generic;

namespace NetOfd.Core.Rendering;

/// <summary>三角形顶点（局部页面毫米坐标 + 预乘 RGBA 顶点色）。</summary>
public readonly record struct RasterMeshVertex(RasterPoint Position, RasterColor Color);

/// <summary>一个 Gouraud 三角形（三顶点色在三角形内重心插值）。</summary>
public sealed record RasterMeshTriangle(RasterMeshVertex A, RasterMeshVertex B, RasterMeshVertex C);

/// <summary>
/// 后端无关的三角网格渐变：由自研纯托管光栅化器生成像素，
/// 不依赖任何平台的顶点着色器 API（对齐用户"自研、跨平台"要求）。
/// </summary>
public sealed class RasterMesh
{
    public IReadOnlyList<RasterMeshTriangle> Triangles { get; init; } = Array.Empty<RasterMeshTriangle>();
    /// <summary>Extend=true 时网格外的背景色（可为 null）。</summary>
    public RasterColor? BackColor { get; init; }
}
