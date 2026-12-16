using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace CometLauncher.Controls;

/// <summary>
/// 拼图块图标：设置页「插件」分类与插件列表用的矢量图形。
/// 24×24 格里画：方形主体 + 上边一个凸起的圆榫 + 右边一个凹进去的缺口。
/// XAML 里那份 <c>M4,4 H9 A3,3 0 0 1 15,4 H20 V10 A3,3 0 0 0 20,16 V20 H4 Z</c>
/// 和这里的构造是同一块图形，改一处记得同步另一处。
/// </summary>
public static class PuzzleGeometry
{
    /// <summary>与 <see cref="Create"/> 等价的路径数据（XAML 用）</summary>
    public const string Data = "M4,4 H9 A3,3 0 0 1 15,4 H20 V10 A3,3 0 0 0 20,16 V20 H4 Z";

    /// <summary>按路径数据手工拼出几何（不依赖字符串解析，代码里直接用这个）</summary>
    public static PathGeometry Create()
    {
        var figure = new PathFigure
        {
            StartPoint = new Point(4, 4),
            IsClosed = true,
            IsFilled = true
        };

        figure.Segments.Add(new LineSegment { Point = new Point(9, 4) });
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(15, 4),
            Size = new Size(3, 3),
            SweepDirection = SweepDirection.Clockwise,   // 顺时针 = 向上鼓出去的那个榫头
            IsLargeArc = false
        });
        figure.Segments.Add(new LineSegment { Point = new Point(20, 4) });
        figure.Segments.Add(new LineSegment { Point = new Point(20, 10) });
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(20, 16),
            Size = new Size(3, 3),
            SweepDirection = SweepDirection.Counterclockwise,   // 逆时针 = 向内凹的缺口
            IsLargeArc = false
        });
        figure.Segments.Add(new LineSegment { Point = new Point(20, 20) });
        figure.Segments.Add(new LineSegment { Point = new Point(4, 20) });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }
}
