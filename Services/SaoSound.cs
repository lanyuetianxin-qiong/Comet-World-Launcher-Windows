using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace CometLauncher.Services;

/// <summary>菜单音效：播放 Assets/sfx 下的 wav（由 Tools/gen-sfx.ps1 程序合成，原创无版权）。</summary>
public static class SaoSound
{
    public enum Kind
    {
        Open,     // 呼出菜单
        Close,    // 收起菜单
        Select,   // 点击
        Sub,      // 二级菜单弹出
        Panel,    // 左侧信息面板展开
        Alert,    // SAO 对话框弹出
        Dismiss,  // SAO 对话框关闭
        Hover,    // 悬停（原版无声，保留枚举但静音）
        MenuOpen, // 侧滑菜单展开
        MenuClose // 侧滑菜单收起
    }

    private static readonly Dictionary<Kind, MediaPlayer> Players = new();
    private static double _volume = 1.0;    // 拉满：素材本身录得偏轻，0.55 出来只剩一点点
    private static bool _enabled = true;

    /// <summary>音效总开关（设置页可关）</summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) StopAll();
        }
    }

    /// <summary>0~1</summary>
    public static double Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0, 1);
    }

    public static void Play(Kind kind)
    {
        // 菜单悬停不发声（只有点击 / 呼出 / 收起 / 弹二级菜单有音效）
        if (!_enabled || kind == Kind.Hover) return;

        try
        {
            var player = EnsurePlayer(kind);
            if (player == null)
            {
                Report(kind, "素材缺失：" + (PathFor(kind) ?? "（文件不存在）"));
                return;
            }

            // 复用同一个 Source：播放器播完会自动回到开头（见 EnsurePlayer），这里只是保险。
            // 以前每次重建 Source，切页时每播一次就留一份原生解码器资源，切多了内存一直往上走。
            try
            {
                if (player.PlaybackSession.Position > TimeSpan.Zero)
                    player.PlaybackSession.Position = TimeSpan.Zero;
            }
            catch
            {
                // 有些解码器不允许 seek，忽略即可
            }

            player.Volume = _volume;
            player.Play();
        }
        catch (Exception ex)
        {
            // 音效永远不该影响主流程，但要能在 F3 日志里看出为什么没响
            Report(kind, ex.GetType().Name + " " + ex.Message);
        }
    }

    private static readonly HashSet<Kind> Reported = new();

    /// <summary>同一种音效只记一次失败原因，避免每次开合菜单都刷日志</summary>
    private static void Report(Kind kind, string reason)
    {
        if (!Reported.Add(kind)) return;
        LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 菜单音效 {kind} 没响：{reason}");
    }

    /// <summary>提前建好播放器：避免第一次播放时现场初始化、卡住调用线程</summary>
    public static void WarmUp(params Kind[] kinds)
    {
        foreach (var kind in kinds)
        {
            try { EnsurePlayer(kind); } catch { }
        }
    }

    /// <summary>取某个音效的播放器（没有就创建），素材不存在时返回 null</summary>
    private static MediaPlayer? EnsurePlayer(Kind kind)
    {
        if (Players.TryGetValue(kind, out var cached)) return cached;

        var path = PathFor(kind);
        if (path == null) return null;

        var player = new MediaPlayer
        {
            RealTimePlayback = true,             // 低延迟模式：默认缓冲按音乐播放在几十到上百毫秒，UI 音效必须按下即响
            AudioCategory = MediaPlayerAudioCategory.SoundEffects,
            IsLoopingEnabled = false,
            Volume = 0                           // 预热阶段静音，Play 时再设回音量
        };

        // 关掉系统媒体控制集成：不接这块的话每个播放器都会挂一个隐藏的 SMTC 窗口，拖慢启动
        try { player.CommandManager.IsEnabled = false; } catch { }

        // 播完自动回到开头：这样每次 Play 都能立刻出声，不用重建 Source（重建会一直累积原生资源）
        player.MediaEnded += (_, _) =>
        {
            try { player.PlaybackSession.Position = TimeSpan.Zero; } catch { }
        };

        // 解码 / 打开失败时记一次，不然播放器哑掉完全没痕迹
        player.MediaFailed += (_, args) =>
            Report(kind, $"解码失败：{args.Error} {args.ErrorMessage}（{path}）");

        player.Source = MediaSource.CreateFromUri(new Uri(path));

        Players[kind] = player;
        return player;
    }

    /// <summary>音效文件完整路径，素材不存在返回 null</summary>
    private static string? PathFor(Kind kind)
    {
        string? file = kind switch
        {
            Kind.Open => "open.mp3",        // SAO-UI：Popup.SAO.Launcher
            Kind.Select => "select.mp3",    // 用户提供的「点击菜单」
            Kind.Sub => "sub.mp3",          // SAO-UI：Popup.SAO.Menu
            Kind.Panel => "panel.mp3",      // SAO-UI：Popup.SAO.Panel
            Kind.Alert => "alert.mp3",      // SAO-UI：Popup.SAO.Alert
            Kind.Dismiss => "dismiss.mp3",  // SAO-UI：Dismiss.SAO.Message
            Kind.MenuOpen => "menu-open.mp3",    // 侧滑菜单展开（用户提供，与 SAO 菜单分开）
            Kind.MenuClose => "menu-close.mp3",  // 侧滑菜单收起（用户提供，与 SAO 菜单分开）
            Kind.Hover => null,
            _ => "close.mp3"                // SAO-UI：Dismiss.SAO.Launcher
        };

        if (file == null) return null;

        // 音效在 Assets.pak 里：首次用到时解到 %TEMP%，没素材就当静音，不影响使用
        var path = AssetPack.FilePath("sfx/" + file);
        return path != null && File.Exists(path) ? path : null;
    }

    private static void StopAll()
    {
        foreach (var player in Players.Values)
        {
            try { player.Pause(); } catch { }
        }
    }

    /// <summary>退出前必须调用：每个 MediaPlayer 都带一个隐藏的 SMTC 窗口。</summary>
    public static void Shutdown()
    {
        foreach (var player in Players.Values)
        {
            try { player.Pause(); } catch { }
            try { player.Dispose(); } catch { }
        }
        Players.Clear();
    }
}
