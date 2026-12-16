using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using CometLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace CometLauncher.Controls;

/// <summary>SAO 左侧信息面板</summary>
public sealed partial class SaoLeftInfo : UserControl
{
    private double _panelHeight = 420;      // 实际高度由 SaoMenu 按圆列高度同步（三角要够得着最下面那个圆）

    private readonly List<Storyboard> _boards = new();
    private bool _open;
    private bool _soundPending;
    private CancellationTokenSource? _skinCts;
    private string _accountType = "";      // 账户类型行原文（没绑皮肤时在后面补一句）

    public SaoLeftInfo()
    {
        InitializeComponent();

        // Border 不裁剪子元素，高度动画期间需要自己裁剪
        ClipOnResize(TopClip);

        Collapse();
    }

    // ================= 数据 =================

    public void SetPlayer(string name, string accountType, bool microsoft = false, string uuid = "",
                          string skinPath = "", string accessToken = "", string playTime = "",
                          string externalServer = "", bool comet = false)
    {
        // 没有账户就留空，不拿「Player」顶替
        var display = name?.Trim() ?? "";
        _accountType = accountType ?? string.Empty;
        NameText.Text = display;
        AccountText.Text = _accountType;
        SetPlayTime(playTime);

        _ = LoadSkinAsync(display, microsoft, uuid, skinPath, accessToken, externalServer, comet);
    }

