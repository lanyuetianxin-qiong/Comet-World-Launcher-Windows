using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CometLauncher.Controls;

/// <summary>
/// 平滑滚轮版 ScrollView：重写滚轮处理且**不调用基类**，默认的瞬间滚动完全不发生，
/// 完全由这里用定时器 + ease-out 驱动。因此不会和默认滚动赛跑，也不会拉扯。
/// 用法：&lt;controls:SmoothScrollView&gt; ... &lt;/controls:SmoothScrollView&gt;
/// </summary>
public sealed class SmoothScrollView : ScrollView
{
    /// <summary>每格滚轮（120）对应的像素</summary>
    private const double PixelsPerNotch = 100;

    /// <summary>一次缓动的时长（毫秒）</summary>
    private const double DurationMs = 260;

    private double _from;
    private double _current;
    private double _target;
    private long _startTicks;
    private bool _animating;
    private DispatcherQueueTimer? _timer;

    public SmoothScrollView()
    {
        // 子类默认按自身类型找模板会找不到，显式沿用 ScrollView 的默认模板
        DefaultStyleKey = typeof(ScrollView);
        IsTabStop = false;
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        // 不调 base.OnPointerWheelChanged：屏蔽默认的瞬间滚动，改由下面缓动驱动
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0) return;

        var step = Math.Clamp(delta / 120.0, -3, 3) * PixelsPerNotch;
        if (ViewportHeight > 0)
            step = Math.Clamp(step, -ViewportHeight / 3, ViewportHeight / 3);

        if (!_animating)
        {
            _current = VerticalOffset;
            _from = _current;
            _target = _current;
        }

        _target = Math.Clamp(_target - step, 0, ScrollableHeight);
        _from = _current;
        _startTicks = Environment.TickCount64;
        _animating = true;

        _timer ??= DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(15);
        _timer.Tick -= OnTick;
        _timer.Tick += OnTick;
        if (!_timer.IsRunning) _timer.Start();

        e.Handled = true;
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        var t = Math.Clamp((Environment.TickCount64 - _startTicks) / DurationMs, 0, 1);
        var eased = 1 - Math.Pow(1 - t, 3);   // easeOutCubic：起步快、收尾自然减速

        _current = _from + (_target - _from) * eased;
        ScrollTo(HorizontalOffset, _current, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));

        if (t >= 1)
        {
            _current = _target;
            ScrollTo(HorizontalOffset, _current, new ScrollingScrollOptions(ScrollingAnimationMode.Disabled));
            _animating = false;
            sender.Stop();
        }
    }
}
