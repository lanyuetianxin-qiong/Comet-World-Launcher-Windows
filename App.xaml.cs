using System;
using System.IO;
using System.Linq;
using CometLauncher.Jigsaw;
using CometLauncher.Services;
using Microsoft.UI.Xaml;

namespace CometLauncher;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();

        // 插件抛出的异常：记日志 + 禁用该插件 + 继续运行，不让整个启动器退出
        UnhandledException += (_, e) =>
        {
            if (JigsawHost.Instance.TryHandlePluginCrash(e.Exception))
            {
                e.Handled = true;
                return;
            }

            CrashLog("Xaml", e.Exception);
        };

        // 0xC000027B（stowed exception）可能绕过 XAML 的 UnhandledException
        AppDomain.CurrentDomain.UnhandledException +=
            (_, e) => CrashLog("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (JigsawHost.Instance.TryHandlePluginCrash(e.Exception))
            {
                e.SetObserved();
                return;
            }

            CrashLog("Task", e.Exception);
        };
    }

    private static void CrashLog(string source, Exception? ex)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CometWorld");
            Directory.CreateDirectory(dir);
            var log = Path.Combine(dir, "comet-crash.log");
            File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\n\n");
        }
        catch
        {
            // 忽略写日志失败
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // 以管理员身份启动的清理子进程：清理完写结果并立即退出，不再创建窗口
        if (Environment.GetCommandLineArgs().Any(a => a == "--clean-memory"))
        {
            RunMemoryClean();
            return;
        }

        // 只有开启了必须管理员权限的功能（画质增强要写 Java 安装目录）才提权重启自己；
        // 没开就普通权限运行（拖拽、文件选择器都正常）。用户取消 UAC 也继续普通权限。
        if (TryRelaunchElevatedIfNeeded()) return;

        // 每次启动写一份实时日志：log\<打开时间>_v<版本>.log
        LogHub.StartFileLogging(AppInfo.Version);

        _window = new MainWindow();
        _window.Activate();
    }

    /// <summary>
    /// 需要管理员的功能开着、但当前不是管理员时，用 UAC 重新拉起自己。
    /// 返回 true 表示已经拉起新进程、当前进程应退出。
    /// </summary>
    private static bool TryRelaunchElevatedIfNeeded()
    {
        if (MemoryCleaner.IsElevated) return false;

        AppSettings settings;
        try { settings = AppSettings.Load(); }
        catch { return false; }

        // 画质增强要写 Java 安装目录（常在 Program Files）、自动内存压制要清系统进程，
        // 两者都需要管理员；两个都关掉才普通权限启动（拖拽、文件选择器正常）。
        if (!settings.Filter.Enabled && !settings.AutoCleanMemory) return false;

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            });

            Environment.Exit(0);
            return true;
        }
        catch
        {
            // 用户取消 UAC：继续普通权限运行（画质增强启动时会提示写目录失败）
            return false;
        }
    }

    private static void RunMemoryClean()
    {
        try
        {
            var freed = MemoryCleaner.Clean();
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CometWorld");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "clean-result.txt"), freed.ToString());
        }
        catch
        {
            // 清理失败也直接退出
        }
        Environment.Exit(0);
    }
}
