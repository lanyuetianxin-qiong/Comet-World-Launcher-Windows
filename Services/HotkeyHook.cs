using System.Runtime.InteropServices;

namespace CometLauncher.Services;

/// <summary>全局低层键盘钩子：只在本启动器的窗口位于前台时响应 F3。</summary>
public sealed class HotkeyHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int VkF3 = 0x72;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private readonly LowLevelKeyboardProc _proc;     // 必须字段持有，防止被 GC 回收
    private readonly Func<bool> _isActive;
    private readonly Action _onHotkey;
    private IntPtr _hook;

    public HotkeyHook(Func<bool> isActive, Action onHotkey)
    {
        _isActive = isActive;
        _onHotkey = onHotkey;
        _proc = Callback;
        try
        {
            _hook = SetWindowsHookEx(WhKeyboardLl, _proc, IntPtr.Zero, 0);
        }
        catch
        {
            _hook = IntPtr.Zero;
        }
    }

    private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && (wParam == WmKeyDown || wParam == WmSysKeyDown))
            {
                var vk = Marshal.ReadInt32(lParam);
                if (vk == VkF3 && _isActive())
                    _onHotkey();
            }
        }
        catch
        {
            // 钩子内部异常不能向外抛
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>当前前台窗口是否是给定的窗口句柄</summary>
    public static bool IsForeground(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_hook); } catch { /* 忽略 */ }
        _hook = IntPtr.Zero;
    }
}
