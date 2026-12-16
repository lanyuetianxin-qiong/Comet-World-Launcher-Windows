using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>本机游戏时长统计。只统计「启动器拉起的游戏进程活着的时间」，不向微软 / Mojang 要任何数据。</summary>
public static class PlayTimeTracker
{
    private const string FileName = "playtime.json";

    private static Dictionary<string, double>? _totals;
    private static string? _sessionKey;
    private static DateTime _sessionStart;

    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CometWorld", FileName);

    /// <summary>账户 key：微软账户按 UUID，离线账户按名字</summary>
    public static string KeyOf(bool microsoft, string uuid, string name) =>
        microsoft && !string.IsNullOrWhiteSpace(uuid)
            ? "ms:" + uuid.Trim().ToLowerInvariant()
            : "offline:" + (name ?? "").Trim().ToLowerInvariant();

    /// <summary>游戏起来了：开始计时（重复调用只认第一次）</summary>
    public static void Begin(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || _sessionKey != null) return;
        _sessionKey = key;
        _sessionStart = DateTime.UtcNow;
    }

    /// <summary>游戏退出 / 被关闭：把这一段的秒数累加进存档</summary>
    public static void End()
    {
        if (_sessionKey == null) return;

        var key = _sessionKey;
        var seconds = (DateTime.UtcNow - _sessionStart).TotalSeconds;
        _sessionKey = null;

        // 几秒内退出的不计入
        if (seconds < 5) return;

        var totals = Totals;
        totals[key] = Math.Max(0, totals.GetValueOrDefault(key)) + Math.Round(seconds);
        Save(totals);
    }

    /// <summary>当前累计时长；如果这个账户正在游戏里，把本次会话也加进去</summary>
    public static TimeSpan Total(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return TimeSpan.Zero;

        var seconds = Totals.GetValueOrDefault(key);
        if (_sessionKey == key)
            seconds += Math.Max(0, (DateTime.UtcNow - _sessionStart).TotalSeconds);

        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>给界面用的短格式：不到 1 分钟 / N 分钟 / N 小时 M 分</summary>
    public static string Format(TimeSpan t)
    {
        if (t.TotalMinutes < 1) return "不到 1 分钟";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes} 分钟";

        var hours = (int)t.TotalHours;
        return t.Minutes == 0 ? $"{hours} 小时" : $"{hours} 小时 {t.Minutes} 分";
    }

    // ===== 存档读写 =====

    private static Dictionary<string, double> Totals
    {
        get
        {
            if (_totals != null) return _totals;

            try
            {
                if (File.Exists(StorePath))
                {
                    var json = File.ReadAllText(StorePath);
                    _totals = JsonSerializer.Deserialize<Dictionary<string, double>>(json);
                }
            }
            catch
            {
                // 文件坏了当没有：时长统计永远不该影响启动
            }

            return _totals ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static void Save(Dictionary<string, double> totals)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
            File.WriteAllText(StorePath, JsonSerializer.Serialize(totals,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写不进去就只保留内存里的值，不报错
        }
    }
}
