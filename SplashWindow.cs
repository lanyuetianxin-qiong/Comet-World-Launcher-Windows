using System;
using System.IO;
using System.Threading.Tasks;
using CometLauncher.Services;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace CometLauncher;

/// <summary>启动过场窗口：一个独立的全屏无边框窗口，播完即关。</summary>
public sealed class SplashWindow : Window
{
    private readonly string _videoPath;
    private readonly Action<string>? _log;
    private readonly Grid _host;
    private readonly TaskCompletionSource _videoDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private VideoBackground? _background;
    private bool _finished;

    /// <summary>视频播完（含解码失败）时完成。窗口**不会**自己关。</summary>
    public Task VideoDone => _videoDone.Task;

    /// <summary>窗口真正关闭时触发一次（过场结束 / 被跳过），UI 线程上回调</summary>
    public event Action? Finished;

    public SplashWindow(string videoPath, Action<string>? log)
    {
        _videoPath = videoPath;
        _log = log;
        Title = "Comet World 启动动画";

        _host = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
        Content = _host;

        Closed += (_, _) => Release();
    }

    /// <summary>显示窗口，然后开始播过场</summary>
    public void Start()
    {
        Activate();          // 先让窗口真正显示出来，再去调样式 / 尺寸
        ApplyFullScreen();

        _ = PlayAsync();
    }

    private void ApplyFullScreen()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        try
        {
            AppWindow.IsShownInSwitchers = false;     // 任务栏 / Alt+Tab 里不出现第二个窗口

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.SetBorderAndTitleBar(false, false);
                presenter.IsResizable = false;
                presenter.IsMaximizable = false;
                presenter.IsMinimizable = false;
            }
        }
        catch
        {
            // 少数环境改不了窗口样式，退化成普通窗口也能放
        }

        try
        {
            var rect = Win32.GetMonitorRect(hwnd);
            Win32.SetWindowRect(hwnd, rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top);
        }
        catch
        {
            // 尺寸设置失败不影响播放
        }

        try { Win32.SetTopMost(hwnd, true); } catch { /* 忽略 */ }
    }

    /// <summary>等窗口真正显示、完成第一次布局之后再挂视频。</summary>
    private async Task PlayAsync()
    {
        try
        {
            await Task.Delay(200);
            if (_finished) return;           // 等这一拍的时候已经被 Skip 掉了

            _background = new VideoBackground(_host, loop: false);
            _background.MediaEnded += OnVideoEnded;

            if (!_background.SetVideo(_videoPath))
            {
                _log?.Invoke("启动动画播放失败：无法打开 " + Path.GetFileName(_videoPath));
                _videoDone.TrySetResult();      // 播不了就别让人等
                return;
            }

            _background.SetVolume(1.0);      // 过场用自己的原声，不受背景音量 / 静音影响
            _log?.Invoke("正在播放启动动画：" + Path.GetFileName(_videoPath));
        }
        catch (Exception ex)
        {
            _log?.Invoke("启动动画失败：" + ex.Message);
            _videoDone.TrySetResult();
        }
    }

    /// <summary>视频放完：只通知，不关窗口（画面停在最后一帧，等游戏窗口就绪）</summary>
    private void OnVideoEnded()
    {
        if (_videoDone.TrySetResult())
            _log?.Invoke("启动动画已播完，等游戏窗口就绪后交棒。");
    }

    /// <summary>关闭过场窗口（游戏窗口已就绪 / 取消启动 / 启动失败时调用）</summary>
    public void Skip() => Finish();

    private void Finish()
    {
        if (_finished) return;
        _finished = true;
        _videoDone.TrySetResult();     // 窗口都关了，别让等视频的人一直挂着

        // MediaEnded 在后台线程，关窗口需回到 UI 线程
        if (DispatcherQueue.HasThreadAccess) CloseAndNotify();
        else DispatcherQueue.TryEnqueue(CloseAndNotify);
    }

    private void CloseAndNotify()
    {
        try { Close(); } catch { /* 已经关掉就算了 */ }
        Finished?.Invoke();
    }

    private void Release()
    {
        try { _background?.Detach(); } catch { /* 释放失败不影响后续 */ }
        _background = null;
    }
}
