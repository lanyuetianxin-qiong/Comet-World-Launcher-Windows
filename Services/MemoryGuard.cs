using System.Collections.Generic;
using System.Threading;

namespace CometLauncher.Services;

/// <summary>持续压制内存占用：后台按固定间隔把「空闲的工作集」交还给系统。</summary>
public static class MemoryGuard
{
    /// <summary>回收间隔（秒），由 Start 传入，默认 30</summary>
    public static int IntervalSeconds { get; private set; } = 30;

    /// <summary>每 N 个周期才压一次托管堆</summary>
    private const int GcEveryTicks = 5;

    private static Timer? _timer;
    private static int _ticks;

    public static bool IsRunning => _timer != null;

    /// <summary>上一轮回收释放的物理内存（MB）</summary>
    public static long LastFreedMB { get; private set; }

    /// <summary>上一轮回收的时间；从没跑过就是 default</summary>
    public static DateTime LastSweepAt { get; private set; }

    /// <summary>每轮回收结束后回调一次，参数是这一轮释放的 MB（可能为 0）</summary>
    public static event Action<long>? Swept;

    /// <summary>返回本轮要跳过的进程 ID（宿主注入）</summary>
    public static Func<IReadOnlyCollection<int>?>? SkipPidsProvider;

    /// <summary>开始持续压制；重复调用会先停掉上一个定时器</summary>
    /// <summary>首轮标记：第一轮跳过自身，见 Sweep()</summary>
    private static int _firstRunPending;

    public static void Start(int intervalSeconds = 30)
    {
        Stop();
        Interlocked.Exchange(ref _ticks, 0);
        Interlocked.Exchange(ref _firstRunPending, 1);
        IntervalSeconds = intervalSeconds < 1 ? 30 : intervalSeconds;

        // 开了就立刻回收一次（启动即生效），之后每 IntervalSeconds 一轮
        _timer = new Timer(_ => Sweep(), null, TimeSpan.Zero, TimeSpan.FromSeconds(IntervalSeconds));
    }

    /// <summary>手动立刻跑一轮（设置页的「立即回收」按钮），返回本轮释放的 MB</summary>
    public static long SweepNow()
    {
        Sweep();
        return LastFreedMB;
    }

    public static void Stop()
    {
        _timer?.Dispose();
        _timer = null;
    }

    private static void Sweep()
    {
        try
        {
            var before = HardwareMonitor.GetMemory().UsedGB;

            // 跳过正在运行的游戏进程
            var skip = new List<int>();
            try
            {
                var extra = SkipPidsProvider?.Invoke();
                if (extra != null) skip.AddRange(extra);
            }
            catch
            {
                // 宿主读进程表时出错就当作没有要跳过的
            }

            // 启动瞬间这一轮不碰自己：UI 正处在加载峰值，把自己踢出工作集只会换来满屏缺页、启动变慢
            if (Interlocked.Exchange(ref _firstRunPending, 0) == 1)
                skip.Add(Environment.ProcessId);

            // 先交托管垃圾再压工作集：顺序反过来的话，这一轮被回收的托管内存要等下一轮才真正还给系统
            if (Interlocked.Increment(ref _ticks) % GcEveryTicks == 0)
            {
                // 只做一次非阻塞回收：把启动器自己攒下的托管垃圾交掉，别把界面卡住
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
                Thread.Sleep(120);   // 给后台回收留一点时间再压工作集
            }

            MemoryCleaner.TrimAllProcesses(skip.Count > 0 ? skip : null);

            // 给系统一点时间把释放的页记到账上，再算差值
            Thread.Sleep(250);
            var after = HardwareMonitor.GetMemory().UsedGB;

            LastFreedMB = Math.Max(0, (long)((before - after) * 1024));
            LastSweepAt = DateTime.Now;
            Swept?.Invoke(LastFreedMB);
        }
        catch
        {
            // 单次失败无所谓，下个周期接着来
        }
    }
}
