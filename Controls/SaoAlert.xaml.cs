using System;
using System.Threading.Tasks;
using CometLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace CometLauncher.Controls;

/// <summary>SAO 提示框</summary>
public sealed partial class SaoAlert : UserControl
{
    private const double BoxWidth = 375;
    private const double OpenWidth = 135;
    private const double CollapsedBody = 25;
    private const double MinBody = 101;
    private const double MaxBody = 280;
    private const int OpenMs = 500;
    private const int CloseMs = 500;

    private TaskCompletionSource<bool>? _tcs;
    private Storyboard? _openBoard;
    private bool _closing;

    public SaoAlert()
    {
        InitializeComponent();

        // 原版标题用 SAOUI.ttf，正文用方正筑紫A圆（中文手写圆体）
        TitleText.FontFamily = new FontFamily("ms-appx:///Assets/Fonts/SAOUI.ttf#SAO UI");
        MessageText.FontFamily = new FontFamily("ms-appx:///Assets/Fonts/ZhuZiAYuanJWD.ttf#方正FW筑紫A圆 简 D");

        // 内容层按自身尺寸裁剪
        TitleClip.SizeChanged += (_, e) =>
            TitleClip.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }

    /// <summary>是否正开着（同时只允许一个）</summary>
    public bool IsOpen => _tcs != null;

    /// <summary>只有一个「好」的提示框</summary>
    public async Task ShowMessageAsync(string title, string message) =>
        await ShowAsync(title, message, false, null);

    /// <summary>弹出提示框并等待用户选择。</summary>
    /// <param name="withCancel">是否显示红色 ✕（确认框 = true，纯提示 = false）</param>
    /// <param name="okLabel">蓝 ○ 左边的动作文字（如「删除」），留空则只显示圆圈</param>
    public async Task<bool> ShowAsync(string title, string message, bool withCancel, string? okLabel)
    {
        if (_tcs != null) return false;     // 已经有框开着，别叠两层

        var tcs = new TaskCompletionSource<bool>();
        _tcs = tcs;
        _closing = false;

        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Message" : title;
        MessageText.Text = message ?? string.Empty;

        // 内容默认从开头显示：上一次可能滚到了中段，不复位会接着上次的位置
        BodyScroll.ChangeView(null, 0, null, true);

        OkLabel.Text = okLabel ?? string.Empty;
        OkLabel.Visibility = string.IsNullOrWhiteSpace(okLabel) ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = withCancel ? Visibility.Visible : Visibility.Collapsed;

        // 复位到「展开前」的状态：135 宽、内容条 25 高、文字与按钮都透明
        _openBoard?.Stop();
        _openBoard = null;
        Root.Visibility = Visibility.Visible;
        Box.Width = OpenWidth;
        Box.Opacity = 1;
        Scrim.Opacity = 0;
        BodyPanel.Height = CollapsedBody;
        TitleText.Opacity = 0;
        MessageText.Opacity = 0;
        FooterPanel.Opacity = 0;

        var bodyHeight = MeasureBody();
        BodyScroll.VerticalScrollBarVisibility = bodyHeight >= MaxBody
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Hidden;

        PlayOpen(bodyHeight);
        SaoSound.Play(SaoSound.Kind.Alert);

        // 内容条撑开、布局跑完后补一次复位，保证首屏就是第一段
        DispatcherQueue?.TryEnqueue(() => BodyScroll.ChangeView(null, 0, null, true));

        return await tcs.Task;
    }

    // ================= 打开 =================

    private void PlayOpen(double bodyHeight)
    {
        var sb = new Storyboard();

        // 整框横向展开：135 → 375（原版 XOpen）
        sb.Children.Add(Anim(Box, "Width", OpenWidth, BoxWidth, OpenMs, 0,
            new CubicEase { EasingMode = EasingMode.EaseOut }));

        // 遮罩淡入
        sb.Children.Add(Anim(Scrim, "Opacity", 0, 1, 300, 0, null));

        // 标题淡入
        sb.Children.Add(Anim(TitleText, "Opacity", 0, 1, 300, 150, null));

        // 内容条纵向撑开：25 → 实测高度，延迟 0.4s（原版 YOpen）
        sb.Children.Add(Anim(BodyPanel, "Height", CollapsedBody, bodyHeight, 500, 400,
            new CubicEase { EasingMode = EasingMode.EaseOut }));

        // 正文延迟 0.7s 淡入（原版 0.6s 后 clip-path 展开）
        sb.Children.Add(Anim(MessageText, "Opacity", 0, 1, 350, 700, null));

        // 按钮条淡入
        sb.Children.Add(Anim(FooterPanel, "Opacity", 0, 1, 300, 300, null));

        _openBoard = sb;
        sb.Begin();
    }

