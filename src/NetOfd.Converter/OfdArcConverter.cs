using System.Collections.Generic;

namespace NetOfd.Converter;

/// <summary>
/// OFD / SVG 端点参数椭圆弧（<c>A rx ry angle large sweep x y</c>）→ 三次贝塞尔段。
/// <para>
/// 坐标空间：OFD 对象空间（mm，Y 轴向下）。与 <see cref="OfdPathParser"/>（Skia 链路）
/// 和 <see cref="OwnPdfPathRenderer"/>（原生 PDF 链路）共用，避免两套弧实现漂移。
/// </para>
/// <para>
/// 算法对应 Java ofdrw：<c>Geometry.arcToCenter</c> + <c>Geometry.splitIntoUnitArcs</c>
/// + <c>ArcConverter.unitArcToCubic</c>。每段圆心角不超过 90°，
/// 控制点系数 <c>k = 4/3 · tan(θ/4)</c>，最后一段终点强制取输入终点以消除累计误差。
/// </para>
/// </summary>
public static class OfdArcConverter
{
    /// <summary>一段三次贝塞尔（OFD 对象空间）。退化时控制点等于终点，语义为直线。</summary>
    public readonly record struct CubicSegment(
        double X1, double Y1, double X2, double Y2, double X3, double Y3, bool IsLine);

    private const double Epsilon = 1e-9;
    private const double DegenerateDenominator = 1e-12;
    private const double MaxUnitArcAngle = Math.PI / 2;

    /// <summary>
    /// 端点参数弧 → 三次贝塞尔段列表。
    /// </summary>
    /// <param name="x0">起点 X（OFD 对象空间）。</param>
    /// <param name="y0">起点 Y（OFD 对象空间）。</param>
    /// <param name="rx">椭圆 X 半径（取绝对值）。</param>
    /// <param name="ry">椭圆 Y 半径（取绝对值）。</param>
    /// <param name="rotationDeg">椭圆旋转角，单位度（OFD 语义，正值顺时针）。</param>
    /// <param name="largeArc">大弧标志。</param>
    /// <param name="sweep">方向标志（true = 沿角度增大方向，OFD Y 向下时为顺时针）。</param>
    /// <param name="x1">终点 X。</param>
    /// <param name="y1">终点 Y。</param>
    public static List<CubicSegment> ToCubicSegments(
        double x0, double y0, double rx, double ry, double rotationDeg,
        bool largeArc, bool sweep, double x1, double y1)
    {
        var result = new List<CubicSegment>(2);
        if (!double.IsFinite(x0) || !double.IsFinite(y0) || !double.IsFinite(x1) || !double.IsFinite(y1) ||
            !double.IsFinite(rx) || !double.IsFinite(ry) || !double.IsFinite(rotationDeg))
        {
            result.Add(new CubicSegment(x1, y1, x1, y1, x1, y1, true));
            return result;
        }

        rx = Math.Abs(rx);
        ry = Math.Abs(ry);
        if (!(rx > Epsilon) || !(ry > Epsilon) ||
            (Math.Abs(x1 - x0) < Epsilon && Math.Abs(y1 - y0) < Epsilon))
        {
            result.Add(new CubicSegment(x1, y1, x1, y1, x1, y1, true));
            return result;
        }

        double rotation = rotationDeg * Math.PI / 180.0;
        double cos = Math.Cos(rotation), sin = Math.Sin(rotation);

        // 1) 起终点差换算到椭圆未旋转坐标系
        double dx2 = (x0 - x1) / 2.0;
        double dy2 = (y0 - y1) / 2.0;
        double x1p = cos * dx2 + sin * dy2;
        double y1p = -sin * dx2 + cos * dy2;

        // 2) 半径过小修正（λ 放大）
        double lambda = (x1p * x1p) / (rx * rx) + (y1p * y1p) / (ry * ry);
        if (lambda > 1)
        {
            double scale = Math.Sqrt(lambda);
            rx *= scale;
            ry *= scale;
        }

        // 3) 圆心求解（atan2 形式，比 acos 数值稳定）
        double rxq = rx * rx, ryq = ry * ry;
        double num = rxq * ryq - rxq * y1p * y1p - ryq * x1p * x1p;
        double den = rxq * y1p * y1p + ryq * x1p * x1p;
        double coef = den < DegenerateDenominator ? 0 : Math.Sqrt(Math.Max(0, num / den));
        if (largeArc == sweep) coef = -coef;

        double cxp = coef * rx * y1p / ry;
        double cyp = -coef * ry * x1p / rx;
        double cx = cos * cxp - sin * cyp + (x0 + x1) / 2.0;
        double cy = sin * cxp + cos * cyp + (y0 + y1) / 2.0;

        // 4) 起始角与圆心角
        double ux = (x1p - cxp) / rx, uy = (y1p - cyp) / ry;
        double vx = (-x1p - cxp) / rx, vy = (-y1p - cyp) / ry;
        double start = Math.Atan2(uy, ux);
        double delta = Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
        if (!sweep && delta > 0) delta -= 2 * Math.PI;
        else if (sweep && delta < 0) delta += 2 * Math.PI;
        if (Math.Abs(delta) < Epsilon)
        {
            result.Add(new CubicSegment(x1, y1, x1, y1, x1, y1, true));
            return result;
        }

        // 5) ≤90° 拆分 + 单位弧三次贝塞尔
        int count = Math.Max(1, (int)Math.Ceiling(Math.Abs(delta) / MaxUnitArcAngle - 1e-12));
        double step = delta / count;
        for (int i = 0; i < count; i++)
        {
            double a0 = start + step * i;
            double a1 = a0 + step;
            bool last = i == count - 1;
            double ex, ey;
            if (last)
            {
                // 强制使用输入终点，避免累计误差导致路径不闭合
                ex = x1;
                ey = y1;
            }
            else
            {
                ex = PointOnEllipse(cx, cy, rx, ry, rotation, a1, 0);
                ey = PointOnEllipse(cx, cy, rx, ry, rotation, a1, 1);
            }
            result.Add(UnitArcToCubic(cx, cy, rx, ry, rotation, a0, step, ex, ey));
        }
        return result;
    }

