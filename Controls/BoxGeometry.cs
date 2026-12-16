using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace CometLauncher.Controls;

/// <summary>
/// 百宝箱图标：设置页「百宝箱」分类用的线性矢量图形（只描边不填充）。
/// 24×24 格里画一个方形箱子：直角外框 + 盖子分界线 + 中间锁扣。
/// </summary>
public static class BoxGeometry
{
    /// <summary>与 <see cref="Create"/> 等价的路径数据（XAML 用，多个子路径用空格分隔）</summary>
    public const string Data =
        "M4,7 L20,7 L20,19 L4,19 Z " +
        "M4,11 L20,11 " +
        "M10.5,11 L10.5,14 L13.5,14 L13.5,11";

    /// <summary>按路径数据手工拼出几何（不依赖字符串解析，代码里直接用这个）</summary>
    public static PathGeometry Create()
    {
        var g = new PathGeometry();

        // 方形箱体外框（直角）
        g.Figures.Add(Polyline((4, 7), (20, 7), (20, 19), (4, 19), (4, 7)));

        // 盖子与箱体的分界横线
        g.Figures.Add(Polyline((4, 11), (20, 11)));

        // 锁扣：分界线下方居中一个小矩形
        g.Figures.Add(Polyline((10.5, 11), (10.5, 14), (13.5, 14), (13.5, 11)));

        return g;
    }

    private static PathFigure Polyline(params (double X, double Y)[] pts)
    {
        var f = new PathFigure { StartPoint = new Point(pts[0].X, pts[0].Y) };
        for (var i = 1; i < pts.Length; i++)
            f.Segments.Add(new LineSegment { Point = new Point(pts[i].X, pts[i].Y) });
        return f;
    }
}
