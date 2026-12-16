using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CometLauncher.Converters;

/// <summary>把接口给的图标 URL 字符串转成 Image.Source。</summary>
public sealed class ImageSourceConverter : IValueConverter
{
    // 列表里的图标显示尺寸只有 40~48px，按 96px 解码（2 倍屏够用），
    // 别按原图（Modrinth 的图标常见 256~512）解码，一行 6 张卡片差出十几 MB。
    private const int IconDecodeWidth = 96;

    // 缓存只留最近的一百多个：一屏 8~10 张卡片来回滚，160 个够用；
    // 无限滚动能翻到 600 条，全常驻会把内存吃满
    private const int CacheLimit = 160;

    private static readonly Dictionary<string, BitmapImage> Cache = new();
    private static readonly Queue<string> Order = new();

    public object? Convert(object value, Type targetType, object parameter, string language) =>
        value is string url ? Resolve(url) : null;

    /// <summary>URL → 位图（带 96px 解码与 LRU 上限），图标类转换器共用这一份缓存</summary>
    public static BitmapImage? Resolve(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        lock (Cache)
        {
            if (Cache.TryGetValue(url, out var cached)) return cached;
        }

        try
        {
            // 必须在设置 UriSource 之前给 DecodePixelWidth，晚了就按原图解码完了
            var image = new BitmapImage
            {
                DecodePixelType = DecodePixelType.Logical,
                DecodePixelWidth = IconDecodeWidth,
                UriSource = new Uri(url)
            };

            lock (Cache)
            {
                if (!Cache.ContainsKey(url))
                {
                    Cache[url] = image;
                    Order.Enqueue(url);
                    while (Order.Count > CacheLimit && Order.Count > 0)
                        Cache.Remove(Order.Dequeue());
                }
            }

            return image;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
