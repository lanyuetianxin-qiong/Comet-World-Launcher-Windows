using System.Text.Json.Serialization;

namespace CometLauncher.Models;

/// <summary>一个可启动的游戏实例 = MC 版本 + 可选模组加载器 + 加载器版本，拥有独立的 mods/config/saves。</summary>
public class Instance
{
    public string Name { get; set; } = "";
    /// <summary>原版 MC 版本 id（如 1.20.1）</summary>
    public string McVersion { get; set; } = "";
    /// <summary>加载器："" / fabric / quilt / forge / neoforge</summary>
    public string Loader { get; set; } = "";
    /// <summary>加载器版本号（如 0.16.0 / 47.2.0）</summary>
    public string LoaderVersion { get; set; } = "";
    /// <summary>实际启动用的版本 JSON id（无加载器时等于 McVersion，否则为加载器生成的 versionId）</summary>
    public string VersionId { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.Now;

    /// <summary>这个实例的版本隔离：true = 用自己的实例目录，false = 用公共游戏目录。</summary>
    public bool? Isolation { get; set; }

    /// <summary>预设名（null = 继承全局预设）</summary>
    public string? Preset { get; set; }

    /// <summary>游戏图标文件名（实例目录下，空则用默认图标）</summary>
    public string? Icon { get; set; }

    /// <summary>游戏 Java 路径（空 = 自动选择）</summary>
    public string? JavaPath { get; set; }

    /// <summary>用 java.exe（带控制台窗口）启动，而不是 javaw.exe；仅 Windows</summary>
    public bool UseJavaExe { get; set; }

    /// <summary>跳过 Java 与游戏的兼容性检查</summary>
    public bool SkipJavaCheck { get; set; }

    /// <summary>游戏内存（MB，0 = 自动分配）</summary>
    public int MemoryMB { get; set; }

    /// <summary>游戏窗口类型：window（默认）/ fullscreen</summary>
    public string WindowType { get; set; } = "window";

    /// <summary>快速游玩目标：存档文件夹名（单人）/ 服务器地址（多人），空 = 不启用</summary>
    public string QuickPlayTarget { get; set; } = "";

    /// <summary>自定义游戏运行路径（空 = 用实例 / 全局游戏目录）</summary>
    public string? GameDirOverride { get; set; }

    /// <summary>额外 JVM 参数（空格分隔，追加到启动命令）</summary>
    public string JvmArgs { get; set; } = "";

    /// <summary>环境变量（每行 KEY=VALUE）</summary>
    public string EnvironmentVariables { get; set; } = "";

    /// <summary>游戏进程优先级：low / below / normal / above / high</summary>
    public string ProcessPriority { get; set; } = "normal";

    /// <summary>启动游戏后启动器可见性：keep / minimize</summary>
    public string LauncherVisibility { get; set; } = "keep";

    /// <summary>options.txt 没有 lang 时是否按系统语言自动写入</summary>
    public bool AutoSwitchLanguage { get; set; } = true;

    /// <summary>启动前是否校验游戏文件完整性（SHA1）；null = 跟随全局设置</summary>
    public bool? CheckFileIntegrity { get; set; }

    [JsonIgnore]
    public string IsolationDisplay => Isolation switch
    {
        true => "版本隔离：开",
        false => "版本隔离：关",
        _ => "版本隔离：跟随默认策略"
    };

    [JsonIgnore]
    public string LoaderDisplayName => Loader switch
    {
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        _ => ""
    };

    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Loader)
        ? McVersion
        : $"{McVersion} + {LoaderDisplayName} {LoaderVersion}";

    /// <summary>列表圆形头像上的首字母（取显示名第一个字符，空则 "?"）</summary>
    [JsonIgnore]
    public string Avatar => string.IsNullOrWhiteSpace(DisplayName)
        ? "?"
        : DisplayName.Trim()[0].ToString().ToUpperInvariant();
}