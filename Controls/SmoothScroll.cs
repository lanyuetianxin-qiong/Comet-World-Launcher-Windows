using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace CometLauncher.Controls;

/// <summary>
/// 平滑鼠标滚轮。默认对整棵可视化树自动生效（调用 <see cref="AttachAll"/>）。
///
/// 关键点：ScrollViewer 会先执行它自己的滚轮瞬间滚动，外部拦不住也抢不过。
/// 所以这里不跟它「赛跑」——滚轮时先尝试 e.Handled，然后在下一个 UI 循环里
/// 再检查位置到底有没有被默认滚掉，据此统一决定「重放默认位移」还是「自己算一格」，
/// 两种结果都走同一段 ease-out 动画，表现就稳定了。
/// 同时关掉 ScrollViewer 的惯性（它的惯性动画会覆盖我们每帧设置的位置）。
/// </summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled", typeof(bool), typeof(SmoothScroll),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    /// <summary>一次缓动的时长。调大更「飘」，调小更跟手</summary>
    private const double DurationMs = 260;

    /// <summary>自算一格时的像素（默认滚动不可用时才用）</summary>
    private const double PixelsPerNotch = 100;

    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(15);

    private sealed class State
    {
        public ScrollViewer Owner = null!;
        public double LastStable;   // 上次静止 / 动画目标位置
        public double From;         // 本次缓动起点
        public double Current;      // 本次缓动当前位置
        public double Target;       // 本次缓动目标
        public long StartTicks;
        public bool Scrolling;
        public bool Hooked;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, State> States = new();
    private static readonly List<State> Active = new();
    private static DispatcherQueueTimer? _timer;
    private static DispatcherQueue? _timerQueue;

    /// <summary>递归接管一棵可视化树里所有 ScrollViewer。幂等，可反复调用。返回本次新接管的个数。</summary>
    public static int AttachAll(DependencyObject root)
    {
        var added = 0;
        AttachAllCore(root, ref added);
        return added;
    }

    private static void AttachAllCore(DependencyObject root, ref int added)
    {
        // SAO 提示框里的正文滚动保留原生 ScrollViewer：平滑滚动接管后滚轮会先回拉再缓动，长文本看起来会抽搐
        if (root is SaoAlert) return;

        if (root is ScrollViewer sv && Attach(sv)) added++;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
            AttachAllCore(VisualTreeHelper.GetChild(root, i), ref added);
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ScrollViewer sv && (bool)e.NewValue) Attach(sv);
    }

    private static bool Attach(ScrollViewer sv)
    {
        var state = States.GetOrCreateValue(sv);
        if (state.Hooked) return false;
        state.Hooked = true;
        state.Owner = sv;
        state.LastStable = sv.VerticalOffset;

        // 关掉惯性：它的内部惯性动画会覆盖我们逐帧 ChangeView 设置的位置，是「时有时无」的元凶之一
        sv.IsScrollInertiaEnabled = false;

        // handledEventsToo：ScrollViewer 会先处理滚轮，我们仍要拿到事件
        sv.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(OnWheel),
            handledEventsToo: true);
        sv.ViewChanged += OnViewChanged;
        return true;
    }

    private static void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;
        if (sv.ScrollableHeight <= 0) return;

        // 嵌套列表：落在更内层的可滚动 ScrollViewer 上就交给内层
        if (e.OriginalSource is DependencyObject src && FindInnerScrollable(src, sv) != null) return;

        var delta = e.GetCurrentPoint(sv).Properties.MouseWheelDelta;
        if (delta == 0) return;

        var state = States.GetOrCreateValue(sv);
        var before = sv.VerticalOffset;

        // 先尽量拦住默认滚动；到底拦没拦住，下一个 UI 循环里看位置就知道
        e.Handled = true;

        sv.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () =>
        {
            // 动画进行中：直接按滚轮量在目标上累加（不再管默认，保证连贯）
            if (state.Scrolling)
            {
                Accumulate(sv, state, -StepOf(sv, delta), state.Current);
                return;
            }

            var after = sv.VerticalOffset;
            var moved = after - before;
            var offsetDelta = Math.Abs(moved) >= 0.5 ? moved : -StepOf(sv, delta);

            // 统一从滚轮前的位置起步；默认若偷偷跳过，这一步会把它拉回来（同一帧内完成）
            Accumulate(sv, state, offsetDelta, before);
        });
    }

    /// <summary>一格滚轮对应的位移像素</summary>
    private static double StepOf(ScrollViewer sv, int delta)
    {
        var step = Math.Clamp(delta / 120.0, -3, 3) * PixelsPerNotch;
        if (sv.ViewportHeight > 0)
            step = Math.Clamp(step, -sv.ViewportHeight / 3, sv.ViewportHeight / 3);
        return step;
    }

    private static void Accumulate(ScrollViewer sv, State state, double offsetDelta, double startFrom)
    {
        if (Math.Abs(offsetDelta) < 0.5) return;

        if (!state.Scrolling)
        {
            state.Current = startFrom;
            state.Target = startFrom;
        }

        state.Target = Math.Clamp(state.Target + offsetDelta, 0, sv.ScrollableHeight);
        state.From = state.Current;
        state.StartTicks = Environment.TickCount64;
        state.LastStable = state.Target;
        state.Scrolling = true;

        // 从起点开始（把默认可能造成的瞬跳拉回，同一帧内完成、渲染前就位）
        sv.ChangeView(null, state.From, null, disableAnimation: true);

        if (!Active.Contains(state)) Active.Add(state);
        EnsureTimer(sv.DispatcherQueue);
    }

    private static void OnTick(DispatcherQueueTimer sender, object args)
    {
        for (var i = Active.Count - 1; i >= 0; i--)
        {
            var state = Active[i];
            var sv = state.Owner;

            var t = Math.Clamp((Environment.TickCount64 - state.StartTicks) / DurationMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);   // easeOutCubic：收尾自然减速

            state.Current = state.From + (state.Target - state.From) * eased;
            sv.ChangeView(null, state.Current, null, disableAnimation: true);

            if (t >= 1)
            {
                state.Current = state.Target;
                sv.ChangeView(null, state.Current, null, disableAnimation: true);
                state.Scrolling = false;
                state.LastStable = state.Current;
                Active.RemoveAt(i);
            }
        }

        if (Active.Count == 0) sender.Stop();
    }

    private static void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;

        var state = States.GetOrCreateValue(sv);

        if (state.Scrolling) return;
        if (e.IsIntermediate) return;

        // 键盘翻页 / 代码定位 / 拖动滚动条结束：同步起点
        state.LastStable = sv.VerticalOffset;
    }

    private static void EnsureTimer(DispatcherQueue queue)
    {
        if (_timer != null && _timerQueue == queue)
        {
            if (!_timer.IsRunning) _timer.Start();
            return;
        }

        _timerQueue = queue;
        _timer = queue.CreateTimer();
        _timer.Interval = Frame;
        _timer.IsRepeating = true;
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>从事件源往父级走，看中间有没有另一个「可滚动」的 ScrollViewer（即内层列表）</summary>
    private static ScrollViewer? FindInnerScrollable(DependencyObject source, ScrollViewer outer)
    {
        var node = source;
        while (node != null && !ReferenceEquals(node, outer))
        {
            if (node is ScrollViewer inner && !ReferenceEquals(inner, outer) && inner.ScrollableHeight > 0)
                return inner;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }
}
