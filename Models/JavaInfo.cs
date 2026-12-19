namespace CometLauncher.Models;

/// <summary>Java 运行时信息</summary>
public class JavaInfo
{
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public int MajorVersion { get; set; }
    public string Arch { get; set; } = "64";
    public string Vendor { get; set; } = "";

    /// <summary>是否在下拉里附带完整文件路径（手动选择的 Java 用）</summary>
    public bool ShowPath { get; set; }

    /// <summary>是否是用户手动选择 / 手动指定的运行时（只有这种选项可以删除）</summary>
    public bool IsManual { get; set; }

    public string Display
    {
        get
        {
            var versionText = MajorVersion > 0
                ? $"Java{MajorVersion}"
                : (string.IsNullOrEmpty(Version) ? "Java" : Version);
            var vendorText = string.IsNullOrEmpty(Vendor) ? "" : $"{Vendor} ";
            var text = $"{vendorText}{versionText} ({Arch}位)";
            return ShowPath && !string.IsNullOrWhiteSpace(Path) ? $"{text} · {Path}" : text;
        }
    }
}