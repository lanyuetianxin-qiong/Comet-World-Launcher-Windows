using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CometLauncher.Services;

/// <summary>静态图片背景：在背景 Grid 最底层铺一张铺满的图，和视频背景互斥</summary>
public sealed class ImageBackground
{
    private readonly Grid _host;
    private Image? _image;

    public ImageBackground(Grid host)
    {
        _host = host;
    }

    /// <summary>当前是否正在显示图片背景</summary>
    public bool IsShowing => _image != null;

    /// <summary>设置图片背景，返回是否成功</summary>
    public bool SetImage(string? path)
    {
        Detach();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

        try
        {
            var image = new Image
            {
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Source = new BitmapImage { UriSource = new Uri(path) }
            };

            // 图片解码失败时别留个透明层，直接退回底色背景
            image.ImageFailed += (_, _) => Detach();

            _host.Children.Insert(0, image);
            _image = image;
            return true;
        }
        catch
        {
            Detach();
            return false;
        }
    }

    /// <summary>移除图片背景（同时松开文件句柄，删文件时才不会报占用）</summary>
    public void Detach()
    {
        if (_image == null) return;

        try
        {
            _host.Children.Remove(_image);
            _image.Source = null;
        }
        catch
        {
            // 移除失败不影响使用
        }

        _image = null;
    }
}
