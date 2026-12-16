using System.Text.Json.Serialization;

namespace CometLauncher.Services.Filter;

/// <summary>
/// 画质增强模块配置（JSON 节点名保留为 Upscaling，兼容老配置文件）。
/// 只记录用户选择与组件下载地址，不记录任何闭源 dll 的内容。
/// </summary>
public sealed class FilterSettings
{
    /// <summary>总开关：关着的时候启动流程完全不碰游戏目录 / Java 目录</summary>
    public bool Enabled { get; set; }

    /// <summary>后端：auto / dlss / dlss5 / fsr4 / fsr3 / xess</summary>
    public string Backend { get; set; } = "auto";

    /// <summary>
    /// 渲染 API：auto（按 mods 里有没有 VulkanMod 判断）/ opengl / vulkan。
    /// OpenGL 走 opengl32.dll 代理，Vulkan 走 vulkan-1.dll 代理 + VK_LAYER_feed_vk。
    /// </summary>
    public string RenderApi { get; set; } = "auto";

    /// <summary>画质预设：quality / balanced / performance</summary>
    public string Preset { get; set; } = "quality";

    /// <summary>帧生成单独开关（只有支持的卡才允许打开）</summary>
    public bool FrameGeneration { get; set; }

    /// <summary>
    /// 是否加载神经渲染链路（renodx-dlss5 / deep-fried-chicken addon + nvngx_dlssnr.dll）。
    /// **默认关闭**：非 RTX 50 系加载它时，NGX 会报 unsupported hw 并把游戏进程一起带崩。
    /// 只有确认硬件满足（Blackwell）或用了修改版模型时才建议打开。
    /// </summary>
    public bool EnableNeuralRendering { get; set; }

    /// <summary>锐化开关与强度（0~100，交给 ReShade 的 CAS 使用）</summary>
    public bool Sharpening { get; set; } = true;

    public int Sharpness { get; set; } = 30;

    /// <summary>
    /// 缺少组件时是否联网下载。默认关闭：组件随安装包内置，开箱即用；
    /// 只有用户主动打开这个开关才会去拉 gh-proxy / GitHub 上的包。
    /// </summary>
    public bool AutoDownload { get; set; }

    /// <summary>用户已同意的免责声明版本号；版本号变了会重新弹窗</summary>
    public string AcceptedDisclaimer { get; set; } = "";

    /// <summary>
    /// 外部组件根目录（可选）：指向本机已有的 DLSS 5 资源目录（例如 DLSS 5 Swapper 的 payload）。
    /// 启动器只读取它、复制到 Java 目录，**绝不把这个目录的内容打进安装包**；留空时自动探测常见位置。
    /// </summary>
    public string ExternalComponentRoot { get; set; } = "";

    /// <summary>
    /// 组件下载地址（组件 id → URL）。默认两条走 gh-proxy 加速的源码 zip：
    /// ReShade 没有官方成品二进制包，源码包要自己编译；DLSS5-Feeder 同理，
    /// 想省事可以把 dlss5-feed.addon64 的 Release 直链填进来。
    /// </summary>
    public Dictionary<string, string> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["reshade"] = "https://gh-proxy.com/https://github.com/crosire/reshade/archive/refs/heads/main.zip",
        // 注意仓库名是 jlrouzies-fr（网上流传的 jrlouies-fr 是 404）
        ["dlss5-feeder"] = "https://gh-proxy.com/https://github.com/jlrouzies-fr/DLSS5-Feeder/releases/download/v2.0.0/DLSS5-Feeder-2.0.0.zip"
    };

    /// <summary>画质预设的中文名（UI 与 ini 生成共用）</summary>
    [JsonIgnore]
    public string PresetName => Preset switch
    {
        "performance" => "性能",
        "balanced" => "平衡",
        _ => "质量"
    };

    /// <summary>预设对应的渲染比例（后置超分用它反推放大倍率）</summary>
    [JsonIgnore]
    public double PresetRatio => Preset switch
    {
        "performance" => 0.5,
        "balanced" => 0.66,
        _ => 0.75
    };
}
