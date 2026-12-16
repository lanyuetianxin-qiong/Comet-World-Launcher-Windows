using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using WinColor = Windows.UI.Color;

namespace CometLauncher.Services;

/// <summary>液态玻璃质感档位（对应设置页「界面质感」）。</summary>
public enum GlassMode
{
    Real = 0,      // 真实：玻璃几乎不上白，背景颜色直透，边缘色散最明显
    Natural = 1,   // 自然：中等罩染，背景仍能看清轮廓
    Soft = 2       // 柔和：罩染最重，近似磨砂但不上厚重白底
}

/// <summary>OriginOS 7 风格液态玻璃的运行时。</summary>
public static class GlassRuntime
{
    private static readonly string[] ModeNames = { "真实", "自然", "柔和" };
    private static readonly HashSet<Border> Decorated = new();
    private static bool _attached;

    private static int _mode;                 // 当前质感档位
    private static bool _dark;                // 当前是否深色主题
    private static double _backdropLum = 0.5; // 背景主色亮度 0~1（文字对比度补偿用）
    private static WinColor _accent = WinColor.FromArgb(0xFF, 0x5B, 0x8C, 0xFF);

    public static string ModeName(int mode) => ModeNames[Math.Clamp(mode, 0, 2)];

    /// <summary>应用质感档位，浅色与深色主题分别传入</summary>
    public static void Apply(int mode, bool dark)
    {
        _mode = Math.Clamp(mode, 0, 2);
        _dark = dark;
        ApplyInternal();
    }

    private static void ApplyInternal()
    {
        // 基础透明度（0~255）：真实档最通透、柔和档最实，但三档都不上厚重白底
        var (bodyAlpha, panelAlpha, inputAlpha) = _mode switch
        {
            0 => ((byte)0x4D, (byte)0x59, (byte)0x44),
            1 => ((byte)0x8A, (byte)0x96, (byte)0x76),
            _ => ((byte)0xBA, (byte)0xC2, (byte)0xAA)
        };

        // 文字对比度补偿：按背景亮度调整文字色
        var boost = _dark
            ? (_backdropLum > 0.55 ? (int)((_backdropLum - 0.55) / 0.45 * 0x46) : 0)
            : (_backdropLum < 0.50 ? (int)((0.50 - _backdropLum) / 0.50 * 0x46) : 0);

        bodyAlpha = (byte)Math.Min(255, bodyAlpha + boost);
        panelAlpha = (byte)Math.Min(255, panelAlpha + boost);
        inputAlpha = (byte)Math.Min(255, inputAlpha + boost);

        // 浅色玻璃罩白、深色罩深蓝，并混入背景主色
        var themeBase = _dark
            ? WinColor.FromArgb(0xFF, 0x10, 0x18, 0x28)
            : WinColor.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
        var baseColor = Mix(themeBase, _accent, _mode == 0 ? 0.10 : 0.07);

        SetGlass("GlassBodyBrush", baseColor, bodyAlpha);
        SetGlass("GlassPanelBrush", baseColor, panelAlpha);
        SetGlass("GlassInputBrush", baseColor, inputAlpha);

        // 高光层亮度跟随质感档位
        if (Get<LinearGradientBrush>("GlassSheenBrush") is { } sheen && sheen.GradientStops.Count >= 3)
            sheen.GradientStops[0].Color = WinColor.FromArgb(
                _mode == 0 ? (byte)0x6B : _mode == 1 ? (byte)0x4D : (byte)0x38,
                0xFF, 0xFF, 0xFF);
    }

    /// <summary>背景主色变化时调用：染色边缘色散 + 记录背景亮度做对比度补偿。</summary>
    public static void SetAccentColor(WinColor accent)
    {
        // 背景亮度变化超过阈值才重刷玻璃
        var lum = (0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B) / 255.0;
        var relight = Math.Abs(lum - _backdropLum) > 0.05;

        _accent = accent;
        _backdropLum = lum;

        // 玻璃里那层极淡的主色（几乎只在边缘和顶光里能看出来，不是给整块玻璃上色）
        if (Get<SolidColorBrush>("GlassTintBrush") is { } tint)
            tint.Color = WithAlpha(accent, 0x2E);

        if (Get<LinearGradientBrush>("GlassEdgeBrush") is { } edge && edge.GradientStops.Count >= 4)
        {
            // 左上强高光 → 冷色色散（偏青）→ 透明 → 右下暖色色散
            edge.GradientStops[1].Color = WithAlpha(Mix(accent, WinColor.FromArgb(0xFF, 0xB6, 0xE8, 0xFF), 0.55), 0x42);
            edge.GradientStops[3].Color = WithAlpha(Mix(accent, WinColor.FromArgb(0xFF, 0xFF, 0xC4, 0x9A), 0.45), 0x33);
        }

        if (relight) ApplyInternal();
    }

