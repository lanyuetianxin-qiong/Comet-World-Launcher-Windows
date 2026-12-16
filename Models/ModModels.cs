using System.Text.Json.Serialization;

namespace CometLauncher.Models;

// ===================== Modrinth =====================

public class ModrinthSearchResponse
{
    [JsonPropertyName("hits")] public List<ModrinthHit> Hits { get; set; } = new();
    [JsonPropertyName("total_hits")] public int TotalHits { get; set; }
}

public class ModrinthHit
{
    [JsonPropertyName("project_id")] public string ProjectId { get; set; } = "";
    [JsonPropertyName("project_type")] public string ProjectType { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("icon_url")] public string? IconUrl { get; set; }
    [JsonPropertyName("downloads")] public long Downloads { get; set; }
    [JsonPropertyName("follows")] public int Follows { get; set; }
    [JsonPropertyName("categories")] public List<string>? Categories { get; set; }
    [JsonPropertyName("versions")] public List<string>? Versions { get; set; }
    [JsonPropertyName("author")] public string? Author { get; set; }
    [JsonPropertyName("date_modified")] public string? DateModified { get; set; }

    [JsonIgnore] public string IdOrSlug => string.IsNullOrEmpty(Slug) ? ProjectId : Slug;
}

public class ModrinthVersion
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version_number")] public string VersionNumber { get; set; } = "";
    [JsonPropertyName("game_versions")] public List<string>? GameVersions { get; set; }
    [JsonPropertyName("loaders")] public List<string>? Loaders { get; set; }
    [JsonPropertyName("files")] public List<ModrinthFile> Files { get; set; } = new();
    [JsonPropertyName("date_published")] public string? DatePublished { get; set; }
    [JsonPropertyName("dependencies")] public List<ModrinthDependency>? Dependencies { get; set; }
}

/// <summary>版本里的一条前置依赖（Modrinth 的 dependencies 字段）</summary>
public class ModrinthDependency
{
    [JsonPropertyName("version_id")] public string? VersionId { get; set; }
    [JsonPropertyName("project_id")] public string? ProjectId { get; set; }
    [JsonPropertyName("file_name")] public string? FileName { get; set; }
    [JsonPropertyName("dependency_type")] public string DependencyType { get; set; } = "";
}

/// <summary>/projects?ids=[...] 返回的项目信息（依赖列表展示用）</summary>
public class ModrinthProject
{
    [JsonPropertyName("id")] public string ProjectId { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("icon_url")] public string? IconUrl { get; set; }
    [JsonPropertyName("project_type")] public string ProjectType { get; set; } = "";
    [JsonPropertyName("downloads")] public long Downloads { get; set; }
    [JsonPropertyName("categories")] public List<string>? Categories { get; set; }

    [JsonIgnore] public string IdOrSlug => string.IsNullOrEmpty(Slug) ? ProjectId : Slug;
}

public class ModrinthFile
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("filename")] public string Filename { get; set; } = "";
    [JsonPropertyName("primary")] public bool Primary { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("hashes")] public Dictionary<string, string>? Hashes { get; set; }

    [JsonIgnore]
    public string? Sha1 => Hashes != null && Hashes.TryGetValue("sha1", out var v) ? v : null;
}

// ===================== CurseForge 官方 API =====================

public class CfResponse<T>
{
    [JsonPropertyName("data")] public T? Data { get; set; }
}

public class CfMod
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("logo")] public CfLogo? Logo { get; set; }
    [JsonPropertyName("downloadCount")] public long DownloadCount { get; set; }
}

public class CfLogo
{
    [JsonPropertyName("url")] public string? Url { get; set; }
}

public class CfFile
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("fileName")] public string FileName { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("downloadUrl")] public string? DownloadUrl { get; set; }
    [JsonPropertyName("gameVersions")] public List<string>? GameVersions { get; set; }
    [JsonPropertyName("fileDate")] public string? FileDate { get; set; }
}

