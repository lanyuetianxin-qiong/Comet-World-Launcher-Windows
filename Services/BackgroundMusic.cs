using Windows.Media.Core;
using Windows.Media.Playback;

namespace CometLauncher.Services;

/// <summary>动态背景配乐：用内置视频背景时循环播放 background.mp3，视频本身静音</summary>
public sealed class BackgroundMusic : IDisposable
{
    private MediaPlayer? _player;
    private string? _path;
    private double _volume = 0.5;
    private bool _muted;
    private bool _windowActive = true;
    private bool _loop = true;

    /// <summary>非循环模式下当前音乐播完（供列表循环切下一首）</summary>
    public event Action? TrackEnded;

    /// <summary>是否正在放背景音乐</summary>
    public bool IsPlaying => _player != null;

    /// <summary>当前循环的音频路径</summary>
    public string CurrentPath => _path ?? "";

    /// <summary>切换循环模式：true 单曲循环，false 播完触发 TrackEnded</summary>
    public void SetLooping(bool loop)
    {
        _loop = loop;
        if (_player == null) return;

        try { _player.IsLoopingEnabled = loop; } catch { }
    }

    public void SetVolume(double volume)
    {
        _volume = Math.Clamp(volume, 0, 1);
        ApplyAudio();
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        ApplyAudio();
    }

    /// <summary>窗口焦点变化：失焦时不发声，音乐继续走</summary>
    public void SetWindowActive(bool active)
    {
        if (_windowActive == active) return;
        _windowActive = active;
        ApplyAudio();
    }

    /// <summary>循环播放指定音频；同一文件重复调用只是继续播，不会重新加载</summary>
    public void Play(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            Stop();
            return;
        }

        if (_player != null && _path == path)
        {
            try { _player.Play(); } catch { }
            return;
        }

        Stop();

        try
        {
            var player = new MediaPlayer
            {
                IsLoopingEnabled = _loop,
                AutoPlay = false,
                IsMuted = _muted || !_windowActive || _volume <= 0,
                Volume = _volume
            };

            // 非循环模式：播完通知上层切到列表下一首
            player.MediaEnded += (_, _) => { if (!_loop) TrackEnded?.Invoke(); };

            // 不接系统媒体控制，省掉一个隐藏的 SMTC 窗口
            try { player.CommandManager.IsEnabled = false; } catch { }

            player.Source = MediaSource.CreateFromUri(new Uri(path));
            player.Play();

            _player = player;
            _path = path;
        }
        catch
        {
            Stop();
        }
    }

    /// <summary>停止并释放播放器</summary>
    public void Stop()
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
        _path = null;
    }

    private void ApplyAudio()
    {
        if (_player == null) return;

        try
        {
            _player.IsMuted = _muted || !_windowActive || _volume <= 0;
            _player.Volume = _volume;
        }
        catch
        {
            // 音量设置失败不影响播放
        }
    }

    public void Dispose() => Stop();
}
