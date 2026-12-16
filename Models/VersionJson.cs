using System.Text.Json.Serialization;

namespace CometLauncher.Models;

/// <summary>version/{id}/{id}.json 的完整解析模型（Minecraft 版本定义文件）</summary>
public class VersionJson
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("inheritsFrom")] public string? InheritsFrom { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "release";
    [JsonPropertyName("mainClass")] public string MainClass { get; set; } = "";
    [JsonPropertyName("minecraftArguments")] public string? MinecraftArguments { get; set; }

    [JsonPropertyName("arguments")] public ArgumentGroups? Arguments { get; set; }

    [JsonPropertyName("assetIndex")] public AssetIndexInfo? AssetIndex { get; set; }
    [JsonPropertyName("assets")] public string? Assets { get; set; }

    [JsonPropertyName("javaVersion")] public JavaVersionInfo? JavaVersion { get; set; }

    [JsonPropertyName("libraries")] public List<LibraryEntry> Libraries { get; set; } = new();

    [JsonPropertyName("downloads")] public DownloadSet? Downloads { get; set; }
}

public class ArgumentGroups
{
    [JsonPropertyName("game")] public List<System.Text.Json.JsonElement> Game { get; set; } = new();
    [JsonPropertyName("jvm")] public List<System.Text.Json.JsonElement> Jvm { get; set; } = new();
}

public class AssetIndexInfo
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("totalSize")] public long TotalSize { get; set; }
}

public class JavaVersionInfo
{
    [JsonPropertyName("component")] public string Component { get; set; } = "";
    [JsonPropertyName("majorVersion")] public int MajorVersion { get; set; }
}

public class DownloadSet
{
    [JsonPropertyName("client")] public FileDownload? Client { get; set; }
}

public class FileDownload
{
    [JsonPropertyName("sha1")] public string Sha1 { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";

    /// <summary>官方给出的 maven 相对路径（如 net/minecraftforge/forge/26.1-62.0.9/forge-26.1-62.0.9-client.jar）。</summary>
    [JsonPropertyName("path")] public string? Path { get; set; }
}

public class LibraryEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("natives")] public Dictionary<string, string>? Natives { get; set; }

    /// <summary>库所在的 maven 仓库根地址（Fabric / Quilt / Forge 的 version json 常只给 url，不给 downloads）。</summary>
    [JsonPropertyName("url")] public string? Url { get; set; }

    [JsonPropertyName("downloads")] public LibraryDownloads? Downloads { get; set; }

    [JsonPropertyName("rules")] public List<RuleEntry>? Rules { get; set; }

    /// <summary>name 第4段 classifier，如 natives-windows（1.20.5+ 新版原生库布局）</summary>
    public string? Classifier
    {
        get
        {
            var parts = Name.Split(':');
            return parts.Length > 3 ? parts[3] : null;
        }
    }

    public string Group => Name.Split(':')[0];

    /// <summary>maven 坐标转相对路径，如 com.example:lib:1.0 → com/example/lib/1.0/lib-1.0.jar</summary>
    public string? GetArtifactPath()
    {
        var parts = Name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        return $"{group}/{artifact}/{version}/{artifact}-{version}.jar";
    }

    /// <summary>name 带 classifier（第4段）时的相对路径</summary>
    public string? GetClassifierPathFromName()
    {
        var parts = Name.Split(':');
        if (parts.Length < 4) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        var classifier = parts[3];
        return $"{group}/{artifact}/{version}/{artifact}-{version}-{classifier}.jar";
    }

    /// <summary>配合 natives 平台，返回分类器路径</summary>
    public string? GetClassifierPath(string classifier, bool? key)
    {
        var parts = Name.Split(':');
        if (parts.Length < 3) return null;
        var group = parts[0].Replace('.', '/');
        var artifact = parts[1];
        var version = parts[2];
        return $"{group}/{artifact}/{version}/{artifact}-{version}{(classifier == "$" ? "" : "-" + classifier)}.jar";
    }
}

public class LibraryDownloads
{
    [JsonPropertyName("artifact")] public FileDownload? Artifact { get; set; }
    [JsonPropertyName("classifiers")] public Dictionary<string, FileDownload>? Classifiers { get; set; }
}

public class RuleEntry
{
    [JsonPropertyName("action")] public string Action { get; set; } = "allow";
    [JsonPropertyName("os")] public OsRule? Os { get; set; }
}

public class OsRule
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public class AssetObject
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

public class AssetIndex
{
    [JsonPropertyName("objects")] public Dictionary<string, AssetObject> Objects { get; set; } = new();
}