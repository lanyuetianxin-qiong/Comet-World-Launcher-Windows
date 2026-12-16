using System.IO;
using System.Text;

namespace CometLauncher.Services;

/// <summary>运行日志中枢：主窗口只负责写入，F3 打开的日志窗口订阅显示，日志默认不在主界面展示。</summary>
public static class LogHub
{
    private const int MaxLines = 4000;
    private static readonly object Gate = new();
    private static readonly Queue<string> Lines = new();

    private static StreamWriter? _file;

    /// <summary>有新日志行</summary>
    public static event Action<string>? LineAdded;

    /// <summary>日志被清空</summary>
    public static event Action? Cleared;

    /// <summary>本次运行的日志文件路径；没开启文件日志时为 null</summary>
    public static string? FilePath { get; private set; }

    /// <summary>已有的全部日志（用于日志窗口打开时补全历史）</summary>
    public static string Snapshot
    {
        get
        {
            lock (Gate) return string.Join(Environment.NewLine, Lines);
        }
    }

    /// <summary>最后 n 行</summary>
    public static string Tail(int n)
    {
        lock (Gate)
        {
            n = Math.Clamp(n, 1, MaxLines);
            return string.Join(Environment.NewLine, Lines.Skip(Math.Max(0, Lines.Count - n)));
        }
    }

    /// <summary>
    /// 开始把日志实时写入<软件目录>\log\ 下，文件名是「打开时间 + 启动器版本」。
    /// 写不了文件（只读目录 / 权限不足）就只保留内存日志，不影响启动。
    /// </summary>
    public static void StartFileLogging(string version)
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "log");
            Directory.CreateDirectory(dir);

            // 版本号里可能有 + 之类的字符，替换成合法文件名字符
            var bad = Path.GetInvalidFileNameChars();
            var safeVersion = new string((version ?? "unknown").Select(c => bad.Contains(c) ? '_' : c).ToArray());

            var path = Path.Combine(dir, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}_v{safeVersion}.log");

            lock (Gate)
            {
                _file = new StreamWriter(path, append: false, new UTF8Encoding(false))
                {
                    AutoFlush = true        // 实时落盘：每写一行立即 flush
                };

                FilePath = path;
            }

            Write($"[{DateTime.Now:HH:mm:ss}] ===== {AppInfo.Name} 启动，版本 {version} =====");
            Write($"[{DateTime.Now:HH:mm:ss}] 日志文件：{path}");

            // 只保留最近 30 份，防止 log 目录无限增长
            try
            {
                foreach (var old in new DirectoryInfo(dir).GetFiles("*.log")
                             .OrderByDescending(f => f.LastWriteTimeUtc)
                             .Skip(30))
                {
                    old.Delete();
                }
            }
            catch
            {
                // 旧日志删不掉就算了
            }
        }
        catch
        {
            lock (Gate)
            {
                _file = null;
                FilePath = null;
            }
        }
    }

    public static void Write(string line)
    {
        lock (Gate)
        {
            Lines.Enqueue(line);
            while (Lines.Count > MaxLines) Lines.Dequeue();

            // 实时写文件；落盘失败不抛给调用方，界面日志照常
            try { _file?.WriteLine(line); } catch { }
        }

        try { LineAdded?.Invoke(line); }
        catch { /* 订阅方异常不影响写日志 */ }
    }

    public static void Clear()
    {
        lock (Gate) Lines.Clear();
        try { Cleared?.Invoke(); }
        catch { /* 忽略 */ }
    }
}
