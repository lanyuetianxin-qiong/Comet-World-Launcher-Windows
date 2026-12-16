using System.Text.Json.Serialization;

namespace CometLauncher.Models;

/// <summary>Mojang 版本清单条目（对应 version_manifest）</summary>
public class ManifestVersion
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "release";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("time")] public string Time { get; set; } = "";
    [JsonPropertyName("releaseTime")] public string ReleaseTime { get; set; } = "";

    public string DisplayType => AprilFoolsVersions.Is(Id)
        ? "愚人节版"
        : Type switch
        {
            "release" => "正式版",
            "snapshot" => "快照",
            "old_beta" => "旧版 Beta",
            "old_alpha" => "旧版 Alpha",
            _ => Type
        };

    /// <summary>列表里那一行方块图标用哪种：release / snapshot / aprilfools / old</summary>
    [JsonIgnore]
    public string IconKind => AprilFoolsVersions.Is(Id)
        ? "aprilfools"
        : Type switch
        {
            "release" => "release",
            "old_beta" or "old_alpha" => "old",
            _ => "snapshot"
        };
}

/// <summary>愚人节版。官方清单里它们和普通快照一样都是 <c>type=snapshot</c>，没有任何标记。</summary>
public static class AprilFoolsVersions
{
    private static readonly HashSet<string> Ids = new(StringComparer.OrdinalIgnoreCase)
    {
        "15w14a",                 // 2015 · 爱的拥抱
        "1.RV-Pre1",              // 2016 · 时尚小更新
        "3D Shareware v1.34",     // 2019 · 3D Shareware
        "20w14infinite",          // 2020 · 无限快照
        "22w13oneblockatatime",   // 2022 · 一拳一个方块
        "23w13a_or_b",            // 2023 · 投票更新
        "24w14potato",            // 2024 · 毒土豆
        "25w14craftmine",         // 2025 · Craftmine
    };

    /// <summary>这个版本 id 是不是愚人节版</summary>
    public static bool Is(string id) => Ids.Contains(id);
}

public class VersionManifest
{
    [JsonPropertyName("latest")] public LatestInfo Latest { get; set; } = new();
    [JsonPropertyName("versions")] public List<ManifestVersion> Versions { get; set; } = new();
}

public class LatestInfo
{
    [JsonPropertyName("release")] public string Release { get; set; } = "";
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = "";
}