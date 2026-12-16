namespace CometLauncher.Models;

/// <summary>本地已安装的游戏版本</summary>
public class LocalVersion
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "release";
    public DateTime LaunchTime { get; set; }
}