    private static double PointOnEllipse(double cx, double cy, double rx, double ry,
        double rotation, double angle, int axis)
    {
        double cos = Math.Cos(rotation), sin = Math.Sin(rotation);
        double ex = rx * Math.Cos(angle), ey = ry * Math.Sin(angle);
        return axis == 0 ? cx + cos * ex - sin * ey : cy + sin * ex + cos * ey;
    }

    private static CubicSegment UnitArcToCubic(double cx, double cy, double rx, double ry,
        double rotation, double a0, double theta, double endX, double endY)
    {
        double k = 4.0 / 3.0 * Math.Tan(theta / 4.0);
        double cos = Math.Cos(rotation), sin = Math.Sin(rotation);
        double ax0 = rx * Math.Cos(a0), ay0 = ry * Math.Sin(a0);
        double ax1 = rx * Math.Cos(a0 + theta), ay1 = ry * Math.Sin(a0 + theta);
        // 参数方程导数：(-rx·sinθ, ry·cosθ)
        double tx0 = -rx * Math.Sin(a0), ty0 = ry * Math.Cos(a0);
        double tx1 = -rx * Math.Sin(a0 + theta), ty1 = ry * Math.Cos(a0 + theta);
        double c1x = ax0 + k * tx0, c1y = ay0 + k * ty0;
        double c2x = ax1 - k * tx1, c2y = ay1 - k * ty1;
        return new CubicSegment(
            cx + cos * c1x - sin * c1y,
            cy + sin * c1x + cos * c1y,
            cx + cos * c2x - sin * c2y,
            cy + sin * c2x + cos * c2y,
            endX, endY, false);
    }
}
