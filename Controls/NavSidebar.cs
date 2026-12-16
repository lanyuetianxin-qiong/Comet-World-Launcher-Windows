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

/// <summary>一个左侧导航项：tag 用来切页，Label 是展开后显示的中文，Glyph 是 Segoe Fluent 字形</summary>
public sealed record NavSidebarItem(string Tag, string Label, string Glyph);

/// <summary>
/// 通用左侧导航圆列（外观与下载页 / 设置页的侧边一致：默认一颗圆，悬停展开成胶囊，
/// 点选有闪光 + 回弹）。强调色默认浅绿，新页面统一用它，别再写字号列表那种纯文字导航。
/// </summary>
public sealed class NavSidebar : UserControl
{
    /// <summary>选中某个导航项，参数是 tag</summary>
    public event Action<string>? Selected;

    /// <summary>默认强调色：浅绿（#52C97F）</summary>
    public static readonly Color DefaultAccent = Color.FromArgb(0xFF, 0x52, 0xC9, 0x7F);

    private sealed class Item
    {
        public NavSidebarItem Def = null!;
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

    private readonly List<Item> _items = new();
    private readonly Canvas _canvas;
    private string _active = "";

    // 尺寸：和下载页 / 设置页的侧边完全一致（54 的圆、15 的间距、24 的图标）
    private double _orbSize = 54;
    private double _orbGap = 15;
    private double _iconSize = 24;

    /// <summary>胶囊总宽：按最长的那条文字算出来，避免「资源包管理」被截成「资源包…」</summary>
    private double _pillWidth = 128;

    /// <summary>圆右边留给文字的区域宽度（文字在里面居中）</summary>
    private double _labelArea = 74;

    private const double LabelFontSize = 14;