// ===================== cfwidget（免 Key 通道） =====================

public class CfWidgetMod
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("files")] public List<CfWidgetFile>? Files { get; set; }
}

public class CfWidgetFile
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("filename")] public string? Filename { get; set; }
    [JsonPropertyName("download")] public string? Download { get; set; }
    [JsonPropertyName("versions")] public List<string>? Versions { get; set; }
}

// ===================== 整合包 =====================

/// <summary>Modrinth .mrpack 里的 modrinth.index.json</summary>
public class MrpackIndex
{
    [JsonPropertyName("formatVersion")] public int FormatVersion { get; set; }
    [JsonPropertyName("game")] public string Game { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("dependencies")] public Dictionary<string, string>? Dependencies { get; set; }
    [JsonPropertyName("files")] public List<MrpackFile> Files { get; set; } = new();

    [JsonIgnore]
    public string MinecraftVersion =>
        Dependencies != null && Dependencies.TryGetValue("minecraft", out var v) ? v : "";

    /// <summary>解析出加载器类型与版本（fabric-loader / forge / neoforge / quilt-loader）</summary>
    [JsonIgnore]
    public (string Loader, string Version) LoaderInfo
    {
        get
        {
            if (Dependencies == null) return ("", "");
            foreach (var key in new[] { "fabric-loader", "quilt-loader", "forge", "neoforge" })
                if (Dependencies.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v))
                    return (key, v);
            return ("", "");
        }
    }
}

public class MrpackFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("downloads")] public List<string> Downloads { get; set; } = new();
    [JsonPropertyName("fileSize")] public long FileSize { get; set; }
    [JsonPropertyName("hashes")] public Dictionary<string, string>? Hashes { get; set; }
    [JsonPropertyName("env")] public Dictionary<string, string>? Env { get; set; }

    [JsonIgnore]
    public string? Sha1 => Hashes != null && Hashes.TryGetValue("sha1", out var v) ? v : null;

    [JsonIgnore]
    public bool IsClientSide => Env == null || !Env.TryGetValue("client", out var c) || c != "unsupported";
}

/// <summary>CurseForge 整合包里的 manifest.json</summary>
public class CurseManifest
{
    [JsonPropertyName("manifestType")] public string ManifestType { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("minecraft")] public CurseManifestMinecraft? Minecraft { get; set; }
    [JsonPropertyName("files")] public List<CurseManifestFile> Files { get; set; } = new();
}

public class CurseManifestMinecraft
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("modLoaders")] public List<CurseManifestLoader>? ModLoaders { get; set; }
}

public class CurseManifestLoader
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("primary")] public bool Primary { get; set; }
}

public class CurseManifestFile
{
    [JsonPropertyName("projectID")] public int ProjectId { get; set; }
    [JsonPropertyName("fileID")] public int FileId { get; set; }
    [JsonPropertyName("required")] public bool Required { get; set; }
}

// ===================== 界面统一视图模型 =====================

/// <summary>搜索结果列表项（模组 / 整合包 / 光影 / 资源包 / 地图共用）</summary>
public sealed class SearchResultItem
{
    public string Source { get; set; } = "";         // Modrinth / CurseForge
    public string Id { get; set; } = "";             // 项目 id 或 slug
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string? IconUrl { get; set; }
    public string Extra { get; set; } = "";          // 下载量等附加信息

    /// <summary>项目类型：mod / modpack / shader / resourcepack / datapack / world</summary>
    public string ProjectType { get; set; } = "";

    /// <summary>中文名（有映射时才有，没有就留空，列表会退回英文标题）</summary>
    public string ChineseName { get; set; } = "";

    public long Downloads { get; set; }

    /// <summary>已翻译成中文的类别 / 加载器标签</summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>列表主标题：有中文名时显示「中文名（英文名）」，两者相同就只显示一次</summary>
    public string DisplayTitle =>
        string.IsNullOrWhiteSpace(ChineseName) || string.Equals(ChineseName.Trim(), Title.Trim(), StringComparison.OrdinalIgnoreCase)
            ? Title
            : $"{ChineseName}（{Title}）";

