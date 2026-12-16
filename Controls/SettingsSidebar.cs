using System;
using System.Collections.Generic;
using CometLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CometLauncher.Controls;

/// <summary>
/// 设置页左侧的分类圆列：外观与下载页左侧（<see cref="DownloadSidebar"/>）一致，
/// 只是强调色换成主色蓝（下载页那份是琥珀橙），悬停展开成胶囊，点选有闪光。
/// </summary>
public sealed class SettingsSidebar : UserControl
{
    /// <summary>选中某个分类，参数是 tag（general / game / download / appearance / maintain / about）</summary>
    public event Action<string>? Selected;

    /// <summary>一个分类：字形图标（Glyph）或矢量图形（Puzzle / Box）二选一</summary>
    private enum IconKind { Glyph, Puzzle, Box }

    private sealed record Def(string Tag, string Label, string Glyph, IconKind Kind = IconKind.Glyph);

    private sealed class Item
    {
        public Def Def = null!;
        public Border Outer = null!;
        public Border Inner = null!;
        public FontIcon? Icon;
        public Microsoft.UI.Xaml.Shapes.Path? IconPath;   // 拼图分类用矢量图形，不用字体
        public TextBlock Label = null!;
        public TranslateTransform Move = null!;
        public ScaleTransform Pop = null!;   // 点击时「弹一下」
        public int Index;
        public bool Hover;
        public int Anim;        // 展开/收起动画代号：快速进出时只认最后一次回调
    }

    private static readonly Def[] Defs =
    {
        new("general", "通用", "\uE713"),
        new("game", "游戏", "\uE7FC"),
        new("download", "下载", "\uE896"),
        new("appearance", "外观", "\uE790"),
        new("toolbox", "百宝箱", "", IconKind.Box),
        new("plugins", "插件", "", IconKind.Puzzle),
        new("maintain", "维护", "\uE90F"),
        new("about", "关于", "\uE946")
    };

    private const double OrbSize = 54;
    private const double OrbGap = 15;
    private const double Step = OrbSize + OrbGap;   // 69
    private const double PillWidth = 128;           // 悬停展开后的胶囊宽度

