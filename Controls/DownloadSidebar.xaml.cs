using System;
using System.Collections.Generic;
using CometLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CometLauncher.Controls;

/// <summary>下载页左侧的分类圆列。外观和主菜单（<see cref="SaoMenu"/>）一致。</summary>
public sealed partial class DownloadSidebar : UserControl
{
    /// <summary>选中某个分类，参数是 tag（game / mod / shader / modpack / map / resourcepack）</summary>
    public event Action<string>? Selected;

    private sealed record Def(string Tag, string Label, string Glyph);

    private sealed class Item
    {
        public Def Def = null!;
        public Border Outer = null!;
        public Border Inner = null!;
        public FontIcon Icon = null!;
        public TextBlock Label = null!;
        public TranslateTransform Move = null!;
        public ScaleTransform Pop = null!;   // 点击时「弹一下」
        public int Index;
        public bool Hover;
        public int Anim;        // 展开/收起动画代号：快速进出时只认最后一次回调
    }

    private static readonly Def[] Defs =
    {
        new("game", "游戏", "\uE7FC"),
        new("mod", "模组", "\uE74C"),
        new("shader", "光影", "\uE706"),
        new("modpack", "整合包", "\uE7B8"),
        new("map", "地图", "\uE774"),
        new("resourcepack", "资源包", "\uE8B7")
    };

    private const double OrbSize = 54;
    private const double OrbGap = 15;
    private const double Step = OrbSize + OrbGap;   // 69
    private const double PillWidth = 128;           // 悬停展开后的胶囊宽度