    // 颜色（由强调色算出来）
    private Color _accent = DefaultAccent;
    private Color _ringIdle = Color.FromArgb(0x99, 0xC9, 0xC6, 0xC6);
    private Color _ringOn;
    private Color _ringHot;
    private Color _innerIdle = Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF);
    private Color _innerOn;
    private Color _iconIdle = Color.FromArgb(0xFF, 0x6B, 0x6B, 0x6B);
    private Color _iconOn = Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF);

    public NavSidebar()
    {
        _canvas = new Canvas
        {
            // 只给胶囊本身留宽度：多留的空白就是导航和右侧内容之间那条大缝隙
            Width = _pillWidth + 2,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };

        Content = new Grid { Children = { _canvas } };
        ApplyAccent(DefaultAccent);
    }

    /// <summary>当前选中的 tag</summary>
    public string ActiveTag => _active;

    /// <summary>圆的大小（默认 44，页面矮时调小）</summary>
    public double OrbSize
    {
        get => _orbSize;
        set => _orbSize = value;
    }

    /// <summary>两个圆之间的间距</summary>
    public double OrbGap
    {
        get => _orbGap;
        set => _orbGap = value;
    }

    /// <summary>把强调色换成指定颜色（环、内圆、选中底、闪光一起换）</summary>
    public void SetAccent(Color accent)
    {
        ApplyAccent(accent);
        foreach (var item in _items) Paint(item);
    }

    private void ApplyAccent(Color accent)
    {
        _accent = accent;
        _ringOn = Color.FromArgb(0xCC, accent.R, accent.G, accent.B);
        _ringHot = Color.FromArgb(0xB3, accent.R, accent.G, accent.B);
        _innerOn = Color.FromArgb(0xCC, accent.R, accent.G, accent.B);
    }

    /// <summary>按给定的项重建导航（tag / 文字 / 字形）</summary>
    public void Configure(IReadOnlyList<NavSidebarItem> items, string? active = null)
    {
        _canvas.Children.Clear();
        _items.Clear();

        // 按最长的那条文字量一次：文字区够宽才不会出现「资源包…」这种省略号
        var maxText = 0.0;
        foreach (var it in items)
        {
            var probe = new TextBlock { Text = it.Label, FontSize = LabelFontSize };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var width = probe.DesiredSize.Width;
            if (width < 1) width = it.Label.Length * LabelFontSize;   // Measure 量不出来就按字数估
            maxText = Math.Max(maxText, width);
        }

        // 两边各留 12px：文字不会贴到胶囊边缘，看起来才像"居中"
        _labelArea = Math.Max(76, Math.Ceiling(maxText) + 24);
        _pillWidth = _orbSize + _labelArea;
        _canvas.Width = _pillWidth + 2;

        var step = _orbSize + _orbGap;

        for (var i = 0; i < items.Count; i++)
        {
            var def = items[i];

            // 默认就是个圆；悬停时 Width 动画到胶囊宽度，圆角不变就成了胶囊
            var outer = new Border
            {
                Width = _orbSize,
                Height = _orbSize,
                CornerRadius = new CornerRadius(_orbSize / 2),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(_ringIdle),
                Background = new SolidColorBrush(Color.FromArgb(0x26, 0x00, 0x00, 0x00)),
                HorizontalAlignment = HorizontalAlignment.Left,
                Tag = def.Tag
            };

            var inner = new Border
            {
                Width = _orbSize - 8,
                Height = _orbSize - 8,
                CornerRadius = new CornerRadius((_orbSize - 8) / 2),
                Background = new SolidColorBrush(_innerIdle),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var icon = new FontIcon
            {
                Glyph = def.Glyph,
                FontSize = _iconSize,
                Foreground = new SolidColorBrush(_iconIdle)
            };
            inner.Child = icon;

            // 文字固定白色，压在选中 / 悬停的彩色胶囊上
            var label = new TextBlock
            {
                Text = def.Label,
                FontSize = LabelFontSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
                Opacity = 0,                                  // 收起时藏起来，展开时淡入
                IsHitTestVisible = false                      // 收起时它超出圆的可见范围，别替圆吃点击
            };

            // 两列排版：左列正好是「描边以内」的圆内径，右列是文字区。
            // 注意 Border 的 2px 描边会吃掉外框尺寸，列宽必须用内径，否则圆会被推偏。
            const double ring = 2;
            var content = new Grid
            {
                Width = _pillWidth - ring * 2,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_orbSize - ring * 2) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Grid.SetColumn(inner, 0);
            Grid.SetColumn(label, 1);
            label.Margin = new Thickness(2, 0, 4, 0);

            content.Children.Add(inner);
            content.Children.Add(label);
            outer.Child = content;

            var host = new Grid { Width = _pillWidth, Height = _orbSize };
            host.Children.Add(outer);

            var move = new TranslateTransform();
            host.RenderTransform = move;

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

            outer.Tapped += (_, _) => Choose(def.Tag);
            outer.PointerEntered += (_, _) => SetHover(item, true);
            outer.PointerExited += (_, _) => SetHover(item, false);

            Canvas.SetLeft(host, 0);
            Canvas.SetTop(host, i * step);
            _canvas.Children.Add(host);
            _items.Add(item);
        }

        _canvas.Height = items.Count == 0 ? 0 : (items.Count - 1) * step + _orbSize;

        _active = active ?? (items.Count > 0 ? items[0].Tag : "");
        foreach (var item in _items) Paint(item);
    }

    /// <summary>从上方逐个落下（和下载页 / 设置页同一套参数）</summary>
    public void PlayOpen()
    {
        if (_items.Count == 0) return;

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

    // ===================== 点击闪光特效 =====================

    private void PlaySparkle(Item item)
    {
        var cx = _orbSize / 2;
        var cy = item.Index * (_orbSize + _orbGap) + _orbSize / 2;

        AddFlash(cx, cy);
        AddRipple(cx, cy);
        AddStars(cx, cy);
        AddPop(item);
    }

    private void AddFlash(double cx, double cy)
    {
        var flash = new Ellipse
        {
            Width = _orbSize,
            Height = _orbSize,
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Fill = new RadialGradientBrush
            {
                GradientStops =
                {
                    new GradientStop { Color = Color.FromArgb(0xF0, 0xEC, 0xFF, 0xF2), Offset = 0 },
                    new GradientStop { Color = Color.FromArgb(0x66, _accent.R, _accent.G, _accent.B), Offset = 0.55 },
                    new GradientStop { Color = Color.FromArgb(0x00, _accent.R, _accent.G, _accent.B), Offset = 1 }
                }
            }
        };

        Canvas.SetLeft(flash, cx - _orbSize / 2);
        Canvas.SetTop(flash, cy - _orbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.55, ScaleY = 0.55 };
        flash.RenderTransform = scale;
        _canvas.Children.Add(flash);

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
            Width = _orbSize,
            Height = _orbSize,
            StrokeThickness = 2,
            Stroke = new SolidColorBrush(_accent),
            IsHitTestVisible = false,
            Opacity = 0,
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        Canvas.SetLeft(ring, cx - _orbSize / 2);
        Canvas.SetTop(ring, cy - _orbSize / 2);

        var scale = new ScaleTransform { ScaleX = 0.85, ScaleY = 0.85 };
        ring.RenderTransform = scale;
        _canvas.Children.Add(ring);

        var sb = new Storyboard();
        sb.Children.Add(Keys(ring, "Opacity", (0, 0.9), (470, 0)));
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
                    ? Color.FromArgb(0xFF, 0xEE, 0xFF, 0xF3)   // 冷白偏绿
                    : _accent),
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
            _canvas.Children.Add(star);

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
            _canvas.Children.Remove(element);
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
        var target = expand ? _pillWidth : _orbSize;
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

        // 展开出来的那块跟着状态上色：选中 = 实心强调色，悬停 = 淡化强调色
        item.Outer.Background = new SolidColorBrush(on
            ? Color.FromArgb(0xE6, _accent.R, _accent.G, _accent.B)
            : hot
                ? Color.FromArgb(0x3D, _accent.R, _accent.G, _accent.B)
                : Color.FromArgb(0x26, 0x00, 0x00, 0x00));

        item.Outer.BorderBrush = new SolidColorBrush(on ? _ringOn : hot ? _ringHot : _ringIdle);
        item.Inner.Background = new SolidColorBrush(on ? _innerOn : _innerIdle);

        var iconColor = on ? _iconOn : _iconIdle;
        item.Icon.Foreground = new SolidColorBrush(iconColor);
        // 文字透明度只由展开/收起动画控制（收起 0 / 展开 1），这里不能碰
    }
}
