using System;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace CometLauncher.Controls;

/// <summary>
/// 实例的圆形图标：优先用实例目录里的自定义图标；没有就按加载器取方块原图
/// （Fabric = Fabric.png，Quilt = Quilt.png，Forge = Anvil.png，NeoForge = NeoForge.png，原版 = Grass.png）。
/// </summary>
public static class LoaderIcon
{
    /// <summary>造一个直径 <paramref name="size"/> 的圆形图标</summary>
    /// <param name="loader">fabric / quilt / forge / neoforge，空 = 原版</param>
    /// <param name="customIconFile">实例目录下的自定义图标文件全路径（可为空）</param>
    public static FrameworkElement Create(string? loader, string? customIconFile, double size)
    {
        var host = new Grid { Width = size, Height = size };

        // 1) 自定义图标：Ellipse + ImageBrush 裁成圆
        if (!string.IsNullOrWhiteSpace(customIconFile) && File.Exists(customIconFile))
        {
            try
            {
                host.Children.Add(Circle(new ImageBrush
                {
                    ImageSource = new BitmapImage(new Uri(customIconFile)),
                    Stretch = Stretch.UniformToFill
                }, size));
                return host;
            }
            catch
            {
                // 图片坏了就退回方块图标
            }
        }

        // 2) 加载器 / 原版的方块原图：直接铺满，不垫任何圆底
        var kind = string.IsNullOrWhiteSpace(loader) ? "release" : loader;
        var image = BlockArt.Get(kind);
        if (image != null)
        {
            host.Children.Add(new Image
            {
                Width = size,
                Height = size,
                Source = image,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            return host;
        }

        // 3) 图丢了才用纯色圆兜底
        host.Children.Add(Circle(new SolidColorBrush(StyleOf(loader)), size));
        return host;
    }

    private static Ellipse Circle(Brush fill, double size) => new()
    {
        Width = size,
        Height = size,
        Fill = fill
    };

    /// <summary>圆底颜色：方块图标统一压在深色圆上，谁都不会看不清</summary>
    private static Color StyleOf(string? loader) => Color.FromArgb(0xFF, 0x33, 0x38, 0x3F);
}
