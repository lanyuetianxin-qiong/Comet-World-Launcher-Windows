using System.Net.Http.Json;
using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>Modrinth 开放 API：搜索模组 / 整合包、列出版本、取得下载直链</summary>
public class ModrinthService
{
    private const string Base = "https://api.modrinth.com/v2";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    static ModrinthService() =>
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");

    /// <summary>搜索 / 版本列表的 GET，失败自动重试</summary>
    private static async Task<T> GetJsonAsync<T>(string url, CancellationToken ct) where T : class, new()
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await Http.GetFromJsonAsync<T>(url, Json, ct) ?? new T();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < 2) await Task.Delay(400 * (attempt + 1), ct);
            }
        }
        throw last!;
    }

    /// <summary>图标地址：配了自定义模组镜像就一起改写（只换 Modrinth 自己的 CDN。</summary>
    private static string IconUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;

        var mirror = DownloadMirror.CustomModMirror;
        if (!string.IsNullOrWhiteSpace(mirror)
            && url.StartsWith(DownloadMirror.ModrinthCdnRoot, StringComparison.OrdinalIgnoreCase))
        {
            return mirror.TrimEnd('/') + url.Substring(DownloadMirror.ModrinthCdnRoot.Length);
        }
        return url;
    }

    /// <summary>搜索模组或整合包</summary>
    public async Task<List<SearchResultItem>> SearchAsync(string query, string projectType = "mod",
        int limit = 20, CancellationToken ct = default) =>
        (await SearchPageAsync(query, projectType, limit: limit, ct: ct)).Items;

    /// <summary>带筛选 / 排序 / 分页的搜索。</summary>
    public async Task<ModrinthSearchPage> SearchPageAsync(string query, string projectType = "mod",
        string? gameVersion = null, string? loader = null, string? category = null,
        string index = "relevance", int offset = 0, int limit = 20, CancellationToken ct = default)
    {
        var facets = new List<List<string>> { new() { $"project_type:{projectType}" } };

        if (!string.IsNullOrWhiteSpace(gameVersion))
            facets.Add(new List<string> { $"versions:{gameVersion}" });

        // 加载器和内容类别是「且」的关系，分两组；同组内多个值才是「或」
        if (!string.IsNullOrWhiteSpace(loader))
            facets.Add(new List<string> { $"categories:{loader}" });

        if (!string.IsNullOrWhiteSpace(category) && category != "all")
            facets.Add(new List<string> { $"categories:{category}" });

        var facetJson = System.Text.Json.JsonSerializer.Serialize(facets);

        var url = $"{Base}/search?query={Uri.EscapeDataString(query ?? "")}" +
                  $"&facets={Uri.EscapeDataString(facetJson)}" +
                  $"&index={index}&offset={offset}&limit={limit}";

        var resp = await GetJsonAsync<ModrinthSearchResponse>(url, ct);

        var page = new ModrinthSearchPage
        {
            TotalHits = resp.TotalHits,
            Offset = offset,
            Limit = limit
        };

        foreach (var h in resp.Hits)
        {
            page.Items.Add(new SearchResultItem
            {
                Source = "Modrinth",
                Id = h.IdOrSlug,
                Slug = h.Slug,
                Title = h.Title,
                Description = h.Description,
                IconUrl = IconUrl(h.IconUrl ?? ""),
                ProjectType = h.ProjectType,
                Downloads = h.Downloads,
                ChineseName = ModChineseNames.ChineseOf(h.Slug, h.Title),
                Extra = $"{h.Downloads / 1000}k 下载",
                Tags = BuildTags(h.Categories)
            });
        }

        return page;
    }

    private static readonly HashSet<string> LoaderTags =
        new(StringComparer.OrdinalIgnoreCase) { "fabric", "quilt", "forge", "neoforge", "liteloader", "rift" };

    /// <summary>类别标签翻中文，加载器标签排在后面（列表里像「优化  Fabric  NeoForge」）</summary>
    private static List<string> BuildTags(List<string>? raw)
    {
        var list = new List<string>();
        if (raw == null) return list;

        foreach (var tag in raw.Where(t => !LoaderTags.Contains(t)))
            Add(ModChineseNames.TagLabel(tag));
        foreach (var tag in raw.Where(t => LoaderTags.Contains(t)))
            Add(ModChineseNames.TagLabel(tag));

        return list.Count > 6 ? list.GetRange(0, 6) : list;

        void Add(string label)
        {
            if (!string.IsNullOrWhiteSpace(label) && !list.Contains(label)) list.Add(label);
        }
    }

    /// <summary>列出某个项目的全部版本（可游戏版本 / 加载器过滤）</summary>
    public async Task<List<DownloadItem>> GetVersionsAsync(string idOrSlug, string? mcVersion = null,
        string? loader = null, CancellationToken ct = default)
    {
        var url = $"{Base}/project/{idOrSlug}/version";
        var filters = new List<string>();
        if (!string.IsNullOrWhiteSpace(mcVersion))
            filters.Add($"game_versions=[\"{mcVersion}\"]");
        if (!string.IsNullOrWhiteSpace(loader))
        {
            // Quilt 兼容 Fabric 模组，按 quilt 标签筛选时一并匹配 fabric
            var tags = LoaderCompat.TagsFor(loader);
            filters.Add("loaders=[" + string.Join(",", tags.Select(t => $"\"{t}\"")) + "]");
        }
        if (filters.Count > 0) url += "?" + string.Join("&", filters);

        var versions = await GetJsonAsync<List<ModrinthVersion>>(url, ct);

        var items = new List<DownloadItem>();
        foreach (var v in versions)
        {
            var file = v.Files.FirstOrDefault(f => f.Primary) ?? v.Files.FirstOrDefault();
            if (file == null) continue;

            var gv = v.GameVersions is { Count: > 0 } ? string.Join(" / ", v.GameVersions.Take(4)) : "";
            var ld = v.Loaders is { Count: > 0 } ? string.Join(" / ", v.Loaders) : "";

            items.Add(new DownloadItem
            {
                Display = $"{(string.IsNullOrWhiteSpace(v.VersionNumber) ? v.Name : v.VersionNumber)}　{gv}　{ld}".Trim(),
                Url = file.Url,
                FileName = FileDownloader.SanitizeFileName(file.Filename),
                Sha1 = file.Sha1,
                Size = file.Size,
                Id = v.Id,
                Dependencies = BuildDependencies(v.Dependencies)
            });
        }
        return items;
    }

    /// <summary>整理版本依赖：只留能跳转（有 project_id）且是必需 / 可选的，同一项目按「必需」算</summary>
    private static List<ModDependency> BuildDependencies(List<ModrinthDependency>? raw)
    {
        var list = new List<ModDependency>();
        if (raw == null) return list;

        foreach (var d in raw)
        {
            if (string.IsNullOrWhiteSpace(d.ProjectId)) continue;   // 只给了文件名，点了也没地方跳
            if (d.DependencyType is not ("required" or "optional")) continue;

            var exist = list.FirstOrDefault(x => x.ProjectId == d.ProjectId);
            if (exist == null) list.Add(new ModDependency { ProjectId = d.ProjectId, Type = d.DependencyType });
            else if (d.DependencyType == "required") exist.Type = "required";
        }

        return list;
    }

    // 前置依赖面板来回切版本会反复查同一批项目，命中缓存就不用再等一次网络往返
    private static readonly Dictionary<string, SearchResultItem> ProjectCache = new();
    private const int ProjectCacheLimit = 200;

    /// <summary>按项目 id 批量取项目信息（前置依赖的标题 / 图标 / 简介），带一层会话缓存</summary>
    public async Task<List<SearchResultItem>> GetProjectsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var result = new List<SearchResultItem>();
        if (ids.Count == 0) return result;

        var missing = new List<string>();
        lock (ProjectCache)
        {
            foreach (var id in ids)
                if (!ProjectCache.ContainsKey(id) && !missing.Contains(id)) missing.Add(id);
        }

        if (missing.Count > 0)
        {
            var url = $"{Base}/projects?ids={Uri.EscapeDataString(JsonSerializer.Serialize(missing))}";
            var projects = await GetJsonAsync<List<ModrinthProject>>(url, ct);

            lock (ProjectCache)
            {
                if (ProjectCache.Count >= ProjectCacheLimit) ProjectCache.Clear();

                foreach (var p in projects)
                {
                    ProjectCache[p.ProjectId] = new SearchResultItem
                    {
                        Source = "Modrinth",
                        Id = p.ProjectId,      // 用项目 id 做键：依赖里给的也是 project_id
                        Slug = p.Slug,
                        Title = p.Title,
                        Description = p.Description,
                        IconUrl = IconUrl(p.IconUrl ?? ""),
                        ProjectType = p.ProjectType,
                        Downloads = p.Downloads,
                        ChineseName = ModChineseNames.ChineseOf(p.Slug, p.Title),
                        Extra = $"{p.Downloads / 1000}k 下载",
                        Tags = BuildTags(p.Categories)
                    };
                }
            }
        }

        lock (ProjectCache)
        {
            foreach (var id in ids)
                if (ProjectCache.TryGetValue(id, out var hit) && !result.Contains(hit)) result.Add(hit);
        }

        return result;
    }

    /// <summary>取整合包主文件（第一个版本的主文件）</summary>
    public async Task<DownloadItem?> GetLatestPackAsync(string idOrSlug, CancellationToken ct = default)
    {
        var list = await GetVersionsAsync(idOrSlug, null, null, ct);
        return list.Count > 0 ? list[0] : null;
    }
}

/// <summary>一页搜索结果（带总数，页面上算得出「1 / 1553」）</summary>
public sealed class ModrinthSearchPage
{
    public List<SearchResultItem> Items { get; set; } = new();
    public int TotalHits { get; set; }
    public int Offset { get; set; }
    public int Limit { get; set; } = 20;

    public int PageCount => Limit <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(TotalHits / (double)Limit));
    public int PageIndex => Limit <= 0 ? 1 : Offset / Limit + 1;
}
