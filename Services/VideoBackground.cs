using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace CometLauncher.Services;

/// <summary>动态背景宿主（可插拔）</summary>
public sealed class VideoBackground
{
    private readonly Grid _host;
    private bool _loop;
    private MediaPlayerElement? _element;
    private MediaPlayer? _player;

    /// <summary>视频播完（仅非循环模式触发：过场动画与首页列表循环都用它）</summary>
    public event Action? MediaEnded;

    /// <summary>当前音量（0~1），SetVideo 后会重新应用到播放器</summary>
    private double _volume = 0.3;

    /// <summary>是否静音（静音时不改变 _volume，取消静音后恢复原音量）</summary>
    private bool _muted;

    /// <summary>启动器窗口是否在前台：失焦时不出声，视频照常播</summary>
    private bool _windowActive = true;

    /// <summary>窗口最小化时画面停住（回来再继续），新换的视频也要按这个状态起播</summary>
    private bool _paused;

    /// <param name="host">视频挂到哪个 Grid 里</param>
    /// <param name="loop">是否循环播放。过场动画要播完就结束，传 false</param>
    public VideoBackground(Grid host, bool loop = true)
    {
        _host = host;
        _loop = loop;
    }

    /// <summary>切换循环模式：true 单个视频循环，false 播完触发 MediaEnded（供列表循环切下一个）</summary>
    public void SetLooping(bool loop)
    {
        _loop = loop;
        if (_player == null) return;

        try { _player.IsLoopingEnabled = loop; } catch { }
    }

    /// <summary>是否正在播放视频背景</summary>
    public bool IsPlaying => _player != null;

    /// <summary>设置音量（0~1）</summary>
    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0, 1);
        ApplyAudio();
    }

    /// <summary>设置静音；取消静音后恢复之前设置的音量</summary>
    public void SetMuted(bool muted)
    {
        _muted = muted;
        ApplyAudio();
    }

    /// <summary>窗口焦点变化：失焦时静音</summary>
    public void SetWindowActive(bool active)
    {
        if (_windowActive == active) return;
        _windowActive = active;
        ApplyAudio();
    }

    /// <summary>暂停 / 继续画面：最小化时停掉解码（省显存和解码器内存），还原回来接着放</summary>
    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;

        if (_player == null) return;
        try
        {
            if (paused) _player.Pause();
            else _player.Play();
        }
        catch
        {
            // 暂停失败不影响使用
        }
    }

    private void ApplyAudio()
    {
        if (_player == null) return;

        try
        {
            // 静音开关 / 音量为 0 / 窗口不在前台 —— 三种情况都不出声
            _player.IsMuted = _muted || !_windowActive || _volume <= 0;
            _player.Volume = _volume;   // MediaPlayer.Volume 是 0~1 的倍率
        }
        catch
        {
            // 部分环境下音量设置失败不影响播放
        }
    }

    /// <summary>设置视频背景，返回是否成功；文件不存在或解码失败时回退到底色背景</summary>
    public bool SetVideo(string? path)
    {
        Detach();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;

        try
        {
            // 未打包应用里元素不会自动创建播放器，必须手动创建后挂载
            _player = new MediaPlayer
            {
                IsLoopingEnabled = _loop,
                IsMuted = _muted || !_windowActive || _volume <= 0,
                Volume = _volume,
                AutoPlay = true
            };
            // 循环模式由系统自己接上下一轮，只有非循环模式才通知调用方
            _player.MediaEnded += (_, _) => { if (!_loop) MediaEnded?.Invoke(); };

            _element = new MediaPlayerElement
            {
                AreTransportControlsEnabled = false,
                Stretch = Stretch.UniformToFill,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false
            };
            _element.SetMediaPlayer(_player);
            _host.Children.Insert(0, _element);

            _player.MediaFailed += (_, _) => Detach();   // 解码失败直接退回底色
            _player.Source = MediaSource.CreateFromUri(new Uri(path));
            if (_paused) _player.Pause();                // 换视频时窗口正好最小化，就别起播
            else _player.Play();
            return true;
        }
        catch
        {
            Detach();
            return false;
        }
    }

    /// <summary>停止并移除视频背景</summary>
    public void Detach()
    {
        try
        {
            _player?.Pause();
            _player?.Dispose();
        }
        catch
        {
            // 忽略释放异常
        }
        _player = null;

        if (_element != null)
        {
            _host.Children.Remove(_element);
            _element = null;
        }
    }
}