    private static readonly Color RingIdle = Color.FromArgb(0x99, 0xC9, 0xC6, 0xC6);
    private static readonly Color RingOn = Color.FromArgb(0xCC, 0xF3, 0xAF, 0x12);
    private static readonly Color InnerIdle = Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF);
    private static readonly Color InnerOn = Color.FromArgb(0xCC, 0xF3, 0xAF, 0x12);
    private static readonly Color IconIdle = Color.FromArgb(0xFF, 0x6B, 0x6B, 0x6B);
    private static readonly Color IconOn = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);
    // 文字色不再单独写死：收起时用主题色，展开（选中 / 悬停）时统一白色，压在琥珀底上

    private readonly List<Item> _items = new();
    private string _active = "game";

    public DownloadSidebar()
    {
        InitializeComponent();
        Build();
    }

    /// <summary>当前选中的分类 tag</summary>
    public string ActiveTag => _active;

    private void Build()
    {
        OrbCanvas.Children.Clear();
        _items.Clear();

        for (var i = 0; i < Defs.Length; i++)
        {
            var def = Defs[i];

            // 默认就是个圆；悬停时 Width 动画到 PillWidth，圆角不变就成了胶囊
            var outer = new Border
            {
                Width = OrbSize,
                Height = OrbSize,
                CornerRadius = new CornerRadius(OrbSize / 2),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(RingIdle),
                Background = new SolidColorBrush(Color.FromArgb(0x26, 0x00, 0x00, 0x00)),
                HorizontalAlignment = HorizontalAlignment.Left,
                Tag = def.Tag
            };

            var inner = new Border
            {
                Width = OrbSize - 8,
                Height = OrbSize - 8,
                CornerRadius = new CornerRadius((OrbSize - 8) / 2),
                Background = new SolidColorBrush(InnerIdle),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var icon = new FontIcon
            {
                Glyph = def.Glyph,
                FontSize = 24,
                Foreground = new SolidColorBrush(IconIdle)
            };
            inner.Child = icon;

            // 字体/字号/默认颜色由 XAML 样式提供，跟随主题
            var label = new TextBlock
            {
                Text = def.Label,
                Style = (Style)Resources["SidebarLabel"],
                Margin = new Thickness(12, 0, 0, 0),   // 距第二个列的头（= 圆的右边）
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left,
                Opacity = 0                            // 收起时藏起来，展开时淡入
            };

            // 内容层按「描边以内」的宽度排版，两列：第 0 列就是圆的内径，第 1 列放文字。
            // 列宽必须用内径（OrbSize - 4），否则内圆会被 2px 描边挤偏，看着和圆环不同心。
            var content = new Grid { Width = PillWidth - 4, HorizontalAlignment = HorizontalAlignment.Left };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(OrbSize - 4) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(inner, 0);
            Grid.SetColumn(label, 1);

            content.Children.Add(inner);
            content.Children.Add(label);
            outer.Child = content;

            var host = new Grid { Width = 130, Height = OrbSize };
            host.Children.Add(outer);

            var move = new TranslateTransform();
            host.RenderTransform = move;

            // 点击「弹一下」：绕圆心缩放，和闪光同一时刻开始
            var pop = new ScaleTransform();
            outer.RenderTransformOrigin = new Point(0.5, 0.5);
            outer.RenderTransform = pop;

            var item = new Item
            {
                Def = def,
                Outer = outer,
                Inner = inner,
                Icon = icon,
                Label = label,
                Move = move,
                Pop = pop,
                Index = i
            };

            // 悬停 / 点击事件挂在展开后的圆上
            outer.Tapped += (_, _) => Choose(def.Tag);
            outer.PointerEntered += (_, _) => SetHover(item, true);
            outer.PointerExited += (_, _) => SetHover(item, false);

            Canvas.SetLeft(host, 0);
            Canvas.SetTop(host, i * Step);
            OrbCanvas.Children.Add(host);
            _items.Add(item);
        }

        foreach (var item in _items) Paint(item);
    }

    /// <summary>从上方逐个落下（和主菜单同一套参数：0.4s、越靠下越早落、50ms 间隔）</summary>
    public void PlayOpen()
    {
        // 和主菜单呼出同一声音效，圆列落下时同步响
        SaoSound.Play(SaoSound.Kind.Open);

        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            item.Move.Y = -500;

            var anim = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(400),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, item.Move);
            Storyboard.SetTargetProperty(anim, "Y");

            var sb = new Storyboard { BeginTime = TimeSpan.FromMilliseconds((_items.Count - 1 - i) * 50) };
            sb.Children.Add(anim);
            sb.Begin();
        }
    }

    /// <summary>外部触发某个圆的点击闪光（调试 / 联动用；索引 0~N-1）</summary>
    public void PlaySparkleAt(int index)
    {
        if (index < 0 || index >= _items.Count) return;
        PlaySparkle(_items[index]);
    }

    /// <summary>外部切换分类时同步高亮</summary>
    public void SetActive(string tag)
    {
        _active = tag;
        foreach (var item in _items) Paint(item);
    }

    private void Choose(string tag)
    {
        // 和主菜单点圆一样：点就响，点已选中的那个也响
        SaoSound.Play(SaoSound.Kind.Select);

        var clicked = _items.Find(x => x.Def.Tag == tag);
        if (clicked != null) PlaySparkle(clicked);   // 布灵布灵：点哪个闪哪个

        if (_active == tag)
        {
            Selected?.Invoke(tag);
            return;
        }

        _active = tag;
        foreach (var item in _items) Paint(item);
        Selected?.Invoke(tag);
    }

    // ===================== 点击闪光特效 =====================
    // 三层叠出来的「布灵布灵」：
    //   1) 圆心柔光闪一下（径向渐变白→琥珀）
    //   2) 琥珀色光环向外扩散并淡出
    //   3) 8 颗四角星向外飞散、边飞边缩小消失，外加圆本身弹一下
    // 全部用 Storyboard + 临时 UIElement，播完即从画布移除

    private void PlaySparkle(Item item)
    {
        var cx = OrbSize / 2;
        var cy = item.Index * Step + OrbSize / 2;

        AddFlash(cx, cy);
        AddRipple(cx, cy);
        AddStars(cx, cy);
        AddPop(item);
    }

    /// <summary>圆心柔光：一亮即散，给「闪」的第一印象</summary>
    private void AddFlash(double cx, double cy)
    {
        var flash = new Ellipse
        {
            Width = OrbSize,
            Height = OrbSize,
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0xF0, 0xFF, 0xFA, 0xE8), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0x66, 0xFF, 0xD1, 0x66), Offset = 0.55 },
                    new GradientStop { Color = Color.FromArgb(0x00, 0xFF, 0xC0, 0x4D), Offset = 1 }
                }
            }
        };

        Canvas.SetLeft(flash, cx - OrbSize / 2);
        Canvas.SetTop(flash, cy - OrbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.55, ScaleY = 0.55 };
        flash.RenderTransform = scale;
        OrbCanvas.Children.Add(flash);

        var sb = new Storyboard();
        sb.Children.Add(Keys(flash, "Opacity", (0, 0), (80, 1), (150, 1), (460, 0)));
        sb.Children.Add(Keys(scale, "ScaleX", (0, 0.55), (120, 1.6), (460, 2.2)));
        sb.Children.Add(Keys(scale, "ScaleY", (0, 0.55), (120, 1.6), (460, 2.2)));
        Run(sb, flash);
    }

    /// <summary>琥珀光环：一圈涟漪向外推开</summary>
    private void AddRipple(double cx, double cy)
    {
        var ring = new Ellipse
        {
            Width = OrbSize,
            Height = OrbSize,
            StrokeThickness = 2,
            Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xF3, 0xAF, 0x12)),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        Canvas.SetLeft(ring, cx - OrbSize / 2);
        Canvas.SetTop(ring, cy - OrbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.85, ScaleY = 0.85 };
        ring.RenderTransform = scale;
        OrbCanvas.Children.Add(ring);

        var sb = new Storyboard();
        sb.Children.Add(Keys(ring, "Opacity", (0, 0), (70, 0.9), (470, 0)));
        sb.Children.Add(Keys(scale, "ScaleX", (0, 0.85), (480, 2.0)));
        sb.Children.Add(Keys(scale, "ScaleY", (0, 0.85), (480, 2.0)));
        Run(sb, ring);
    }

    /// <summary>星芒：8 颗沿圆周飞散，亮度先亮后灭</summary>
    private void AddStars(double cx, double cy)
    {
        double[] angles = { -90, -45, 0, 45, 90, 135, 180, 225 };
        const double box = 20;   // 星芒画布边长，中心在 (10,10)

        for (var i = 0; i < angles.Length; i++)
        {
            var rad = angles[i] * Math.PI / 180;
            var dist = 24 + (i % 3) * 7;
            var delay = i * 14;

            // 四角星：外半径 9 / 内半径 2.2 的八边形
            var star = new Polygon
            {
                Width = box,
                Height = box,
                Fill = new SolidColorBrush(i % 2 == 0
                    ? Color.FromArgb(0xFF, 0xFF, 0xEE, 0xC2)   // 暖白
                    : Color.FromArgb(0xFF, 0xF3, 0xAF, 0x12)), // 琥珀
                IsHitTestVisible = false,
                Opacity = 0
            };

            for (var k = 0; k < 8; k++)
            {
                var a = k * Math.PI / 4 - Math.PI / 2;
                var r = k % 2 == 0 ? 9.0 : 2.2;
                star.Points.Add(new Point(box / 2 + Math.Cos(a) * r, box / 2 + Math.Sin(a) * r));
            }

            var tf = new CompositeTransform { CenterX = box / 2, CenterY = box / 2 };
            star.RenderTransform = tf;
            Canvas.SetLeft(star, cx - box / 2);
            Canvas.SetTop(star, cy - box / 2);
            OrbCanvas.Children.Add(star);

            var sb = new Storyboard();
            // 闪：亮起 → 停一下 → 灭（同一属性只允许一条动画，所以全部写成关键帧）
            sb.Children.Add(Keys(star, "Opacity",
                (delay, 0), (delay + 70, 1), (delay + 190, 1), (delay + 520, 0)));
            // 飞出去
            sb.Children.Add(Keys(tf, "TranslateX", (delay, 0), (delay + 560, Math.Cos(rad) * dist)));
            sb.Children.Add(Keys(tf, "TranslateY", (delay, 0), (delay + 560, Math.Sin(rad) * dist)));
            // 由小放大再缩没，像一点光炸开
            sb.Children.Add(Keys(tf, "ScaleX", (delay, 0.25), (delay + 150, 1.15), (delay + 560, 0.1)));
            sb.Children.Add(Keys(tf, "ScaleY", (delay, 0.25), (delay + 150, 1.15), (delay + 560, 0.1)));
            Run(sb, star);
        }
    }

    /// <summary>圆本身弹一下：1 → 1.16 → 1（弹性曲线，果冻感）</summary>
    private void AddPop(Item item)
    {
        var sb = new Storyboard();
        foreach (var property in new[] { "ScaleX", "ScaleY" })
        {
            var frames = new DoubleAnimationUsingKeyFrames();
            frames.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 1.0 });
            frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(110),
                Value = 1.16,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(560),
                Value = 1.0,
                EasingFunction = new ElasticEase { Oscillations = 2, Springiness = 5, EasingMode = EasingMode.EaseOut }
            });

            Storyboard.SetTarget(frames, item.Pop);
            Storyboard.SetTargetProperty(frames, property);
            sb.Children.Add(frames);
        }

        sb.Begin();
    }

    /// <summary>把一串 (时刻ms, 值) 写成一条关键帧动画。</summary>
    private static DoubleAnimationUsingKeyFrames Keys(DependencyObject target, string property,
        params (int Ms, double Value)[] frames)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        foreach (var (ms, value) in frames)
        {
            anim.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromMilliseconds(ms),
                Value = value,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, property);
        return anim;
    }

    /// <summary>播放并在结束后摘掉临时元素，并 Stop 掉 Storyboard</summary>
    private void Run(Storyboard sb, UIElement element)
    {
        sb.Completed += (_, _) =>
        {
            sb.Stop();
            OrbCanvas.Children.Remove(element);
        };
        sb.Begin();
    }

    private void SetHover(Item item, bool hover)
    {
        if (item.Hover == hover) return;
        item.Hover = hover;
        Paint(item);
        SetExpanded(item, hover);
    }

    /// <summary>圆 → 胶囊的展开 / 收起。宽度是布局属性，必须开 EnableDependentAnimation；</summary>
    private void SetExpanded(Item item, bool expand)
    {
        var target = expand ? PillWidth : OrbSize;
        var gen = ++item.Anim;

        var width = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(expand ? 190 : 150),
            EasingFunction = new CubicEase { EasingMode = expand ? EasingMode.EaseOut : EasingMode.EaseInOut },
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(width, item.Outer);
        Storyboard.SetTargetProperty(width, "Width");

        var fade = new DoubleAnimation
        {
            To = expand ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(expand ? 110 : 80),
            BeginTime = TimeSpan.FromMilliseconds(expand ? 90 : 0),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, item.Label);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(width);
        sb.Children.Add(fade);
        sb.Completed += (_, _) =>
        {
            if (item.Anim != gen) return;      // 中途又进出过，这次结果作废
            item.Outer.Width = target;         // 先把终点写回基础值，Stop 才不会弹回
            item.Label.Opacity = expand ? 1 : 0;
            sb.Stop();
        };
        sb.Begin();
    }

    private void Paint(Item item)
    {
        var on = item.Def.Tag == _active;
        var hot = on || item.Hover;

        // 展开出来的那块空白跟着状态上色：选中 = 实心琥珀（和圆环同一个橙），悬停 = 淡琥珀
        item.Outer.Background = new SolidColorBrush(on
            ? Color.FromArgb(0xE6, 0xF3, 0xAF, 0x12)
            : hot
                ? Color.FromArgb(0x3D, 0xF3, 0xAF, 0x12)
                : Color.FromArgb(0x26, 0x00, 0x00, 0x00));

        item.Outer.BorderBrush = new SolidColorBrush(on ? RingOn : hot ? Color.FromArgb(0xB3, 0xF3, 0xAF, 0x12) : RingIdle);
        item.Inner.Background = new SolidColorBrush(on ? InnerOn : InnerIdle);
        item.Icon.Foreground = new SolidColorBrush(on ? IconOn : IconIdle);

        // 展开块底色：选中 = 实心琥珀，悬停 = 淡琥珀
        if (hot) item.Label.Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        else item.Label.ClearValue(TextBlock.ForegroundProperty);
    }
}
