namespace CometLauncher.Jigsaw;

/// <summary>plugin.json 的内容</summary>
public sealed class JigsawPluginManifest
{
    /// <summary>插件唯一 id，同时是目录名</summary>
    public string Id { get; set; } = "";

    /// <summary>显示名</summary>
    public string Name { get; set; } = "";

    public string Version { get; set; } = "1.0.0";

    public string Author { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>插件入口程序集文件名，相对插件目录</summary>
    public string Entry { get; set; } = "";

    /// <summary>实现 IJigsawPlugin 的完整类型名</summary>
    public string Type { get; set; } = "";

    /// <summary>插件要求的最低契约等级，缺省 1</summary>
    public int ApiLevel { get; set; } = 1;

    /// <summary>false 表示不加载</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>插件图标文件名（相对插件目录，如 icon.png；留空用默认拼图图标）</summary>
    public string Icon { get; set; } = "";

    /// <summary>目标平台标识（windows-x64 / linux-x64 / macos-arm64）；留空表示不限平台</summary>
    public string Platform { get; set; } = "";
}

/// <summary>插件平台标识：与 .jigpack 头部、plugin.json 的 platform 用同一套写法（不是 RID）</summary>
public static class JigsawPlatformId
{
    /// <summary>启动器当前运行的平台，如 windows-x64</summary>
    public static string Current { get; } = Build();

    /// <summary>空 = 不限平台；否则必须与当前平台一致</summary>
    public static bool Matches(string? platform) =>
        string.IsNullOrWhiteSpace(platform)
        || string.Equals(platform.Trim(), Current, StringComparison.OrdinalIgnoreCase);

    private static string Build()
    {
        var arch = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            System.Runtime.InteropServices.Architecture.Arm => "arm",
            _ => "x64",
        };

        if (OperatingSystem.IsWindows()) return "windows-" + arch;
        if (OperatingSystem.IsMacOS()) return "macos-" + arch;
        return "linux-" + arch;
    }
}

/// <summary>一个已加载插件的运行状态</summary>
public sealed class JigsawPluginState
{
    public JigsawPluginManifest Manifest { get; init; } = new();

    /// <summary>加载成功为 null，失败为错误描述</summary>
    public string? Error { get; set; }

    public bool IsLoaded => Error == null;
}
