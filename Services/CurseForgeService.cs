using System.Net.Http.Json;
using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>CurseForge 模组服务：有 API Key 时走官方接口，无 Key 时走 cfwidget 免 Key 通道。</summary>
public class CurseForgeService
{
    private const string OfficialBase = "https://api.curseforge.com/v1";
    private const string WidgetBase = "https://api.cfwidget.com";
    private const int GameId = 432;          // Minecraft
    private const int ModClassId = 6;        // Mods
    private const int ModpackClassId = 4471; // Modpacks

    /// <summary>CurseForge 的「世界/地图」分类，地图下载用得到</summary>
    public const int WorldClassId = 17;

    private readonly AppSettings _settings;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HttpClient WidgetHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    static CurseForgeService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");
        WidgetHttp.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");
    }

    public CurseForgeService(AppSettings settings) => _settings = settings;

    /// <summary>是否有可用的 API Key（两个 Key 都空才退回 cfwidget）</summary>
    public bool HasKey => !string.IsNullOrWhiteSpace(_settings.EffectiveCurseForgeApiKey);

    private static void EnsureKey(HttpClient client, string key)
    {
        client.DefaultRequestHeaders.Remove("x-api-key");
        client.DefaultRequestHeaders.Add("x-api-key", key);
    }

    /// <summary>关键词搜索（需要 API Key）；classId 不传就按 modpack 开关选模组 / 整合包</summary>
    public async Task<List<SearchResultItem>> SearchAsync(string query, bool modpack = false,
        int pageSize = 20, int? classId = null, CancellationToken ct = default)
    {
        if (!HasKey)
            throw new InvalidOperationException("CurseForge 搜索需要 API Key，请在设置页填写后再试。");

        EnsureKey(Http, _settings.EffectiveCurseForgeApiKey);
        classId ??= modpack ? ModpackClassId : ModClassId;
        var url = $"{OfficialBase}/mods/search?gameId={GameId}&classId={classId}" +
                  $"&searchFilter={Uri.EscapeDataString(query)}&pageSize={pageSize}";

        CfResponse<List<CfMod>>? resp;
        try
        {
            resp = await Http.GetFromJsonAsync<CfResponse<List<CfMod>>>(url, Json, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            // /mods/search 的鉴权比其它接口严格，需要带 API Key
            throw new InvalidOperationException(
                "CurseForge 拒绝了这把 API Key（403）。可以到 console.curseforge.com 重新生成一把填进设置页，" +
                "或者把顶部下载源切成 Modrinth。");
        }

        var data = resp?.Data ?? new List<CfMod>();

        var type = classId == ModpackClassId ? "modpack" : classId == WorldClassId ? "map" : "mod";

        return data.Select(m => new SearchResultItem
        {
            Source = "CurseForge",
            Id = m.Id.ToString(),
            Slug = m.Slug,
            Title = m.Name,
            Description = m.Summary,
            IconUrl = m.Logo?.Url,
            ProjectType = type,
            Downloads = m.DownloadCount,
            ChineseName = ModChineseNames.ChineseOf(m.Slug, m.Name),
            Extra = $"{m.DownloadCount / 1000}k 下载"
        }).ToList();
    }

    /// <summary>取某个项目某个文件的下载直链（官方优先，免 Key 通道按文件 id 匹配）</summary>
    public async Task<string?> GetFileDownloadUrlAsync(int projectId, int fileId, CancellationToken ct = default)
    {
        if (HasKey)
            return await GetDownloadUrlAsync(projectId.ToString(), fileId, ct);

        try
        {
            var files = await GetFilesWidgetAsync(projectId.ToString(), ct);
            var hit = files.FirstOrDefault(f => f.Id == fileId.ToString());
            return hit?.Url ?? files.FirstOrDefault()?.Url;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>列出项目的可下载文件。给了 gameVersion / loader 就只留匹配的</summary>
    public async Task<List<DownloadItem>> GetFilesAsync(string projectId, string? gameVersion = null,
        string? loader = null, CancellationToken ct = default)
    {
        if (HasKey) return await GetFilesOfficialAsync(projectId, gameVersion, loader, ct);
        return await GetFilesWidgetAsync(projectId, ct);
    }

    private static readonly string[] LoaderTags = { "forge", "fabric", "neoforge", "quilt", "liteloader", "rift" };

    /// <summary>文件的 gameVersions 里同时混着 MC 版本号和加载器名</summary>
    private static bool FileMatches(CfFile f, string? gameVersion, string? loader)
    {
        var tags = f.GameVersions ?? new List<string>();
        if (tags.Count == 0) return true;      // 没标信息的别一棍子打死

        if (!string.IsNullOrWhiteSpace(gameVersion) &&
            !tags.Any(t => string.Equals(t, gameVersion, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (!string.IsNullOrWhiteSpace(loader))
        {
            // 同上：Quilt 能跑 Fabric 模组，兼容的标签都算匹配
            var compatible = LoaderCompat.TagsFor(loader);
            var hasLoaderTag = tags.Any(t => LoaderTags.Contains(t.ToLowerInvariant()));
            if (hasLoaderTag && !tags.Any(t => compatible.Contains(t.ToLowerInvariant())))
                return false;
        }
        return true;
    }

    private async Task<List<DownloadItem>> GetFilesOfficialAsync(string projectId, string? gameVersion,
        string? loader, CancellationToken ct)
    {
        EnsureKey(Http, _settings.EffectiveCurseForgeApiKey);
        var url = $"{OfficialBase}/mods/{projectId}/files?pageSize=50";
        var resp = await Http.GetFromJsonAsync<CfResponse<List<CfFile>>>(url, Json, ct);
        var files = (resp?.Data ?? new List<CfFile>())
            .Where(f => FileMatches(f, gameVersion, loader))
            .ToList();

        var items = new List<DownloadItem>();
        foreach (var f in files)
        {
            var download = f.DownloadUrl;
            if (string.IsNullOrWhiteSpace(download))
                download = await GetDownloadUrlAsync(projectId, f.Id, ct);
            if (string.IsNullOrWhiteSpace(download))
                download = BuildCdnUrl(f.Id, f.FileName);   // 官方不给直链就按 CDN 规则拼
            if (string.IsNullOrWhiteSpace(download)) continue;

            var gv = f.GameVersions is { Count: > 0 } ? string.Join(" / ", f.GameVersions.Take(4)) : "";
            items.Add(new DownloadItem
            {
                Display = $"{f.DisplayName}　{gv}".Trim(),
                Url = download,
                FileName = FileDownloader.SanitizeFileName(f.FileName),
                Sha1 = null,
                Id = f.Id.ToString()
            });
        }
        return items;
    }

    /// <summary>CurseForge 媒体 CDN 的公开路径规则（社区通用）。</summary>
    private static string BuildCdnUrl(int fileId, string fileName)
    {
        var raw = System.IO.Path.GetFileName(fileName ?? "");
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return $"https://mediafilez.forgecdn.net/files/{fileId / 1000}/{(fileId % 1000):D3}/{Uri.EscapeDataString(raw)}";
    }

    private async Task<string?> GetDownloadUrlAsync(string projectId, int fileId, CancellationToken ct)
    {
        try
        {
            EnsureKey(Http, _settings.EffectiveCurseForgeApiKey);
            var url = $"{OfficialBase}/mods/{projectId}/files/{fileId}/download-url";
            var resp = await Http.GetFromJsonAsync<CfResponse<string>>(url, Json, ct);
            return resp?.Data;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>cfwidget 免 Key 通道：按项目 id / slug 取文件列表</summary>
    private async Task<List<DownloadItem>> GetFilesWidgetAsync(string projectId, CancellationToken ct)
    {
        foreach (var url in new[]
        {
            $"{WidgetBase}/minecraft/mc-mods/{projectId}",
            $"{WidgetBase}/minecraft/{projectId}"
        })
        {
            try
            {
                var mod = await WidgetHttp.GetFromJsonAsync<CfWidgetMod>(url, Json, ct);
                if (mod?.Files is not { Count: > 0 }) continue;

                var items = new List<DownloadItem>();
                foreach (var f in mod.Files)
                {
                    var download = f.Download;
                    if (string.IsNullOrWhiteSpace(download))
                    {
                        var name = f.Filename ?? f.Name;
                        if (string.IsNullOrWhiteSpace(name) || f.Id <= 0) continue;
                        download = $"https://mediafilez.forgecdn.net/files/{f.Id % 1000}/{f.Id / 1000}/{name}";
                    }

                    var gv = f.Versions is { Count: > 0 } ? string.Join(" / ", f.Versions.Take(4)) : "";
                    items.Add(new DownloadItem
                    {
                        Display = $"{f.Name}　{gv}".Trim(),
                        Url = download,
                        FileName = FileDownloader.SanitizeFileName(f.Filename ?? f.Name),
                        Sha1 = null,
                        Id = f.Id.ToString()
                    });
                }
                if (items.Count > 0) return items;
            }
            catch
            {
                // 换下一个地址继续尝试
            }
        }
        throw new InvalidOperationException("免 Key 通道未能取到该项目的文件，请在设置页填写 CurseForge API Key 后重试。");
    }
}
