using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CometLauncher.Controls;

/// <summary>
/// 版本列表左侧的方块图标，直接用 PCL2 开源仓库里的 <c>Images/Blocks</c> 原图：
/// 正式版 Grass、快照 CommandBlock、愚人节 GoldBlock、旧版 CobbleStone。
/// 图片随程序放在 <c>Assets\blocks\</c>（见 csproj 的 Content 条目）。
/// </summary>
public sealed class VersionBadge : ContentControl
{
    /// <summary>方块种类：release / snapshot / aprilfools / old</summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(VersionBadge),
        new PropertyMetadata("release", (d, _) => ((VersionBadge)d).Rebuild()));

    public string Kind
    {
        get => (string)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public VersionBadge()
    {
        IsTabStop = false;
        IsHitTestVisible = false;          // 图标不该抢列表行的点击
        HorizontalContentAlignment = HorizontalAlignment.Center;
        VerticalContentAlignment = VerticalAlignment.Center;
        Rebuild();
    }

    private void Rebuild()
    {
        Content = new Image
        {
            Source = BlockArt.Get(Kind),
            Stretch = Stretch.Uniform
        };
    }

    /// <summary>按种类给一个定尺的方块图标（给别处复用）</summary>
    public static FrameworkElement BuildBlock(string? kind, double size) => new Image
    {
        Width = size,
        Height = size,
        Source = BlockArt.Get(kind),
        Stretch = Stretch.Uniform
    };
}

/// <summary>Assets\blocks 下的方块原图：按种类取文件名，解码结果缓存起来</summary>
public static class BlockArt
{
    private static readonly Dictionary<string, BitmapImage?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>版本类型 → 文件名（和 PCL2 的对应关系一致）</summary>
    public static string FileOf(string? kind) => (kind ?? "release").Trim().ToLowerInvariant() switch
    {
        "snapshot" => "CommandBlock.png",
        "aprilfools" => "GoldBlock.png",
        "old" => "CobbleStone.png",
        "forge" => "Anvil.png",
        "neoforge" => "NeoForge.png",
        "fabric" => "Fabric.png",
        "quilt" => "Quilt.png",        // 紫色拼布，和 Fabric 的米色织物区分开
        "optifine" => "GrassPath.png",
        _ => "Grass.png"
    };

    /// <summary>取解码好的图片；文件缺失返回 null（调用方自己画个底色兜底）</summary>
    public static BitmapImage? Get(string? kind)
    {
        var file = FileOf(kind);
        if (Cache.TryGetValue(file, out var cached)) return cached;

        BitmapImage? image = null;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "blocks", file);
            if (File.Exists(path)) image = new BitmapImage(new Uri(path));
        }
        catch
        {
            // 图片坏了按缺图处理
        }

        Cache[file] = image;
        return image;
    }
}
