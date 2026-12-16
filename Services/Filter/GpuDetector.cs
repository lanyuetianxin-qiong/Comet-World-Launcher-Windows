using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace CometLauncher.Services.Filter;

/// <summary>显卡厂商</summary>
public enum GpuVendor
{
    Unknown,
    Nvidia,
    Amd,
    Intel
}

/// <summary>超分后端（Auto = 按显卡自动路由）</summary>
public enum FilterBackend
{
    Auto,
    Dlss,
    Dlss5,
    Fsr4,
    Fsr3,
    XeSS,
    /// <summary>老卡 / 核显：FSR 兜底</summary>
    Fallback
}

/// <summary>一块显卡的关键信息（只用到超分路由需要的那几项）</summary>
public sealed record GpuInfo(
    string Name,
    GpuVendor Vendor,
    long VramBytes,
    string DriverVersion,
    int RtxGeneration,
    int RdnaGeneration,
    bool IsArc)
{
    public bool IsNvidia => Vendor == GpuVendor.Nvidia;

    /// <summary>安培及以后的 RTX（20 / 30 / 40 / 50）</summary>
    public bool IsRtx => RtxGeneration >= 20;

    /// <summary>50 系：DLSS 5 优先</summary>
    public bool IsRtx50 => RtxGeneration >= 50;

    public string VramText => VramBytes > 0
        ? Math.Round(VramBytes / 1024.0 / 1024 / 1024, 0).ToString("F0") + " GB"
        : "显存未知";

    /// <summary>给 UI 用的一句话摘要</summary>
    public string Summary => Name + "（" + VramText + "）" + (DriverVersion.Length > 0 ? "  驱动 " + DriverVersion : "");
}

/// <summary>
/// 显卡检测：读注册表里的显示适配器（不依赖 WMI，避免额外 NuGet 包和慢查询），
/// 并按「NVIDIA → DLSS / AMD → FSR / Intel → XeSS / 其余 FSR 兜底」的规则选后端。
/// </summary>
public static class GpuDetector
{
    /// <summary>显示适配器类 GUID（HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-...}）</summary>
    private const string AdapterClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    /// <summary>所有显卡（核显、独显都会列出来）</summary>
    public static IReadOnlyList<GpuInfo> DetectAll()
    {
        var list = new List<GpuInfo>();

        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(AdapterClassKey);
            if (root == null) return list;

            foreach (var subName in root.GetSubKeyNames())
            {
                // 只认 0000 / 0001 这类实例键，其它子键是配置项
                if (subName.Length != 4 || !subName.All(char.IsAsciiDigit)) continue;

                using var sub = root.OpenSubKey(subName);
                var name = (sub?.GetValue("DriverDesc") as string ?? "").Trim();
                if (name.Length == 0) continue;

                // 系统兜底驱动 / 远程桌面显示，没有参考价值
                if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
                    continue;

                var vram = ReadVram(sub!);
                var driver = (sub?.GetValue("DriverVersion") as string ?? "").Trim();
                var gpu = Create(name, vram, driver);

                // 同一块卡可能挂多个实例键，按名字去重
                if (list.All(g => !string.Equals(g.Name, gpu.Name, StringComparison.OrdinalIgnoreCase)))
                    list.Add(gpu);
            }
        }
        catch
        {
            // 注册表读不到就当作未知显卡，调用方走兜底
        }

