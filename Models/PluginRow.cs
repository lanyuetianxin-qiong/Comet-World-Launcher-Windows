using Microsoft.UI.Xaml.Media;

namespace CometLauncher.Models;

/// <summary>设置页「插件」列表里的一行（只用于显示，操作走选中的那一行）</summary>
public sealed class PluginRow
{
    public string Id { get; init; } = "";

    public string Name { get; init; } = "";

    /// <summary>「v1.0.0 · 作者」，作者没填就只显示版本</summary>
    public string VersionLine { get; init; } = "";

    /// <summary>plugin.json 里的简介，没填时给一句占位</summary>
    public string DescriptionLine { get; init; } = "";

    /// <summary>运行中 / 已禁用 / 加载失败原因 / 文件已变更</summary>
    public string StatusText { get; init; } = "";

    public Brush StatusBrush { get; init; } = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x88, 0x88, 0x88));

    public string Author { get; init; } = "";

    public string Version { get; init; } = "";

    public int ApiLevel { get; init; }

    /// <summary>入口 dll 的 SHA256（算不出来就是空串）</summary>
    public string Hash { get; init; } = "";

    /// <summary>入口 dll 文件名</summary>
    public string Entry { get; init; } = "";

    /// <summary>当前是否真的加载在跑</summary>
    public bool Running { get; init; }

    /// <summary>是否启用（没被禁用）</summary>
    public bool Enabled { get; init; }

    /// <summary>入口文件指纹和批准过的不一致，需要「重新信任」</summary>
    public bool NeedTrust { get; init; }

    /// <summary>筛选用：all / running / disabled / failed</summary>
    public string FilterKey { get; init; } = "all";

    /// <summary>行内开关按钮的文字：已启用显示「禁用」，已禁用显示「启用」</summary>
    public string ToggleText => Enabled ? "禁用" : "启用";

    /// <summary>指纹不符时行内才露出「重新信任」</summary>
    public Microsoft.UI.Xaml.Visibility TrustVisibility =>
        NeedTrust ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>插件自带图标（plugin.json 的 icon）；为空则用默认拼图图标</summary>
    public ImageSource? IconSource { get; init; }

    public Microsoft.UI.Xaml.Visibility IconVisibility =>
        IconSource == null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    public Microsoft.UI.Xaml.Visibility DefaultIconVisibility =>
        IconSource == null ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
}
