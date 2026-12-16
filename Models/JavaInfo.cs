namespace CometLauncher.Models;

/// <summary>Java 运行时信息</summary>
public class JavaInfo
{
    public string Path { get; set; } = "";
    public string Version { get; set; } = "";
    public int MajorVersion { get; set; }
    public string Arch { get; set; } = "64";
    public string Vendor { get; set; } = "";

    public string Display
    {
        get
        {
            var versionText = MajorVersion > 0
                ? $"Java{MajorVersion}"
                : (string.IsNullOrEmpty(Version) ? "Java" : Version);
            var vendorText = string.IsNullOrEmpty(Vendor) ? "" : $"{Vendor} ";
            return $"{vendorText}{versionText} ({Arch}位)";
        }
    }
}