    public string DownloadsText => Downloads switch
    {
        >= 100_000_000 => $"{Downloads / 100_000_000.0:F1} 亿次下载",
        >= 10_000 => $"{Downloads / 10_000.0:F0} 万次下载",
        >= 1_000 => $"{Downloads / 1_000.0:F0} 千次下载",
        _ => $"{Downloads} 次下载"
    };

    public string TagsLine => string.Join("   ", Tags);

    public string SummaryLine =>
        string.IsNullOrWhiteSpace(Description) ? Title : Description.Length > 140 ? Description[..140] + "…" : Description;
}

/// <summary>可下载的文件版本列表项</summary>
public sealed class DownloadItem
{
    public string Display { get; set; } = "";
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string? Sha1 { get; set; }
    public long Size { get; set; }
    /// <summary>远端文件 id（用于按 id 精确匹配下载直链）</summary>
    public string Id { get; set; } = "";

    /// <summary>这个版本声明的前置依赖（只有 Modrinth 有，CurseForge 为空）</summary>
    public List<ModDependency> Dependencies { get; set; } = new();
}

/// <summary>一条前置依赖：只留项目 id 与类型，标题 / 图标另外按 id 批量查</summary>
public sealed class ModDependency
{
    public string ProjectId { get; set; } = "";
    /// <summary>required / optional / incompatible / embedded</summary>
    public string Type { get; set; } = "";
}

/// <summary>实例 mods 目录里的一个模组文件</summary>
public sealed class ModFileItem
{
    public string FileName { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public string Display => (Enabled ? "" : "（已禁用）") + FileName;
}

/// <summary>加载器版本列表项</summary>
public sealed class LoaderVersionItem
{
    public string Version { get; set; } = "";
    public bool Stable { get; set; } = true;

    /// <summary>加载器自己标记的推荐版本（Forge 的 promos 里 {mc}-recommended，没有就取 -latest）。</summary>
    public bool Recommended { get; set; }

    public string Extra { get; set; } = "";

    public string Display
    {
        get
        {
            var text = Stable ? Version : $"{Version}（测试版）";
            return Recommended ? $"{text}（推荐）" : text;
        }
    }
}

/// <summary>高清修复 OptiFine 的一个版本（来自 BMCLAPI 的 /optifine/{mcversion} 列表）。</summary>
public sealed class OptiFineVersion
{
    public string McVersion { get; set; } = "";

    /// <summary>分支，正式版是 HD_U，预览版自己带系列号（HD_U_I6 这种）</summary>
    public string Type { get; set; } = "";

    /// <summary>补丁号：正式版 I5 / I6，预览版 pre1 / pre2 …</summary>
    public string Patch { get; set; } = "";

    public string FileName { get; set; } = "";

    /// <summary>OptiFine 自己标注的兼容 Forge（形如 `Forge 47.2.18`），没有就是空</summary>
    public string Forge { get; set; } = "";

    /// <summary>预览版补丁号统一以 pre 开头</summary>
    public bool IsPreview => Patch.StartsWith("pre", StringComparison.OrdinalIgnoreCase);

    /// <summary>OptiFine 有没有标注兼容的 Forge 版本。BMCLAPI 对不兼容的版本会给 `Forge N/A`（或干脆留空）。</summary>
    public bool HasForgeCompat =>
        !string.IsNullOrWhiteSpace(Forge) && !Forge.Contains("N/A", StringComparison.OrdinalIgnoreCase);

    public string Display
    {
        get
        {
            var text = IsPreview ? $"{Type}_{Patch}（预览版）" : $"{Type}_{Patch}";
            return string.IsNullOrWhiteSpace(Forge) ? text : $"{text}　{Forge}";
        }
    }
}
