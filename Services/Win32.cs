using System.Runtime.InteropServices;

namespace CometLauncher.Services;

/// <summary>Win32 窗口操作：最小化 / 最大化 / 还原 / 置顶 / 枚举窗口</summary>
public static class Win32
{
    private const int SwMinimize = 6;
    private const int SwMaximize = 3;
    private const int SwRestore = 9;

    // WINDOWPLACEMENT.flags：最小化前是最大化，还原时应恢复最大化
    private const int WpfRestoreToMaximized = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public NativePoint MinPosition;
        public NativePoint MaxPosition;
        public NativeRect NormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    public static void Minimize(IntPtr hWnd) => ShowWindow(hWnd, SwMinimize);

    private const int GwlpHwndParent = -8;

    /// <summary>把 child 设成 owner 的附属窗口：只在 owner 之上，不盖住其他程序</summary>
    public static void SetOwner(IntPtr child, IntPtr owner)
    {
        if (child == IntPtr.Zero || owner == IntPtr.Zero) return;
        SetWindowLongPtr(child, GwlpHwndParent, owner);
        // 设完 owner 立刻重排一次，否则 Z 序要等下一次激活才更新
        SetWindowPos(child, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
    }

    /// <summary>最大化</summary>
    public static void Maximize(IntPtr hWnd) => ShowWindow(hWnd, SwMaximize);

    public static void Restore(IntPtr hWnd)
    {
        if (!IsIconic(hWnd)) return;

        // 最小化前是最大化：还原时直接最大化，否则会掉回还原尺寸（小窗口）
        var wp = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (GetWindowPlacement(hWnd, ref wp) && (wp.Flags & WpfRestoreToMaximized) != 0)
            ShowWindow(hWnd, SwMaximize);
        else
            ShowWindow(hWnd, SwRestore);
    }

    /// <summary>窗口是否处于最小化状态</summary>
    public static bool IsMinimized(IntPtr hWnd) => IsIconic(hWnd);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int vKey);

    /// <summary>Shift 键当前是否按下</summary>
    public static bool IsShiftDown() => (GetKeyState(0x10) & 0x8000) != 0;

    // ===== 置顶 =====
    // SWP_NOSIZE=0x0001、SWP_NOMOVE=0x0002、SWP_NOZORDER=0x0004
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
                                            int x, int y, int cx, int cy, uint uFlags);

    /// <summary>置顶 / 取消置顶</summary>
    public static void SetTopMost(IntPtr hWnd, bool topMost)
    {
        SetWindowPos(hWnd, topMost ? HwndTopMost : HwndNoTopMost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>把窗口摆到指定矩形（物理像素）</summary>
    public static void SetWindowRect(IntPtr hWnd, int x, int y, int width, int height)
        => SetWindowPos(hWnd, IntPtr.Zero, x, y, width, height, SwpNoZOrder | SwpShowWindow);

    // ===== 显示器矩形 =====
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    /// <summary>窗口所在显示器的矩形（物理像素）</summary>
    public static NativeRect GetMonitorRect(IntPtr hWnd)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(hWnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info))
            return new NativeRect { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        return info.Monitor;
    }

    // ===== 别的进程的窗口 =====
    private const int GwlStyle = -16;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickFrame = 0x00040000L;
    private const long WsSysMenu = 0x00080000L;
    private const long WsMinimizeBox = 0x00020000L;
    private const long WsMaximizeBox = 0x00010000L;
    private const uint SwpFrameChanged = 0x0020;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>枚举这批进程里可见的顶层窗口（标题非空）</summary>
    public static List<(IntPtr Hwnd, string Title)> ProcessWindows(IEnumerable<int> pids)
    {
        var wanted = new HashSet<int>(pids);
        var result = new List<(IntPtr, string)>();
        if (wanted.Count == 0) return result;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!wanted.Contains((int)pid)) return true;

            var len = GetWindowTextLength(hwnd);
            if (len <= 0) return true;

            var buffer = new System.Text.StringBuilder(len + 2);
            GetWindowText(hwnd, buffer, buffer.Capacity);
            var title = buffer.ToString();
            if (title.Length > 0) result.Add((hwnd, title));
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>把别人的窗口改成无边框并铺满屏幕</summary>
    public static void MakeBorderlessFullScreen(IntPtr hWnd)
    {
        try
        {
            var style = GetWindowLongPtr(hWnd, GwlStyle).ToInt64();
            style &= ~(WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
            SetWindowLongPtr(hWnd, GwlStyle, new IntPtr(style));

            var rect = GetMonitorRect(hWnd);
            SetWindowPos(hWnd, IntPtr.Zero, rect.Left, rect.Top,
                rect.Right - rect.Left, rect.Bottom - rect.Top,
                SwpFrameChanged | SwpNoZOrder | SwpShowWindow);
        }
        catch
        {
            // 忽略失败
        }
    }

    /// <summary>把别人的窗口拉到前台（先 AttachThreadInput 挂靠前台线程）</summary>
    public static void BringToFront(IntPtr hWnd)
    {
        try
        {
            if (IsIconic(hWnd)) Restore(hWnd);

            var foreground = GetForegroundWindow();
            if (foreground == hWnd) return;

            var currentThread = GetCurrentThreadId();
            var foregroundThread = foreground == IntPtr.Zero ? 0 : GetWindowThreadProcessId(foreground, out _);

            var attached = false;
            if (foregroundThread != 0 && foregroundThread != currentThread)
                attached = AttachThreadInput(currentThread, foregroundThread, true);

            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);

            if (attached) AttachThreadInput(currentThread, foregroundThread, false);
        }
        catch
        {
            // 忽略失败
        }
    }
}