    /// <summary>内容条需要多高：正文实测高度 + 上下 padding，夹在 101~280 之间</summary>
    private double MeasureBody()
    {
        // 375 - 左右 padding 26 = 349 是正文可用的换行宽度
        MessageText.Measure(new Size(BoxWidth - 26, double.PositiveInfinity));
        var height = MessageText.DesiredSize.Height;
        if (double.IsNaN(height) || height <= 0) height = 27;
        return Math.Clamp(height + 24, MinBody, MaxBody);
    }

    // ================= 关闭 =================

    private void Close(bool result)
    {
        if (_tcs == null || _closing) return;
        _closing = true;

        SaoSound.Play(SaoSound.Kind.Dismiss);

        // 展开动画未结束时先 Stop 掉它
        _openBoard?.Stop();
        _openBoard = null;

        var sb = new Storyboard();
        sb.Children.Add(Anim(Box, "Width", Box.Width, 0, CloseMs, 0,
            new CubicEase { EasingMode = EasingMode.EaseIn }));
        sb.Children.Add(Anim(Box, "Opacity", 1, 0, CloseMs, 0, null));
        sb.Children.Add(Anim(Scrim, "Opacity", Scrim.Opacity, 0, CloseMs, 0, null));

        sb.Completed += (_, _) =>
        {
            sb.Stop();                       // 收回动画对 Width / Opacity 的控制，复位才有效
            Root.Visibility = Visibility.Collapsed;
            Box.Width = BoxWidth;
            Box.Opacity = 1;
            Scrim.Opacity = 0;
            BodyPanel.Height = CollapsedBody;
            _closing = false;

            var pending = _tcs;
            _tcs = null;
            pending?.TrySetResult(result);
        };
        sb.Begin();
    }

    // ================= 交互 =================

    private void Ok_PointerPressed(object sender, PointerRoutedEventArgs e) => Close(true);

    private void Cancel_PointerPressed(object sender, PointerRoutedEventArgs e) => Close(false);

    private void Scrim_PointerPressed(object sender, PointerRoutedEventArgs e)
        => Close(CancelButton.Visibility != Visibility.Visible);   // 纯提示框点空白 = 好

    private void Button_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, OkButton)) ScaleTo(OkScale, 1.12);
        else if (ReferenceEquals(sender, CancelButton)) ScaleTo(CancelScale, 1.12);
    }

    private void Button_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(sender, OkButton)) ScaleTo(OkScale, 1);
        else if (ReferenceEquals(sender, CancelButton)) ScaleTo(CancelScale, 1);
    }

    private void EnterAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!IsOpen) return;
        args.Handled = true;
        // 确认框里回车算「取消」
        Close(CancelButton.Visibility != Visibility.Visible);
    }

    private void CancelAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!IsOpen) return;
        args.Handled = true;
        Close(CancelButton.Visibility != Visibility.Visible);
    }

    // ================= 动画小工具 =================

    private static DoubleAnimation Anim(DependencyObject target, string property, double from, double to,
                                        int ms, int delay, EasingFunctionBase? easing)
    {
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(ms),
            EasingFunction = easing,
            // Width / Height 属于 dependent animation，需要开启 EnableDependentAnimation
            EnableDependentAnimation = property is "Width" or "Height"
        };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, property);

        // 用 KeyTime 做单条动画延迟
        if (delay > 0) anim.BeginTime = TimeSpan.FromMilliseconds(delay);
        return anim;
    }

    private static void ScaleTo(ScaleTransform scale, double to)
    {
        var anim = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(120),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(anim, scale);
        Storyboard.SetTargetProperty(anim, "ScaleX");

        var sbY = new Storyboard();
        sbY.Children.Add(anim);

        var animY = new DoubleAnimation
        {
            To = to,
            Duration = TimeSpan.FromMilliseconds(120),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animY, scale);
        Storyboard.SetTargetProperty(animY, "ScaleY");
        sbY.Children.Add(animY);

        sbY.Begin();
    }
}
