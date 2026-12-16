using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace CometLauncher.Services;

/// <summary>盯着游戏进程的窗口，做两件启动器该做的事。</summary>
public sealed class GameWindowWatcher
{
    private const int PollMs = 400;
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);

    private readonly Func<IReadOnlyList<int>> _pids;
    private readonly Func<bool> _canFocus;      // 过场还在播的时候不要抢前台
    private readonly Action<string> _log;
    private readonly HashSet<IntPtr> _handled = new();
    private readonly TaskCompletionSource _firstWindow = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private CancellationTokenSource? _cts;

    /// <summary>游戏进程的第一个窗口出现时完成（用于过场动画和游戏的衔接）</summary>
    public Task FirstWindow => _firstWindow.Task;

    public GameWindowWatcher(Func<IReadOnlyList<int>> pids, Func<bool> canFocus, Action<string> log)
    {
        _pids = pids;
        _canFocus = canFocus;
        _log = log;
    }

    /// <summary>开始盯窗口</summary>
    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        _ = RunAsync(_cts.Token);
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { /* 忽略 */ }
        _cts = null;
        _handled.Clear();
    }

    /// <summary>过场刚结束：把此刻已经存在的游戏窗口立刻提到前台，不等下一轮轮询</summary>
    public void FocusNow() => Scan(focusNow: true);

    private async Task RunAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + Deadline;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < deadline)
        {
            try { Scan(focusNow: false); } catch { /* 单轮失败不影响下一轮 */ }

            try { await Task.Delay(PollMs, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Scan(bool focusNow)
    {
        IReadOnlyList<int> pids;
        try { pids = _pids(); } catch { return; }
        if (pids.Count == 0) return;

        foreach (var (hwnd, title) in Win32.ProcessWindows(pids))
        {
            var isNew = _handled.Add(hwnd);
            if (!isNew && !focusNow) continue;

            _firstWindow.TrySetResult();

            if (IsLoaderWindow(title))
            {
                Win32.MakeBorderlessFullScreen(hwnd);
                if (isNew) _log($"游戏加载窗已铺满屏幕：{title}");
            }

            if (!focusNow && !_canFocus()) continue;

            Win32.BringToFront(hwnd);
            if (isNew) _log($"已切到游戏窗口：{title}");
        }
    }

    /// <summary>加载器早期窗口：标题带 Loading，且不是 Minecraft 主窗口</summary>
    private static bool IsLoaderWindow(string title) =>
        title.Contains("Loading", StringComparison.OrdinalIgnoreCase)
        && !title.StartsWith("Minecraft*", StringComparison.OrdinalIgnoreCase);
}
