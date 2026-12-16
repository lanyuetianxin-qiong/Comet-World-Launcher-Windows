using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace CometLauncher.Services;

/// <summary>内存清理：回收各进程工作集，释放物理内存</summary>
public static class MemoryCleaner
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_SET_QUOTA = 0x0100;

    /// <summary>当前进程是否已提权</summary>
    public static bool IsElevated
    {
        get
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>回收所有可访问进程的工作集，返回释放的物理内存 MB</summary>
    public static long Clean()
    {
        var before = HardwareMonitor.GetMemory().UsedGB;

        foreach (var p in Process.GetProcesses())
        {
            try { TrimProcess(p); }
            catch
            {
                // 单个进程失败不影响整体清理
            }
            finally
            {
                p.Dispose();
            }
        }

        // 给系统一点时间把释放的页交还
        Thread.Sleep(400);
        var after = HardwareMonitor.GetMemory().UsedGB;
        return Math.Max(0, (long)((before - after) * 1024));
    }

    /// <summary>遍历全部进程回收工作集，返回成功处理的进程数。</summary>
    /// <param name="skipPids">要跳过的进程（正在运行的游戏）</param>
    public static int TrimAllProcesses(IReadOnlyCollection<int>? skipPids = null)
    {
        Process[] all;
        try { all = Process.GetProcesses(); }
        catch { return 0; }

        var skip = skipPids is { Count: > 0 } ? new HashSet<int>(skipPids) : null;

        var count = 0;
        foreach (var p in all)
        {
            try
            {
                if (skip != null && skip.Contains(p.Id)) continue;
                if (TrimProcess(p)) count++;
            }
            catch
            {
                // 单个进程失败跳过
            }
            finally
            {
                p.Dispose();
            }
        }

        return count;
    }

    /// <summary>回收单个进程的工作集；拿不到句柄就返回 false</summary>
    private static bool TrimProcess(Process p)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, p.Id);
        if (h == IntPtr.Zero) return false;
        try { return EmptyWorkingSet(h); }
        finally { CloseHandle(h); }
    }

    /// <summary>以管理员身份启动本程序的内存清理子进程，返回是否成功拉起</summary>
    public static bool StartElevatedClean(out string? error)
    {
        error = null;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                error = "无法定位程序路径";
                return false;
            }

            var psi = new ProcessStartInfo(exe, "--clean-memory")
            {
                UseShellExecute = true,
                Verb = "runas",   // 触发 UAC
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            return true;
        }
        catch (Exception ex)
        {
            // 用户取消 UAC 时同样会抛异常
            error = ex.Message;
            return false;
        }
    }

    /// <summary>以管理员身份重启启动器，获得清理系统进程的权限</summary>
    public static bool RestartElevated(out string? error)
    {
        error = null;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                error = "无法定位程序路径";
                return false;
            }

            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"      // 触发 UAC
            });
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
