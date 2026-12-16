using System.Reflection;

namespace CometLauncher.Services;

/// <summary>启动器自身的版本信息（版本号取编译日期）</summary>
public static class AppInfo
{
    public const string Name = "Comet World Launcher";

    /// <summary>SAO 菜单的圆按钮 / 子菜单 / 音效素材来源（Cad-noob/SAO-UI，Vue2 版）。</summary>
    public const string SaoUiProjectUrl = "https://github.com/Cad-noob/SAO-UI";

    /// <summary>形如 2026.11.09</summary>
    public static string Version { get; } = Resolve();

    private static string Resolve()
    {
        try
        {
            var raw = typeof(AppInfo).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            if (!string.IsNullOrWhiteSpace(raw))
            {
                // SDK 有可能在末尾追加 "+<commit sha>"，只留版本号本身
                var cut = raw.IndexOf('+');
                return cut > 0 ? raw[..cut] : raw;
            }
        }
        catch
        {
            // 反射失败不该影响界面
        }

        return "未知";
    }
}