    /// <summary>本机累计游戏时长，例如「累计 12 小时 34 分」；传空就整行隐藏</summary>
    public void SetPlayTime(string text)
    {
        PlayTimeText.Text = text ?? string.Empty;
        PlayTimeText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>取当前账户的皮肤纹理：先显示首字母，纹理到了再拼正面小人</summary>
    private async Task LoadSkinAsync(string name, bool microsoft, string uuid, string skinPath, string accessToken,
                                     string externalServer, bool comet)
    {
        _skinCts?.Cancel();
        var cts = new CancellationTokenSource();
        _skinCts = cts;

        // 没登录 / 名字还没同步时 name 是空串，这里直接取 [0] 会越界（历史崩溃日志里的 IndexOutOfRangeException）
        SkinView.SetLetter(name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?");
        SkinView.SetSkin(null);
        AccountText.Text = _accountType;

        try
        {
            SkinTexture? texture;

            if (comet)
            {
                // 彗星账户：皮肤在彗星皮肤站，按游戏名（mc_name）查 /skinapi/{名字}.json
                var (cometSkin, _, _) = await CometSkinService.GetTextureAsync(name, cts.Token);
                texture = cometSkin;

                if (texture == null)
                {
                    // code 4（没绑皮肤）或网络失败：静默回退默认 Steve，不弹窗，只在类型行补一句
                    texture = await SkinService.GetTextureAsync(false, "", skinPath, cts.Token, accessToken);
                    if (cts.IsCancellationRequested) return;
                    AccountText.Text = (_accountType.Length > 0 ? _accountType : "彗星账户") + " · 未绑定皮肤";
                }
            }
            else if (externalServer.Length > 0)
            {
                // 外置账户的皮肤在皮肤站，走 Yggdrasil 的 textures 接口
                texture = (await SkinService.GetExternalTextureAsync(externalServer, uuid, cts.Token)).Texture;
            }
            else
            {
                texture = await SkinService.GetTextureAsync(microsoft, uuid, skinPath, cts.Token, accessToken);
            }

            if (cts.IsCancellationRequested) return;
            SkinView.SetSkin(texture);
        }
        catch (OperationCanceledException)
        {
            // 换了账户，放弃这一次
        }
        catch
        {
            // 皮肤取不到不影响菜单（SkinPreview 会一直显示首字母）
        }
    }

    /// <summary>原版面板里那条斜切占用条，0~100</summary>
    public void UpdateStats(int cpu, int mem)
    {
        MemText.Text = mem + "%";
        CpuText.Text = cpu + "%";
        AnimateScale(MemScale, Math.Clamp(mem / 100.0, 0, 1), 520);
        AnimateScale(CpuScale, Math.Clamp(cpu / 100.0, 0, 1), 520);
    }

    /// <summary>面板高度跟右侧圆列对齐，最下面那个圆的三角才指得准</summary>
    public void SetPanelHeight(double height)
    {
        if (height <= 0 || Math.Abs(_panelHeight - height) < 0.5) return;
        _panelHeight = height;
        Root.Height = height;
        if (!_open) TopPanel.Height = 0;      // 展开中/已展开交给 Open() 的动画
    }

    /// <summary>让右侧那个小三角指向某个圆（传圆心相对面板顶部的 Y）。</summary>
    public void PointAt(double centerY)
    {
        const double arrowHalf = 7;                                   // 三角高 14
        var y = Math.Clamp(centerY - arrowHalf, 8, _panelHeight - 8 - arrowHalf * 2);

        var anim = new DoubleAnimation
        {
            To = y,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, ArrowShift);
        Storyboard.SetTargetProperty(anim, "Y");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }

    // ================= 展开 / 收起 =================

    /// <summary>收起：高度归零、内容透明</summary>
    public void Collapse()
    {
        _open = false;
        _soundPending = false;

        // Stop 掉 Storyboard 后再改 Height
        foreach (var sb in _boards) sb.Stop();
        _boards.Clear();

        TopPanel.Height = 0;
        TopClip.Opacity = 0;
        Arrow.Opacity = 0;
    }

    /// <summary>展开动画（菜单打开时调用）</summary>
    public void Open()
    {
        if (_open) return;
        _open = true;

        CollapseBoards();
        PlayHeight(TopPanel, _panelHeight, 500, 0);
        PlayFade(TopClip, 1, 300, 250);
        PlayFade(Arrow, 1, 300, 250);

        SkinView.ResetView();      // 每次展开都从正面开始
        PlayPanelSound();
    }

    private void CollapseBoards()
    {
        foreach (var sb in _boards) sb.Stop();
        _boards.Clear();
        TopPanel.Height = 0;
        TopClip.Opacity = 0;
        Arrow.Opacity = 0;
    }

    /// <summary>面板展开 200ms 后播放 Popup.SAO.Panel</summary>
    private void PlayPanelSound()
    {
        var queue = DispatcherQueue;
        if (queue == null) return;

        _soundPending = true;
        var timer = queue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_soundPending || !_open) return;   // 200ms 内菜单又被关掉就别响了
            SaoSound.Play(SaoSound.Kind.Panel);
        };
        timer.Start();
    }

    // ================= 动画小工具 =================

    private void PlayHeight(FrameworkElement target, double to, int ms, int delay)
    {
        var anim = new DoubleAnimation
        {
            From = target.Height,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            // Height 影响布局，动画需要 EnableDependentAnimation
            EnableDependentAnimation = true
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Height");

        var sb = new Storyboard { BeginTime = TimeSpan.FromMilliseconds(delay) };
        sb.Children.Add(anim);
        _boards.Add(sb);
        sb.Begin();
    }

    private void PlayFade(UIElement target, double to, int ms, int delay)
    {
        var anim = new DoubleAnimation
        {
            From = target.Opacity,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, "Opacity");

        var sb = new Storyboard { BeginTime = TimeSpan.FromMilliseconds(delay) };
        sb.Children.Add(anim);
        _boards.Add(sb);
        sb.Begin();
    }

    private static void AnimateScale(ScaleTransform scale, double to, int ms)
    {
        var anim = new DoubleAnimation
        {
            From = scale.ScaleX,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, scale);
        Storyboard.SetTargetProperty(anim, "ScaleX");

        var sb = new Storyboard();
        sb.Children.Add(anim);
        sb.Begin();
    }

    private static void ClipOnResize(FrameworkElement host) =>
        host.SizeChanged += (_, e) =>
            host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
}
