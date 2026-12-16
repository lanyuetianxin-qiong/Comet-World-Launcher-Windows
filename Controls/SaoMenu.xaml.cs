using System;
using System.Collections.Generic;
using CometLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;

namespace CometLauncher.Controls;

/// <summary>艾恩葛朗特系统菜单</summary>
public sealed partial class SaoMenu : UserControl
{
    public event Action<string>? Navigate;
    public event Action<int>? SwitchInstance;
    public event Action<int>? SwitchAccount;
    public event Action? ToggleTheme;
    public event Action? RequestClose;
    /// <summary>电源子菜单：game / shutdown / restart / quit</summary>
    public event Action<string>? PowerAction;
    public event Action? LinkStart;      // 圆列最上面那个「Link Start」：直接启动游戏
    public event Action<bool>? PointerInsideChanged;

    private sealed record OrbDef(string Tag, string Glyph);

    private sealed class OrbItem
    {
        public OrbDef Def = null!;
        public Button Button = null!;
        public Border Outer = null!;
        public Border Inner = null!;
        public FontIcon Icon = null!;
        public TranslateTransform Move = null!;
        public ScaleTransform Scale = null!;
        public bool Hover;
        public int HoverAnim;      // 悬停缩放动画代号：快速进出时只认最后一次回调
    }

    private static readonly OrbDef[] Orbs =
    {
        new("home", "\uE80F"),        // 主页
        new("launch", "\uE7FC"),      // 游戏实例
        new("download", "\uE896"),    // 下载
        new("online", "\uE774"),      // 联机
        new("settings", "\uE713"),    // 设置
        new("account", "\uE77B"),     // 账户
        new("__close__", "\uE7E8")    // 电源：退出游戏 / 关机 / 重启 / 关闭启动器
    };

    /// <summary>11 月 6 日（不限年份）：SAO 事件日，Log Out 和系统那几项失灵</summary>
    private static bool IsEventDay => DateTime.Now.Month == 11 && DateTime.Now.Day == 6;

    private const double BarWidth = 130;     // 子菜单条的默认宽度

    private const double OrbSize = 54;
    private const double OrbGap = 15;
    private const double Step = OrbSize + OrbGap;   // 69