    // 强调色：主色蓝 #2F6BFF（下载页那份用的是琥珀 #F3AF12）
    private static readonly Color Accent = Color.FromArgb(0xFF, 0x2F, 0x6B, 0xFF);
    private static readonly Color RingIdle = Color.FromArgb(0x99, 0xC9, 0xC6, 0xC6);
    private static readonly Color RingOn = Color.FromArgb(0xCC, 0x2F, 0x6B, 0xFF);
    private static readonly Color RingHot = Color.FromArgb(0xB3, 0x2F, 0x6B, 0xFF);
    private static readonly Color InnerIdle = Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF);
    private static readonly Color InnerOn = Color.FromArgb(0xCC, 0x2F, 0x6B, 0xFF);
    private static readonly Color IconIdle = Color.FromArgb(0xFF, 0x6B, 0x6B, 0x6B);
    private static readonly Color IconOn = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

    private readonly List<Item> _items = new();
    private readonly Canvas _orbCanvas;
    private string _active = "general";

    public SettingsSidebar()
    {
        var root = new Grid();
        _orbCanvas = new Canvas
        {
            // 宽度只给胶囊本身（128 + 2），多留的空白就是导航和内容之间的缝
            Width = PillWidth + 2,
            Height = Step * Defs.Length,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        root.Children.Add(_orbCanvas);
        Content = root;

        Build();
    }

    /// <summary>当前选中的分类 tag</summary>
    public string ActiveTag => _active;

    private void Build()
    {
        _orbCanvas.Children.Clear();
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

            FontIcon? icon = null;
            Microsoft.UI.Xaml.Shapes.Path? iconPath = null;

            if (def.Kind != IconKind.Glyph)
            {
                // 矢量图标（拼图 / 百宝箱）：只描边不填充，跟其它分类的线条图标一个调子（颜色在 Paint 里同步到 Stroke）
                var data = def.Kind == IconKind.Puzzle ? PuzzleGeometry.Create() : BoxGeometry.Create();
                iconPath = new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = data,
                    Width = 24,
                    Height = 24,
                    Stretch = Stretch.Uniform,
                    Fill = null,
                    Stroke = new SolidColorBrush(IconIdle),
                    StrokeThickness = 1.6,
                    StrokeLineJoin = PenLineJoin.Round,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                inner.Child = iconPath;
            }
            else
            {
                icon = new FontIcon
                {
                    Glyph = def.Glyph,
                    FontSize = 24,
                    Foreground = new SolidColorBrush(IconIdle)
                };
                inner.Child = icon;
            }

            // 文字色跟主题走（收起的圆里看不见），展开时统一白色压在蓝底上
            var label = new TextBlock
            {
                Text = def.Label,
                FontSize = 14,
                Margin = new Thickness(12, 0, 0, 0),   // 距第二个列的头（= 圆的右边）
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Left,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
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

            var host = new Grid { Width = PillWidth + 2, Height = OrbSize };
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
                IconPath = iconPath,
                Label = label,
                Move = move,
                Pop = pop,
                Index = i
            };

            outer.Tapped += (_, _) => Choose(def.Tag);
            outer.PointerEntered += (_, _) => SetHover(item, true);
            outer.PointerExited += (_, _) => SetHover(item, false);

            Canvas.SetLeft(host, 0);
            Canvas.SetTop(host, i * Step);
            _orbCanvas.Children.Add(host);
            _items.Add(item);
        }

        foreach (var item in _items) Paint(item);
    }

    /// <summary>从上方逐个落下（和下载页同一套参数：0.4s、越靠下越早落、50ms 间隔）</summary>
    public void PlayOpen()
    {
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

    /// <summary>外部切换分类时同步高亮</summary>
    public void SetActive(string tag)
    {
        if (_active == tag) return;
        _active = tag;
        foreach (var item in _items) Paint(item);
    }

    private void Choose(string tag)
    {
        SaoSound.Play(SaoSound.Kind.Select);

        var clicked = _items.Find(x => x.Def.Tag == tag);
        if (clicked != null) PlaySparkle(clicked);

        if (_active != tag)
        {
            _active = tag;
            foreach (var item in _items) Paint(item);
        }

        Selected?.Invoke(tag);
    }

    // ===================== 点击闪光特效（与下载页同款，颜色改蓝） =====================

    private void PlaySparkle(Item item)
    {
        var cx = OrbSize / 2;
        var cy = item.Index * Step + OrbSize / 2;

        AddFlash(cx, cy);
        AddRipple(cx, cy);
        AddStars(cx, cy);
        AddPop(item);
    }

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
                    new GradientStop { Color = Color.FromArgb(0xF0, 0xEA, 0xF1, 0xFF), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0x66, 0x8C, 0xAB, 0xFF), Offset = 0.55 },
                    new GradientStop { Color = Color.FromArgb(0x00, 0x5B, 0x8C, 0xFF), Offset = 1 }
                }
            }
        };

        Canvas.SetLeft(flash, cx - OrbSize / 2);
        Canvas.SetTop(flash, cy - OrbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.55, ScaleY = 0.55 };
        flash.RenderTransform = scale;
        _orbCanvas.Children.Add(flash);

        var sb = new Storyboard();
        sb.Children.Add(Keys(flash, "Opacity", (0, 0), (80, 1), (150, 1), (460, 0)));
        sb.Children.Add(Keys(scale, "ScaleX", (0, 0.55), (120, 1.6), (460, 2.2)));
        sb.Children.Add(Keys(scale, "ScaleY", (0, 0.55), (120, 1.6), (460, 2.2)));
        Run(sb, flash);
    }

    private void AddRipple(double cx, double cy)
    {
        var ring = new Ellipse
        {
            Width = OrbSize,
            Height = OrbSize,
            StrokeThickness = 2,
            Stroke = new SolidColorBrush(Accent),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        Canvas.SetLeft(ring, cx - OrbSize / 2);
        Canvas.SetTop(ring, cy - OrbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.85, ScaleY = 0.85 };
        ring.RenderTransform = scale;
        _orbCanvas.Children.Add(ring);

        var sb = new Storyboard();
        sb.Children.Add(Keys(ring, "Opacity", (0, 0), (70, 0.9), (470, 0)));
        sb.Children.Add(Keys(scale, "ScaleX", (0, 0.85), (480, 2.0)));
        sb.Children.Add(Keys(scale, "ScaleY", (0, 0.85), (480, 2.0)));
        Run(sb, ring);
    }

    private void AddStars(double cx, double cy)
    {
        double[] angles = { -90, -45, 0, 45, 90, 135, 180, 225 };
        const double box = 20;

        for (var i = 0; i < angles.Length; i++)
        {
            var rad = angles[i] * Math.PI / 180;
            var dist = 24 + (i % 3) * 7;
            var delay = i * 14;

            var star = new Polygon
            {
                Width = box,
                Height = box,
                Fill = new SolidColorBrush(i % 2 == 0
                    ? Color.FromArgb(0xFF, 0xE6, 0xEF, 0xFF)   // 冷白
                    : Accent),                                 // 主色蓝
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
            _orbCanvas.Children.Add(star);

            var sb = new Storyboard();
            sb.Children.Add(Keys(star, "Opacity",
                (delay, 0), (delay + 70, 1), (delay + 190, 1), (delay + 520, 0)));
            sb.Children.Add(Keys(tf, "TranslateX", (delay, 0), (delay + 560, Math.Cos(rad) * dist)));
            sb.Children.Add(Keys(tf, "TranslateY", (delay, 0), (delay + 560, Math.Sin(rad) * dist)));
            sb.Children.Add(Keys(tf, "ScaleX", (delay, 0.25), (delay + 150, 1.15), (delay + 560, 0.1)));
            sb.Children.Add(Keys(tf, "ScaleY", (delay, 0.25), (delay + 150, 1.15), (delay + 560, 0.1)));
            Run(sb, star);
        }
    }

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

    private void Run(Storyboard sb, UIElement element)
    {
        sb.Completed += (_, _) =>
        {
            sb.Stop();
            _orbCanvas.Children.Remove(element);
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

    /// <summary>圆 → 胶囊的展开 / 收起（宽度是布局属性，必须开 EnableDependentAnimation）</summary>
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

        // 展开出来的那块跟着状态上色：选中 = 实心蓝，悬停 = 淡蓝
        item.Outer.Background = new SolidColorBrush(on
            ? Color.FromArgb(0xE6, 0x2F, 0x6B, 0xFF)
            : hot
                ? Color.FromArgb(0x3D, 0x2F, 0x6B, 0xFF)
                : Color.FromArgb(0x26, 0x00, 0x00, 0x00));

        item.Outer.BorderBrush = new SolidColorBrush(on ? RingOn : hot ? RingHot : RingIdle);
        item.Inner.Background = new SolidColorBrush(on ? InnerOn : InnerIdle);

        var iconColor = on ? IconOn : IconIdle;
        if (item.Icon != null) item.Icon.Foreground = new SolidColorBrush(iconColor);
        if (item.IconPath != null) item.IconPath.Stroke = new SolidColorBrush(iconColor);
        // 文字透明度只由展开/收起动画控制（收起 0 / 展开 1），这里不能碰
    }
}