    /// <summary>给视觉树里所有 `Card` 卡片挂上液态玻璃的点触反馈（柔光 + 果冻回弹）。</summary>
    public static void Attach(FrameworkElement root)
    {
        if (_attached) return;
        _attached = true;
        HookTree(root);
    }

    private static void HookTree(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Border border) Decorate(border);
            HookTree(child);
        }
    }

    private static void Decorate(Border border)
    {
        var cardStyle = CardStyle();
        if (cardStyle is null || border.Style != cardStyle) return;
        if (border.Child is null || !Decorated.Add(border)) return;

        var content = border.Child;
        border.Child = null;

        var spot = new Border
        {
            CornerRadius = border.CornerRadius,
            IsHitTestVisible = false,
            Opacity = 0,
            Background = new RadialGradientBrush
            {
                MappingMode = BrushMappingMode.Absolute,
                RadiusX = 150,
                RadiusY = 150,
                GradientStops =
                {
                    new GradientStop { Color = WinColor.FromArgb(0xB4, 0xFF, 0xFF, 0xFF), Offset = 0 },
                    new GradientStop { Color = WinColor.FromArgb(0x00, 0xFF, 0xFF, 0xFF), Offset = 1 }
                }
            }
        };

        // 玻璃表面斜向高光层
        var sheen = new Border
        {
            CornerRadius = border.CornerRadius,
            IsHitTestVisible = false,
            Opacity = 0.55,
            Background = Get<LinearGradientBrush>("GlassSheenBrush")
        };

        var host = new Grid();
        host.Children.Add(content);
        if (sheen.Background != null) host.Children.Add(sheen);
        host.Children.Add(spot);
        border.Child = host;

        var scale = new ScaleTransform();
        border.RenderTransformOrigin = new Point(0.5, 0.5);
        border.RenderTransform = scale;

        border.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(border).Position;
            if (spot.Background is RadialGradientBrush rg)
            {
                rg.Center = new Point(p.X, p.Y);
                rg.GradientOrigin = new Point(p.X, p.Y);
            }

            Fade(spot, 0.9, 0, 460);
            Jelly(scale);
        }), true);
    }

    /// <summary>按下：先压一下，再弹性回到 1（果冻回弹）。</summary>
    private static void Jelly(ScaleTransform scale)
    {
        var sb = new Storyboard();
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            var frames = new DoubleAnimationUsingKeyFrames();
            frames.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 1.0 });
            frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(70),
                Value = 0.986,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(620),
                Value = 1.0,
                EasingFunction = new ElasticEase { Oscillations = 2, Springiness = 5, EasingMode = EasingMode.EaseOut }
            });

            Storyboard.SetTarget(frames, scale);
            Storyboard.SetTargetProperty(frames, property);
            sb.Children.Add(frames);
        }

        sb.Begin();
    }

    private static void Fade(UIElement target, double from, double to, int ms)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static Style? CardStyle() =>
        Application.Current?.Resources.TryGetValue("Card", out var style) == true ? style as Style : null;

    private static T? Get<T>(string key) where T : class =>
        Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as T : null;

    /// <summary>设置一块玻璃的「厚度感」：上沿最亮（顶光）、中段最透（能看清背景）、下沿微亮（折射回光）。</summary>
    private static void SetGlass(string key, WinColor baseColor, byte alpha)
    {
        if (Get<LinearGradientBrush>(key) is not { } brush || brush.GradientStops.Count < 3) return;

        brush.GradientStops[0].Color = WithAlpha(baseColor, (byte)Math.Min(255, alpha + 0x2E));
        brush.GradientStops[1].Color = WithAlpha(baseColor, alpha);
        brush.GradientStops[2].Color = WithAlpha(baseColor, (byte)Math.Min(255, alpha + 0x18));
    }

    private static WinColor WithAlpha(WinColor color, byte alpha) =>
        WinColor.FromArgb(alpha, color.R, color.G, color.B);

    private static WinColor Mix(WinColor a, WinColor b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return WinColor.FromArgb(0xFF,
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));
    }
}
