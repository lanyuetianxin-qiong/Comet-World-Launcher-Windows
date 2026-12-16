namespace CometLauncher.Models;

/// <summary>首页小组件实例：类型 + 画布坐标</summary>
public class HomeWidget
{
    /// <summary>小组件类型（clock / hardware / gpu / account / playtime / version）</summary>
    public string Type { get; set; } = "";

    /// <summary>左上角 X 坐标</summary>
    public double X { get; set; }

    /// <summary>左上角 Y 坐标</summary>
    public double Y { get; set; }
}
