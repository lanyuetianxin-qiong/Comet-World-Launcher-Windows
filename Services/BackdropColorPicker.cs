using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace CometLauncher.Services;

/// <summary>背景取色：定时采样窗口像素，算出画面主色调</summary>
public sealed class BackdropColorPicker
{
    private const int SampleW = 48;
    private const int SampleH = 27;
    private const uint PwRenderFullContent = 0x00000002;
    private const int SrcCopy = 0x00CC0020;
    private const uint DibRgbColors = 0;

    // 采样区域：从 (20%,45%) 起取 62% 宽 × 40% 高
    private const double ZoneX = 0.20;
    private const double ZoneY = 0.45;
    private const double ZoneW = 0.62;
    private const double ZoneH = 0.40;

    private readonly IntPtr _hwnd;
    private readonly DispatcherQueueTimer _timer;
    private readonly Action<Windows.UI.Color> _onColor;
    private readonly Action<string>? _log;
    private Windows.UI.Color _last;
    private bool _hasLast;
    private int _diagCount;

    public BackdropColorPicker(IntPtr hwnd, Action<Windows.UI.Color> onColor, Action<string>? log = null)
    {
        _hwnd = hwnd;
        _onColor = onColor;
        _log = log;

        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(700);
        _timer.Tick += (_, _) => Sample();
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    private void Sample()
    {
        try
        {
            // 最小化 / 不可见时抓屏纯属浪费（还可能抓到别的窗口），直接跳过这一轮
            if (IsIconic(_hwnd) || !IsWindowVisible(_hwnd)) return;

            var raw = GrabDominantColor();
            if (raw == null) return;                     // 全黑，保持当前颜色

            // 与上一帧插值 0.5
            var color = _hasLast ? Blend(_last, raw.Value, 0.5) : raw.Value;
            if (_hasLast && IsClose(color, _last)) return;

            _last = color;
            _hasLast = true;
            Diag($"取色：主色 #{color.R:X2}{color.G:X2}{color.B:X2}");
            _onColor(color);
        }
        catch (Exception ex)
        {
            Diag("取色异常：" + ex.Message);
        }
    }

    private void Diag(string message)
    {
        if (_diagCount >= 8) return;      // 只在开局记几条，避免刷爆日志
        _diagCount++;
        _log?.Invoke(message);
    }

    private Windows.UI.Color? GrabDominantColor() => GrabFromScreen() ?? GrabFromWindow();

    /// <summary>抓屏幕：把窗口那块区域缩放采样</summary>
    private Windows.UI.Color? GrabFromScreen()
    {
        if (!GetWindowRect(_hwnd, out var rect)) return null;

        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w < 64 || h < 64) return null;

        int sx = rect.Left + (int)(w * ZoneX);
        int sy = rect.Top + (int)(h * ZoneY);
        int sw = Math.Max(64, (int)(w * ZoneW));
        int sh = Math.Max(48, (int)(h * ZoneH));

        var screenDc = GetDC(IntPtr.Zero);          // NULL = 整个屏幕的 DC
        if (screenDc == IntPtr.Zero) return null;

        var memDc = CreateCompatibleDC(screenDc);
        var smallBmp = CreateCompatibleBitmap(screenDc, SampleW, SampleH);

        try
        {
            SelectObject(memDc, smallBmp);
            if (!StretchBlt(memDc, 0, 0, SampleW, SampleH, screenDc, sx, sy, sw, sh, SrcCopy))
                return null;

            return ReadBmp(memDc, smallBmp);
        }
        finally
        {
            DeleteObject(smallBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    /// <summary>回退：让窗口把合成后的画面重绘到内存 DC</summary>
    private Windows.UI.Color? GrabFromWindow()
    {
        GetClientRect(_hwnd, out var rect);
        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w < 64 || h < 64) return null;

        int sx = (int)(w * ZoneX);
        int sy = (int)(h * ZoneY);
        int sw = Math.Max(64, (int)(w * ZoneW));
        int sh = Math.Max(48, (int)(h * ZoneH));

        var winDc = GetDC(_hwnd);
        if (winDc == IntPtr.Zero) return null;

        var memDc = CreateCompatibleDC(winDc);
        var fullBmp = CreateCompatibleBitmap(winDc, w, h);
        var smallBmp = CreateCompatibleBitmap(winDc, SampleW, SampleH);

        try
        {
            SelectObject(memDc, fullBmp);
            if (!PrintWindow(_hwnd, memDc, PwRenderFullContent)) return null;

            var smallDc = CreateCompatibleDC(winDc);
            try
            {
                SelectObject(smallDc, smallBmp);
                if (!StretchBlt(smallDc, 0, 0, SampleW, SampleH, memDc, sx, sy, sw, sh, SrcCopy))
                    return null;
                return ReadBmp(smallDc, smallBmp);
            }
            finally
            {
                DeleteDC(smallDc);
            }
        }
        finally
        {
            DeleteObject(fullBmp);
            DeleteObject(smallBmp);
            DeleteDC(memDc);
            ReleaseDC(_hwnd, winDc);
        }
    }

    private static Windows.UI.Color? ReadBmp(IntPtr dc, IntPtr bmp)
    {
        var header = new BitmapInfoHeader
        {
            Size = Marshal.SizeOf<BitmapInfoHeader>(),
            Width = SampleW,
            Height = -SampleH,          // 负值 = 自上而下存放，省一次翻转
            Planes = 1,
            BitCount = 32,
            Compression = 0
        };

        var bits = new byte[SampleW * SampleH * 4];
        var lines = GetDIBits(dc, bmp, 0, (uint)SampleH, bits, ref header, DibRgbColors);
        if (lines <= 0) return null;

        return Dominant(bits);
    }

    private static Windows.UI.Color? Dominant(byte[] bits)
    {
        // 只统计够鲜艳的像素，跳过 UI 灰白与半透明遮罩
        var picked = Pick(bits, minSat: 30, skipBright: true)
                     ?? Pick(bits, minSat: 12, skipBright: false)
                     ?? Pick(bits, minSat: 0, skipBright: false);   // 画面整体就是灰的，认了

        if (picked == null) return null;
        return Enhance(picked.Value.R, picked.Value.G, picked.Value.B);
    }

    /// <summary>5bit 量化直方图，挑「像素数 × 饱和度」最高的一档，返回该档的平均色</summary>
    private static (byte R, byte G, byte B)? Pick(byte[] bits, int minSat, bool skipBright)
    {
        var buckets = new Dictionary<int, (int Count, long R, long G, long B)>();

        for (var i = 0; i < bits.Length; i += 4)
        {
            byte b = bits[i], g = bits[i + 1], r = bits[i + 2];
            int sum = r + g + b;

            if (sum < 60) continue;                     // 近黑（暗场、黑边）
            if (skipBright && sum > 690) continue;      // 近白（UI 白字、亮卡片）

            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            if (max - min < minSat) continue;           // 灰，多半是 UI 不是背景

            var key = ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
            if (!buckets.TryGetValue(key, out var cur)) cur = (0, 0, 0, 0);
            buckets[key] = (cur.Count + 1, cur.R + r, cur.G + g, cur.B + b);
        }

        if (buckets.Count == 0) return null;

        var bestScore = -1.0;
        var best = (0L, 0L, 0L);

        foreach (var (_, v) in buckets)
        {
            var r = (byte)(v.R / v.Count);
            var g = (byte)(v.G / v.Count);
            var b = (byte)(v.B / v.Count);

            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var sat = (max - min) / 255.0;

            var score = v.Count * (1 + sat * 3);        // 强烈偏向鲜艳的颜色
            if (score > bestScore)
            {
                bestScore = score;
                best = (v.R / v.Count, v.G / v.Count, v.B / v.Count);
            }
        }

        return ((byte)best.Item1, (byte)best.Item2, (byte)best.Item3);
    }

    /// <summary>温和修正亮度与饱和度</summary>
    private static Windows.UI.Color Enhance(byte r, byte g, byte b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        if (max == 0) return Windows.UI.Color.FromArgb(255, 95, 140, 255);   // 兜底蓝

        if (max < 100)                       // 太暗，提到能看清（但不拉到满，保留画面氛围）
        {
            var k = 130.0 / max;
            r = Clamp(r * k); g = Clamp(g * k); b = Clamp(b * k);
            max = Math.Max(r, Math.Max(g, b));
        }

        var min = Math.Min(r, Math.Min(g, b));
        if (max - min < 30)                  // 太灰，轻轻拉开一点
        {
            var avg = (r + g + b) / 3.0;
            r = Clamp(avg + (r - avg) * 1.25);
            g = Clamp(avg + (g - avg) * 1.25);
            b = Clamp(avg + (b - avg) * 1.25);
        }

        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private static Windows.UI.Color Blend(Windows.UI.Color from, Windows.UI.Color to, double t)
    {
        byte Mix(byte a, byte b) => (byte)(a + (b - a) * t);
        return Windows.UI.Color.FromArgb(255, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static byte Clamp(double v) => (byte)Math.Clamp(v, 0, 255);

    private static bool IsClose(Windows.UI.Color a, Windows.UI.Color b) =>
        Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 18;

    // ===== Win32 =====
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public int Size;
        public int Width;
        public int Height;
        public short Planes;
        public short BitCount;
        public int Compression;
        public int SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public int ClrUsed;
        public int ClrImportant;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern bool StretchBlt(IntPtr dst, int dx, int dy, int dw, int dh,
        IntPtr src, int sx, int sy, int sw, int sh, int rop);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines,
        byte[] bits, ref BitmapInfoHeader header, uint usage);
}