    // 原版配色
    private static readonly Color RingIdle = Color.FromArgb(0x99, 0xC9, 0xC6, 0xC6);
    private static readonly Color RingOn = Color.FromArgb(0x99, 0xF3, 0xAF, 0x12);
    private static readonly Color InnerIdle = Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF);
    private static readonly Color InnerOn = Color.FromArgb(0xCC, 0xF3, 0xAF, 0x12);
    private static readonly Color IconIdle = Color.FromArgb(0xFF, 0xB9, 0xB7, 0xB7);
    private static readonly Color IconOn = Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
    // 悬停（未点亮）配色：外环实琥珀、内圆提亮、图标压深
    private static readonly Color RingHover = Color.FromArgb(0xCC, 0xF3, 0xAF, 0x12);
    private static readonly Color InnerHover = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
    private static readonly Color IconHover = Color.FromArgb(0xFF, 0x5E, 0x5E, 0x5E);
    private static readonly Color BarBg = Color.FromArgb(0xD9, 0xFF, 0xFF, 0xFF);
    private static readonly Color BarHover = Color.FromArgb(0xFF, 0xDE, 0xA6, 0x20);
    private static readonly Color BarHoverText = Color.FromArgb(0xFF, 0xFB, 0xF5, 0xE7);
    private static readonly Color BarText = Color.FromArgb(0xFF, 0x33, 0x33, 0x33);

    private readonly List<OrbItem> _orbs = new();
    private readonly List<string> _instanceNames = new();
    private readonly List<string> _accountNames = new();
    private int _currentInstance = -1;
    private int _currentAccount = -1;
    private bool _gameRunning;        // 游戏在跑 → 电源第一项是 Log Out，否则是 Link Start
    private string _currentPage = "home";
    private string? _activeTag;
    private string _playerName = "";
    private bool _darkMode;
    private bool _open;
    private double _anchorX = 400;    // 打开时的鼠标位置，窗口尺寸变化后按它重新贴边
    private double _anchorY = 300;
    private Storyboard? _exitBoard;   // 关闭动画：必须 Stop 才能把 ExitShift.X 的控制权收回来

    /// <summary>当前主题（打开菜单前由主窗口赋值）</summary>
    public bool DarkMode { get => _darkMode; set => _darkMode = value; }

    public SaoMenu()
    {
        InitializeComponent();
        BuildOrbs();
        StartBreath();

        // 窗口尺寸变化时重新贴边
        Root.SizeChanged += (_, _) =>
        {
            if (_open) Place(_anchorX, _anchorY);
        };

        // 菜单自身尺寸变化（信息面板展开 / 子菜单展开）时也重新贴边，避免右侧被挤出窗口
        Position.SizeChanged += (_, _) =>
        {
            if (_open) Place(_anchorX, _anchorY);
        };

    }

    // ================= 圆形主菜单 =================

    private void BuildOrbs()
    {
        OrbCanvas.Children.Clear();
        _orbs.Clear();

        for (var i = 0; i < Orbs.Length; i++)
        {
            var def = Orbs[i];

            var outer = new Border
            {
                Width = OrbSize,
                Height = OrbSize,
                CornerRadius = new CornerRadius(OrbSize / 2),
                BorderThickness = new Thickness(2),
                BorderBrush = new SolidColorBrush(RingIdle)
            };

            // 悬停放大的支点：缩放挂在内容圆上，不影响 Button 的命中区域
            var scale = new ScaleTransform();
            outer.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            outer.RenderTransform = scale;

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
                FontSize = 26,
                Foreground = new SolidColorBrush(IconIdle)
            };
            inner.Child = icon;
            outer.Child = inner;

            var move = new TranslateTransform { Y = -500 };
            var clear = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));

            var button = new Button
            {
                Content = outer,
                Width = OrbSize,
                Height = OrbSize,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(OrbSize / 2),
                Background = clear,
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,      // 键盘焦点那圈虚线 / 白框也不要
                RenderTransform = move
            };

            // 去掉按钮模板默认的悬停底板
            foreach (var key in new[]
                     {
                         "ButtonBackground", "ButtonBackgroundPointerOver",
                         "ButtonBackgroundPressed", "ButtonBackgroundDisabled",
                         "ButtonBorderBrush", "ButtonBorderBrushPointerOver",
                         "ButtonBorderBrushPressed", "ButtonBorderBrushDisabled"
                     })
            {
                button.Resources[key] = clear;
            }
            Canvas.SetLeft(button, 0);
            Canvas.SetTop(button, 0);

            var item = new OrbItem
            {
                Def = def, Button = button, Outer = outer, Inner = inner, Icon = icon,
                Move = move, Scale = scale
            };
            var captured = item;
            button.Click += (_, _) => OnOrbClick(captured);
            button.PointerEntered += (_, _) => SetOrbHover(captured, true);
            button.PointerExited += (_, _) => SetOrbHover(captured, false);

            OrbCanvas.Children.Add(button);
            _orbs.Add(item);
        }

        // 圆列高度按圆的个数算，以后加减圆不用再改 XAML 里的固定高度
        OrbCanvas.Height = (Orbs.Length - 1) * Step + OrbSize;

        // 左侧面板和圆列同高：轮转后账户圆会跑到最下面，面板太矮三角就够不着
        LeftInfo.SetPanelHeight(OrbCanvas.Height);
    }

    private void OnOrbClick(OrbItem item)
    {
        var index = _orbs.IndexOf(item);

        SaoSound.Play(SaoSound.Kind.Select);

        // 再点一次已点亮的圆 = 收起子菜单（原版就是这个逻辑）
        if (_activeTag == item.Def.Tag)
        {
            Deactivate();
            return;
        }

        Activate(index);
    }

    private void Activate(int index)
    {
        if (index < 0 || index >= _orbs.Count) return;

        RotateTo(index);                       // 被点的圆旋转升到第一位
        var item = _orbs[0];
        _activeTag = item.Def.Tag;

        foreach (var o in _orbs) PaintOrb(o, on: false);
        PaintOrb(item, on: true);

        UpdateArrowTarget();                   // 轮转后「账户」换了位置，箭头跟着挪
        ShowSubItems(item.Def.Tag);            // 右侧长条滑出
        PlaySubSound();
    }

    private void Deactivate()
    {
        _activeTag = null;
        foreach (var o in _orbs) PaintOrb(o, on: false);
        HideSubItems();
    }

    private void PaintOrb(OrbItem o, bool on)
    {
        var hover = !on && o.Hover;

        o.Outer.BorderBrush = new SolidColorBrush(on ? RingOn : hover ? RingHover : RingIdle);
        o.Inner.Background = new SolidColorBrush(on ? InnerOn : hover ? InnerHover : InnerIdle);
        o.Icon.Foreground = new SolidColorBrush(on ? IconOn : hover ? IconHover : IconIdle);
    }

    /// <summary>悬停高亮：外环换成实琥珀 + 图标压深 + 内容圆轻微放大，移开原样退回</summary>
    private void SetOrbHover(OrbItem item, bool hover)
    {
        if (item.Hover == hover) return;
        item.Hover = hover;
        PaintOrb(item, on: item.Def.Tag == _activeTag);

        var to = hover ? 1.07 : 1.0;
        var gen = ++item.HoverAnim;
        var duration = TimeSpan.FromMilliseconds(hover ? 130 : 150);

        var sx = new DoubleAnimation
        {
            To = to,
            Duration = duration,
            EasingFunction = new CubicEase { EasingMode = hover ? EasingMode.EaseOut : EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(sx, item.Scale);
        Storyboard.SetTargetProperty(sx, "ScaleX");

        var sy = new DoubleAnimation
        {
            To = to,
            Duration = duration,
            EasingFunction = new CubicEase { EasingMode = hover ? EasingMode.EaseOut : EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(sy, item.Scale);
        Storyboard.SetTargetProperty(sy, "ScaleY");

        var sb = new Storyboard();
        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Completed += (_, _) =>
        {
            if (item.HoverAnim != gen) return;   // 已经被后来的进出接管
            item.Scale.ScaleX = to;              // 先写回基础值再 Stop，避免弹回
            item.Scale.ScaleY = to;
            sb.Stop();
        };
        sb.Begin();
    }

    /// <summary>让左侧面板的小三角对准「账户」圆，重排后需重新指向</summary>
    private void UpdateArrowTarget()
    {
        var idx = _orbs.FindIndex(o => o.Def.Tag == "account");
        if (idx < 0) return;
        LeftInfo.PointAt(idx * Step + OrbSize / 2);
    }

    /// <summary>圆列轮转：index 之前的项搬到末尾，被点的圆升到第一位（40ms/格）</summary>
    private void RotateTo(int index)
    {
        for (var a = 0; a < index; a++)
        {
            var first = _orbs[0];
            _orbs.RemoveAt(0);
            _orbs.Add(first);
        }

        for (var i = 0; i < _orbs.Count; i++)
        {
            var target = i * Step;
            var item = _orbs[i];
            if (Math.Abs(item.Move.Y - target) < 0.5) continue;

            var anim = new DoubleAnimation
            {
                To = target,
                Duration = TimeSpan.FromMilliseconds(240),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, item.Move);
            Storyboard.SetTargetProperty(anim, "Y");
            var sb = new Storyboard();
            sb.Children.Add(anim);
            sb.Begin();
        }
    }

    // ================= 二级长条菜单 =================

    private void ShowSubItems(string orbTag)
    {
        SubList.Children.Clear();

        var entries = BuildEntries(orbTag);

        // 电源列的字长（「关闭 Comet World」「重启 NerveGear」），按最长那条把整列一起拉宽，
        // 不出现省略号；其余列保持原宽度
        var barWidth = BarWidth;
        if (orbTag == "__close__")
            barWidth = Math.Max(BarWidth, LongestLabelWidth(entries) + 48);

        foreach (var e in entries)
            SubList.Children.Add(CreateBar(e.Tag, e.Glyph, e.Label, e.InstanceIndex, barWidth));

        var count = SubList.Children.Count;

        // 整列子菜单相对第一个圆的中心（y=27）垂直居中，项多到装不下就贴顶
        var height = count * 43;
        var top = Math.Max(0, 27 - height / 2.0);
        ChildHost.Margin = new Thickness(86, top, 0, 0);
        LineBar.Height = Math.Max(0, height - 9);      // 原版：项高 43，末尾减掉 9

        // 小三角要对着点亮的那个圆（轮转后被点的圆永远在第一位，圆心 y=27）。
        // 不能用 VerticalAlignment=Center：项一多列表贴顶，中心就落在圆列的空档上了
        Arrow.VerticalAlignment = VerticalAlignment.Top;
        Arrow.Margin = new Thickness(-24, 27 - top - 8.5, 0, 0);

        Fade(LineBar, 1, 200);
        Fade(Arrow, 1, 200);

        SubList.IsHitTestVisible = true;
        SubShift.Y = -100;
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(250),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(move, SubShift);
        Storyboard.SetTargetProperty(move, "Y");

        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(250) };
        Storyboard.SetTarget(fade, SubList);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sb = new Storyboard { BeginTime = TimeSpan.FromMilliseconds(250) };  // 原版延迟 250ms
        sb.Children.Add(move);
        sb.Children.Add(fade);
        sb.Begin();

        // 子菜单展开后重新夹一次窗口边界
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_open) Place(_anchorX, _anchorY);
        });
    }

    private void HideSubItems()
    {
        SubList.IsHitTestVisible = false;
        Fade(LineBar, 0, 200);
        Fade(Arrow, 0, 200);

        var move = new DoubleAnimation { To = -100, Duration = TimeSpan.FromMilliseconds(250) };
        Storyboard.SetTarget(move, SubShift);
        Storyboard.SetTargetProperty(move, "Y");
        var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(250) };
        Storyboard.SetTarget(fade, SubList);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(move);
        sb.Children.Add(fade);
        sb.Begin();
    }

    private List<(string Tag, string Glyph, string Label, int InstanceIndex)> BuildEntries(string orbTag)
    {
        var list = new List<(string, string, string, int)>();

        switch (orbTag)
        {
            case "home":
                list.Add(("home", "\uE80F", "主页", -1));
                list.Add(("__linkstart__", "\uE768", "Link Start", -1));   // 直接启动游戏
                break;

            case "launch":
                list.Add(("launch", "\uE7FC", "游戏实例", -1));
                for (var i = 0; i < _instanceNames.Count; i++)
                {
                    // 当前实例靠整行黄色高亮区分，名字前面不再加点
                    list.Add(("__inst__" + i, "\uE71D", _instanceNames[i], i));
                }
                break;

            case "download":
                // 下载页左侧的那些分类，一个个列出来，点哪个直接落到那个分类
                list.Add(("__dl__game", "\uE7FC", "游戏", -1));
                list.Add(("__dl__mod", "\uE74C", "模组", -1));
                list.Add(("__dl__shader", "\uE706", "光影", -1));
                list.Add(("__dl__modpack", "\uE7B8", "整合包", -1));
                list.Add(("__dl__map", "\uE774", "地图", -1));
                list.Add(("__dl__resourcepack", "\uE8B7", "资源包", -1));
                break;

            case "online":
                list.Add(("online", "\uE774", "联机", -1));
                break;

            case "settings":
                // 设置页的每个分类都做成子选项，深色模式放最后（贴底）
                list.Add(("__settings__general", "\uE713", "通用", -1));
                list.Add(("__settings__game", "\uE7FC", "游戏", -1));
                list.Add(("__settings__download", "\uE896", "下载", -1));
                list.Add(("__settings__appearance", "\uE790", "外观", -1));
                list.Add(("__settings__plugins", "\uE71D", "插件", -1));
                list.Add(("__settings__maintain", "\uE90F", "维护", -1));
                list.Add(("__settings__about", "\uE946", "关于", -1));
                list.Add(("__theme__", "\uE708", "深色模式 · " + (_darkMode ? "开" : "关"), -1));
                break;

            case "account":
                // 第一位固定是「进账户页」，和别的子菜单一致；下面的行才是就地切换账户
                list.Add(("account", "\uE77B", _accountNames.Count == 0 ? "账户 · 未登录" : "账户", -1));

                const int maxShown = 10;
                var shown = Math.Min(_accountNames.Count, maxShown);
                for (var i = 0; i < shown; i++)
                {
                    // 当前账户靠整行黄色高亮区分，名字前面不再加点
                    list.Add(("__account__" + i, "\uE77B", _accountNames[i], i));
                }

                if (_accountNames.Count > shown)
                    list.Add(("account", "\uE77B", "还有 " + (_accountNames.Count - shown) + " 个账户…", -1));
                break;

            case "__close__":
            {
                // 11 月 6 日：Log Out 和系统那三项失灵（文字也藏起来），Link Start 照常
                var deadGame = IsEventDay && _gameRunning;

                // 电源列：游戏没跑时第一项就是 Link Start
                list.Add(("__game__",
                    _gameRunning ? "\uF3B1" : "\uE768",      // 运行中：SignOut（门 + 箭头）；没跑：PLAY
                    deadGame ? "" : _gameRunning ? "Log Out" : "Link Start", -1));
                list.Add(("__shutdown__", "\uE7E8", IsEventDay ? "" : "关闭NERvGear", -1));
                list.Add(("__restart__", "\uE72C", IsEventDay ? "" : "重启NERvGear", -1));
                list.Add(("__quit__", "\uE711", IsEventDay ? "" : "关闭 Comet World", -1));
                break;
            }
        }

        return list;
    }

    /// <summary>量一列里最长的文字宽度（Measure 量不出来就按字数粗估）</summary>
    private static double LongestLabelWidth(
        List<(string Tag, string Glyph, string Label, int InstanceIndex)> entries)
    {
        var need = 0.0;
        foreach (var e in entries)
        {
            var probe = new TextBlock { Text = e.Label, FontSize = 15 };
            probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var w = probe.DesiredSize.Width;
            if (w < 1) w = e.Label.Length * 15.0;
            need = Math.Max(need, w);
        }
        return Math.Ceiling(need);
    }

    private Button CreateBar(string tag, string glyph, string label, int instanceIndex, double width = BarWidth)
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 17,
            Foreground = new SolidColorBrush(BarText)
        };

        var text = new TextBlock
        {
            Text = label,
            FontSize = 15,
            Foreground = new SolidColorBrush(BarText),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(text, 1);
        icon.Margin = new Thickness(10, 0, 10, 0);
        layout.Children.Add(icon);
        layout.Children.Add(text);

        // 当前页 / 当前实例 / 当前账户那一行常亮橙色：一打开菜单就知道自己在哪
        var isCurrent = tag == _currentPage
                        || (tag.StartsWith("__inst__") && instanceIndex == _currentInstance)
                        || (tag.StartsWith("__account__") && instanceIndex == _currentAccount);
        if (isCurrent)
        {
            text.Foreground = new SolidColorBrush(BarHoverText);
            icon.Foreground = new SolidColorBrush(BarHoverText);
        }

        var bar = new Button
        {
            Content = layout,
            Width = width,
            Height = 40,
            Margin = new Thickness(0, 0, 0, 3),
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(isCurrent ? BarHover : BarBg)
        };

        bar.PointerEntered += (_, _) =>
        {
            bar.Background = new SolidColorBrush(BarHover);
            text.Foreground = new SolidColorBrush(BarHoverText);
            icon.Foreground = new SolidColorBrush(BarHoverText);
        };
        bar.PointerExited += (_, _) =>
        {
            bar.Background = new SolidColorBrush(isCurrent ? BarHover : BarBg);
            text.Foreground = new SolidColorBrush(isCurrent ? BarHoverText : BarText);
            icon.Foreground = new SolidColorBrush(isCurrent ? BarHoverText : BarText);
        };
        bar.Click += (_, _) => OnBarClick(tag, instanceIndex);

        return bar;
    }

    private void OnBarClick(string tag, int instanceIndex)
    {
        SaoSound.Play(SaoSound.Kind.Select);

        // 主页子菜单里的 Link Start：不跳页面，交给主窗口走启动流程
        if (tag == "__linkstart__")
        {
            LinkStart?.Invoke();
            return;
        }

        if (tag == "__theme__")
        {
            _darkMode = !_darkMode;          // 先本地翻转，菜单里的「开/关」立刻变
            ToggleTheme?.Invoke();
            ShowSubItems("settings");         // 重画一遍子菜单，状态文字才是新的
        }
        else if (tag.StartsWith("__inst__"))
        {
            _currentInstance = instanceIndex; // 立刻更新高亮
            SwitchInstance?.Invoke(instanceIndex);
            ShowSubItems("launch");           // 重画一遍，黄色高亮才是新实例
        }
        else if (tag.StartsWith("__account__"))
        {
            if (int.TryParse(tag["__account__".Length..], out var index))
            {
                _currentAccount = index;      // 立刻更新高亮
                SwitchAccount?.Invoke(index);
                ShowSubItems("account");      // 重画一遍，黄色高亮才是新账户
            }
        }
        else if (tag is "__game__" or "__shutdown__" or "__restart__" or "__quit__")
        {
            // 11 月 6 日：Log Out / 关机 / 重启 / 关闭启动器失灵 —— 音效和按下反馈照给，
            // 但不执行、不收长条、不关菜单；Link Start（游戏没跑时）不受影响
            if (IsEventDay && (tag != "__game__" || _gameRunning)) return;

            Deactivate();                     // 收起长条，交给主窗口执行
            PowerAction?.Invoke(tag.Trim('_'));
        }
        else
        {
            Navigate?.Invoke(tag);
        }
    }

    /// <summary>子菜单弹出音（展开后 400ms）</summary>
    private void PlaySubSound()
    {
        var queue = DispatcherQueue;
        if (queue == null) return;
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(400);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            SaoSound.Play(SaoSound.Kind.Sub);
        };
        timer.Start();
    }

    // ================= 打开 / 关闭 =================

    public void Show(string currentPage, string playerName, string accountType, string avatar,
                     int cpu, int mem, double pointerX, double pointerY,
                     bool microsoft = false, string uuid = "", string skinPath = "", string accessToken = "",
                     string playTime = "", string externalServer = "", bool comet = false)
    {
        _currentPage = currentPage;
        _open = true;
        _activeTag = null;
        _anchorX = pointerX;
        _anchorY = pointerY;

        _playerName = playerName?.Trim() ?? "";
        LeftInfo.SetPlayer(_playerName, accountType, microsoft, uuid, skinPath, accessToken, playTime, externalServer, comet);

        // 先 Stop 上一次的关闭动画
        _exitBoard?.Stop();
        _exitBoard = null;
        ExitShift.X = 0;

        // 圆是构造时建好的，这里只重置状态；每次打开重建 7 个控件树是卡顿主因之一
        for (var i = 0; i < _orbs.Count; i++)
        {
            var item = _orbs[i];
            item.Move.Y = -500;
            SetOrbHover(item, false);
        }

        UpdateArrowTarget();          // 三角默认对准「账户」圆
        HideSubItemsInstant();
        LeftInfo.Collapse();          // 每次打开都从「一条线」重新展开
        LeftInfo.UpdateStats(cpu, mem);

        // 先显示菜单并跑一次布局，取得 ActualWidth/Height
        Root.Visibility = Visibility.Visible;
        UpdateLayout();
        Place(pointerX, pointerY);

        // Visibility 刚变化时布局未完成，需要等一次布局
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_open) Place(_anchorX, _anchorY);
        });

        SaoSound.Play(SaoSound.Kind.Open);

        Fade(Scrim, 1, 400);

        // 左侧信息面板：白板先生长、灰板延迟 0.5s 跟上，200ms 后响 panel 音
        LeftInfo.Open();

        // 圆逐个从上方 500px 落下，越靠下越早落（延迟 0 / .05 / .1 / .15 / .2s）
        // 7 个圆共用一个 Storyboard：每圆一个 Storyboard 的创建 / 启动开销不小
        var count = _orbs.Count;
        var board = new Storyboard();
        for (var i = 0; i < count; i++)
        {
            var item = _orbs[i];
            item.Move.Y = -500;

            var anim = new DoubleAnimation
            {
                To = i * Step,
                Duration = TimeSpan.FromMilliseconds(400),
                BeginTime = TimeSpan.FromMilliseconds((count - 1 - i) * 50),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(anim, item.Move);
            Storyboard.SetTargetProperty(anim, "Y");
            board.Children.Add(anim);
        }
        board.Begin();

        UpdateStats(cpu, mem);

        // 原版延迟 650ms 自动点亮第一项
        var queue = DispatcherQueue;
        if (queue == null) return;
        var auto = queue.CreateTimer();
        auto.Interval = TimeSpan.FromMilliseconds(650);
        auto.Tick += (_, _) =>
        {
            auto.Stop();
            if (!_open || _activeTag != null) return;

            // 点亮当前所在页对应的圆
            var idx = _orbs.FindIndex(o => o.Def.Tag == _currentPage);
            Activate(idx >= 0 ? idx : 0);
        };
        auto.Start();
    }

    public void Hide()
    {
        if (!_open) return;
        _open = false;
        _activeTag = null;

        SaoSound.Play(SaoSound.Kind.Close);
        HideSubItems();

        // 整体左移 300px + 淡出（原版 moveLeft + fadeOut）
        var move = new DoubleAnimation
        {
            To = -300,
            Duration = TimeSpan.FromMilliseconds(400),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(move, ExitShift);
        Storyboard.SetTargetProperty(move, "X");

        var fade = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(500) };
        Storyboard.SetTarget(fade, Scrim);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(move);
        sb.Children.Add(fade);
        _exitBoard = sb;
        sb.Completed += (_, _) =>
        {
            Root.Visibility = Visibility.Collapsed;
            Scrim.Opacity = 0;

            // Storyboard 默认 HoldEnd，结束后需要复位 ExitShift.X
            sb.Stop();
            ExitShift.X = 0;
            _exitBoard = null;
        };
        sb.Begin();
    }

    public bool IsOpen => _open;

    public void SetInstances(IEnumerable<string> names, int currentIndex)
    {
        _instanceNames.Clear();
        _instanceNames.AddRange(names);
        _currentInstance = currentIndex;
    }

    /// <summary>菜单打开前列出所有账户，currentIndex 对应正在用的那个</summary>
    public void SetAccounts(IEnumerable<string> names, int currentIndex)
    {
        _accountNames.Clear();
        _accountNames.AddRange(names);
        _currentAccount = currentIndex;
    }

    public void UpdateStats(int cpu, int mem) => LeftInfo.UpdateStats(cpu, mem);

    /// <summary>游戏是否在运行：电源列第一项的文字和图标跟着换</summary>
    public void SetGameRunning(bool running)
    {
        if (_gameRunning == running) return;
        _gameRunning = running;
        if (_activeTag == "__close__") ShowSubItems("__close__");
    }

    private void HideSubItemsInstant()
    {
        SubList.Children.Clear();
        SubList.Opacity = 0;
        SubList.IsHitTestVisible = false;
        SubShift.Y = -100;
        LineBar.Opacity = 0;
        Arrow.Opacity = 0;
    }

    /// <summary>菜单弹在鼠标下滑的起点附近，然后整体夹在窗口内。</summary>
    private void Place(double x, double y)
    {
        // 窗口可用尺寸：优先 XamlRoot，退回实测值
        var w = Root.XamlRoot?.Size.Width ?? 0;
        var h = Root.XamlRoot?.Size.Height ?? 0;
        if (w <= 1) w = Root.ActualWidth;
        if (h <= 1) h = Root.ActualHeight;
        if (w <= 1) w = 1280;
        if (h <= 1) h = 720;

        // 菜单实际宽度：信息面板 240 + 间距 26 + 圆列 54，子菜单再向右探出 130
        var naturalHeight = Math.Max(OrbCanvas.Height, LeftInfo.ActualHeight);
        var menuHeight = Math.Max(naturalHeight, Position.ActualHeight);
        // 宽度同样先量：子菜单收起约 371，展开到最长约 482
        var menuWidth = Position.ActualWidth > 1 ? Position.ActualWidth : 482;
        const double margin = 24;

        // 窗口装不下就整体缩小，下限 0.4
        var scale = Math.Min((w - margin * 2) / menuWidth, (h - margin * 2) / menuHeight);
        scale = Math.Clamp(scale, 0.4, 1.0);
        MenuScale.ScaleX = scale;
        MenuScale.ScaleY = scale;

        var shownWidth = menuWidth * scale;
        var shownHeight = menuHeight * scale;

        // 圆列落在鼠标右侧 40px，信息面板向左铺开
        const double infoOffset = 266;      // 240 面板 + 26 间距
        var left = x + 40 - infoOffset;
        left = Math.Clamp(left, margin, Math.Max(margin, w - shownWidth - margin));

        // 纵向：让第一个圆大致落在鼠标高度上，再夹进窗口（上界 = 窗口高 - 菜单高，绝不让底部越界）
        var top = y - 40;
        top = Math.Clamp(top, margin, Math.Max(margin, h - shownHeight - margin));

        Canvas.SetLeft(Position, left);
        Canvas.SetTop(Position, top);
    }

    /// <summary>breath 动画：8 秒一圈的漂浮</summary>
    private void StartBreath()
    {
        var bx = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(8),
            RepeatBehavior = RepeatBehavior.Forever
        };
        bx.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0)), Value = 0 });
        bx.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2)), Value = 0 });
        bx.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4)), Value = -8 });
        bx.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6)), Value = -8 });
        bx.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(8)), Value = 0 });
        Storyboard.SetTarget(bx, Breath);
        Storyboard.SetTargetProperty(bx, "X");

        var by = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromSeconds(8),
            RepeatBehavior = RepeatBehavior.Forever
        };
        by.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0)), Value = 0 });
        by.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2)), Value = 8 });
        by.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(4)), Value = 0 });
        by.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(6)), Value = 8 });
        by.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromSeconds(8)), Value = 0 });
        Storyboard.SetTarget(by, Breath);
        Storyboard.SetTargetProperty(by, "Y");

        var sb = new Storyboard();
        sb.Children.Add(bx);
        sb.Children.Add(by);
        sb.Begin();
    }

    // ================= 交互 =================

    private void Scrim_PointerPressed(object sender, PointerRoutedEventArgs e)
        => RequestClose?.Invoke();

    private void Zone_PointerEntered(object sender, PointerRoutedEventArgs e)
        => PointerInsideChanged?.Invoke(true);

    private void Zone_PointerExited(object sender, PointerRoutedEventArgs e)
        => PointerInsideChanged?.Invoke(false);

    // ================= 动画小工具 =================

    private static void Fade(UIElement target, double to, int ms)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }
}
