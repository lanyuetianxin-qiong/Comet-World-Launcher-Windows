using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CometLauncher.Services;

/// <summary>硬件信息与实时占用检测（系统原生 API）</summary>
public static class HardwareMonitor
{
    // ===== CPU 占用：两次 GetSystemTimes 采样差值 =====
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    // ===== 物理内存 =====
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    // ===== 显示器模式（分辨率 / 刷新率） =====
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public ushort dmColor;
        public ushort dmDuplex;
        public ushort dmYResolution;
        public ushort dmTTOption;
        public ushort dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODE devMode);

    private const int ENUM_CURRENT_SETTINGS = -1;

    private static long _prevIdle, _prevKernel, _prevUser;
    private static bool _cpuPrimed;
    private static double _cpuSmoothed;

    /// <summary>取本次采样区间内的 CPU 总占用百分比（首次调用只建立基准，返回上一次平滑值）</summary>
    public static double GetCpuUsage()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return _cpuSmoothed;

        if (!_cpuPrimed)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _cpuPrimed = true;
            return 0;
        }

        var dIdle = idle - _prevIdle;
        var dKernel = kernel - _prevKernel;   // 内核时间已包含空闲时间
        var dUser = user - _prevUser;
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        var total = dKernel + dUser;
        if (total <= 0) return _cpuSmoothed;

        var sample = Math.Clamp((total - dIdle) * 100.0 / total, 0, 100);
        // 平滑处理，避免单秒尖峰
        _cpuSmoothed = _cpuSmoothed <= 0 ? sample : _cpuSmoothed * 0.6 + sample * 0.4;
        return _cpuSmoothed;
    }

    /// <summary>物理内存使用情况，单位 GB</summary>
    public static (double UsedGB, double TotalGB, double Percent) GetMemory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m) || m.ullTotalPhys == 0) return (0, 0, 0);

        const double gb = 1024.0 * 1024 * 1024;
        var total = m.ullTotalPhys / gb;
        var used = (m.ullTotalPhys - m.ullAvailPhys) / gb;
        return (used, total, m.dwMemoryLoad);
    }

    /// <summary>CPU 型号字符串</summary>
    public static string GetCpuModel()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "未知处理器";
        }
        catch
        {
            return "未知处理器";
        }
    }

    /// <summary>显卡型号与显存（GB），有独显时优先报独显</summary>
    public static (string Name, double VramGB) GetGpu()
    {
        var found = new List<(string Name, double Vram)>();

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root != null)
            {
                foreach (var sub in root.GetSubKeyNames())
                {
                    // 只取形如 0000 / 0001 的实例键
                    if (sub.Length != 4 || !int.TryParse(sub, out _)) continue;
                    using var gpu = root.OpenSubKey(sub);
                    var name = (gpu?.GetValue("DriverDesc") as string)?.Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (IsFakeGpu(name)) continue;

                    // 显存大小：qwMemorySize 为 64 位字节数，部分驱动只写 MemorySize（32 位）
                    double vram = 0;
                    if (gpu!.GetValue("HardwareInformation.qwMemorySize") is long qw && qw > 0)
                        vram = qw / 1024.0 / 1024 / 1024;
                    else if (gpu.GetValue("HardwareInformation.MemorySize") is byte[] raw && raw.Length >= 4)
                        vram = BitConverter.ToUInt32(raw, 0) / 1024.0 / 1024 / 1024;

                    found.Add((name, vram));
                }
            }
        }
        catch
        {
            // 忽略读取失败
        }

        if (found.Count == 0) return ("未知显卡", 0);

        // 独显优先；多块独显时报显存最大的那块（笔记本 MUX / 外接显卡的情况）
        var discrete = found.Where(g => IsDiscreteGpu(g.Name))
                            .OrderByDescending(g => g.Vram)
                            .ToList();
        if (discrete.Count > 0) return discrete[0];

        // 只有核显：挑显存最大的那块，避开 0 显存的残留键
        var best = found.OrderByDescending(g => g.Vram).First();
        return best;
    }

    /// <summary>虚拟显示器 / 基础显示适配器这类「假显卡」，不算独显也不算核显</summary>
    private static bool IsFakeGpu(string name) =>
        name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Remote", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Mirror", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("DisplayLink", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Oray", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Parsec", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("ToDesk", StringComparison.OrdinalIgnoreCase);

    /// <summary>独显识别：NVIDIA（GeForce / Quadro / RTX / GTX）、AMD 独显（Radeon RX / Pro / FirePro）。</summary>
    private static bool IsDiscreteGpu(string name) =>
        name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("GTX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon RX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Intel(R) Arc", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Arc(TM)", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Arc A", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Arc B", StringComparison.OrdinalIgnoreCase);

    /// <summary>主显示器分辨率与刷新率</summary>
    public static (int Width, int Height, int Refresh) GetDisplay()
    {
        try
        {
            var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm))
                return ((int)dm.dmPelsWidth, (int)dm.dmPelsHeight, (int)dm.dmDisplayFrequency);
        }
        catch
        {
            // 忽略读取失败
        }
        return (0, 0, 0);
    }
}