        // 独显排前面（显存大的优先），核显兜底
        return list
            .OrderByDescending(g => g.Vendor != GpuVendor.Unknown)
            .ThenByDescending(g => g.VramBytes)
            .ToList();
    }

    /// <summary>首选显卡：优先独显（显存大），没有就取第一块</summary>
    public static GpuInfo Detect()
    {
        var all = DetectAll();
        return all.Count > 0 ? all[0] : new GpuInfo("未检测到显卡", GpuVendor.Unknown, 0, "", 0, 0, false);
    }

    /// <summary>显存：新版驱动是 8 字节二进制，老驱动可能直接给 QWORD / DWORD</summary>
    private static long ReadVram(RegistryKey sub)
    {
        try
        {
            var value = sub.GetValue("HardwareInformation.qwMemorySize");
            return value switch
            {
                byte[] bytes when bytes.Length >= 8 => BitConverter.ToInt64(bytes, 0),
                byte[] bytes when bytes.Length >= 4 => BitConverter.ToInt32(bytes, 0),
                long l => l,
                int i => i,
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>按型号名解析厂商与架构代号（型号名是唯一在注册表里稳定的信息）</summary>
    public static GpuInfo Create(string name, long vramBytes, string driverVersion)
    {
        var upper = name.ToUpperInvariant();

        var vendor = upper switch
        {
            _ when upper.Contains("NVIDIA") || upper.Contains("GEFORCE") || upper.Contains("RTX ")
                || upper.Contains("GTX ") || upper.Contains("QUADRO") => GpuVendor.Nvidia,
            _ when upper.Contains("AMD") || upper.Contains("RADEON") || upper.Contains("ATI ") => GpuVendor.Amd,
            _ when upper.Contains("INTEL") => GpuVendor.Intel,
            _ => GpuVendor.Unknown
        };

        // RTX 20 / 30 / 40 / 50 系：RTX 后面的两位数字就是代次
        var rtx = 0;
        var m = Regex.Match(upper, @"RTX\s*(20|30|40|50)\d{2}");
        if (m.Success) rtx = int.Parse(m.Groups[1].Value);

        // RDNA 代次：AMD 用 RX 后面的千位数字判断（RX 90x0 = RDNA4，RX 7xxx = RDNA3，RX 6xxx = RDNA2）
        var rdna = 0;
        var am = Regex.Match(upper, @"RX\s*(\d)\d{3}");
        if (am.Success)
        {
            rdna = am.Groups[1].Value switch
            {
                "9" => 4,
                "7" => 3,
                "6" => 2,
                _ => 0
            };
        }

        var isArc = upper.Contains("ARC");
        return new GpuInfo(name.Trim(), vendor, vramBytes, driverVersion, rtx, rdna, isArc);
    }

    /// <summary>这张卡能跑哪些后端（UI 置灰和路由都用它）</summary>
    public static bool Supports(GpuInfo gpu, FilterBackend backend) => backend switch
    {
        FilterBackend.Auto => true,
        FilterBackend.Dlss5 => gpu.IsRtx50,
        FilterBackend.Dlss => gpu.IsRtx,
        FilterBackend.Fsr4 => gpu.Vendor == GpuVendor.Amd && gpu.RdnaGeneration >= 4,
        // FSR 是开放式的，A/N/I 都能跑，老卡靠它兜底
        FilterBackend.Fsr3 => true,
        FilterBackend.XeSS => gpu.Vendor == GpuVendor.Intel || gpu.IsArc,
        FilterBackend.Fallback => true,
        _ => false
    };

    /// <summary>
    /// 自动路由：
    /// NVIDIA RTX 20~50 → DLSS（50 系优先 DLSS5）；
    /// AMD → FSR4（RDNA4）/ FSR3（其余）；
    /// Intel Arc → XeSS；GTX10 / 老卡 / 核显 → FSR 兜底。
    /// </summary>
    public static FilterBackend Resolve(GpuInfo gpu) => gpu switch
    {
        { Vendor: GpuVendor.Nvidia, RtxGeneration: >= 50 } => FilterBackend.Dlss5,
        { Vendor: GpuVendor.Nvidia, IsRtx: true } => FilterBackend.Dlss,
        { Vendor: GpuVendor.Amd, RdnaGeneration: >= 4 } => FilterBackend.Fsr4,
        { Vendor: GpuVendor.Amd } => FilterBackend.Fsr3,
        { IsArc: true } => FilterBackend.XeSS,
        { Vendor: GpuVendor.Intel } => FilterBackend.XeSS,   // Intel 核显也走 XeSS 尝试，失败由调用方回退 FSR
        _ => FilterBackend.Fallback
    };

    /// <summary>用户选了具体后端时是否可用；不可用则回落到自动路由</summary>
    public static FilterBackend Apply(GpuInfo gpu, FilterBackend requested) =>
        requested != FilterBackend.Auto && Supports(gpu, requested) ? requested : Resolve(gpu);

    /// <summary>帧生成：NVIDIA 40/50 系走 DLSS-FG，其它卡走 FSR3-FG</summary>
    /// <summary>
    /// 是否支持帧生成：按 FSR3-FG 的官方范围判断
    /// （AMD RX 5000+ / NVIDIA RTX 20+ / Intel Arc）。
    /// DLSS-FG 需要 40 系的 Optical Flow，但那只是其中一条路径，
    /// 不能因为它把 30 系直接判死。
    /// </summary>
    public static bool SupportsFrameGeneration(GpuInfo gpu) =>
        gpu.Vendor switch
        {
            GpuVendor.Nvidia => gpu.RtxGeneration >= 20,   // 20/30 系只能走 FSR3-FG，40+ 才多一条 DLSS-FG
            GpuVendor.Amd => gpu.RdnaGeneration >= 1,      // RX 5000（RDNA1）起
            GpuVendor.Intel => gpu.IsArc,
            _ => false
            };

    /// <summary>后端显示名（UI 上必须区分 DLSS 与 FSR/XeSS 兼容模式，不能一律写 DLSS5）</summary>
    public static string Describe(FilterBackend backend) => backend switch
    {
        FilterBackend.Dlss5 => "DLSS 5（RTX 50 系）",
        FilterBackend.Dlss => "DLSS（RTX 20/30/40）",
        FilterBackend.Fsr4 => "FSR 4（AMD RDNA4）",
        FilterBackend.Fsr3 => "FSR 3（兼容模式）",
        FilterBackend.XeSS => "XeSS（Intel Arc）",
        FilterBackend.Fallback => "FSR 3（老卡 / 核显兜底）",
        _ => "自动"
    };

    /// <summary>配置里存的是字符串，这里安全转回枚举</summary>
    public static FilterBackend Parse(string? value) =>
        Enum.TryParse<FilterBackend>(value, ignoreCase: true, out var parsed) ? parsed : FilterBackend.Auto;

    /// <summary>枚举转配置字符串</summary>
    public static string ToKey(FilterBackend backend) => backend.ToString().ToLowerInvariant();
}
