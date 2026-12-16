using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>彗星皮肤站返回的一条皮肤记录（CSL v2 格式）</summary>
public sealed record CometSkinInfo(string DefaultSkin, string Slim, string Cape, string Model)
{
    /// <summary>按模型挑地址：细手臂优先 slim，其余用 default</summary>
    public string Pick() =>
        Model.Equals("slim", StringComparison.OrdinalIgnoreCase) && Slim.Length > 0 ? Slim : DefaultSkin;
}

/// <summary>
/// 彗星皮肤接口：GET /skinapi/{玩家名}.json（公开只读，不需要登录）。
/// code 4 = 该玩家还没绑皮肤，按约定静默回退，不弹窗。
/// </summary>
public static class CometSkinService
{
    /// <summary>
    /// 文档 v1.5：https 优先、http 回退；:8181 只在老服务端过渡期兜底。
    /// 材质地址由服务端按本次请求的协议生成，客户端原样用即可。
    /// </summary>
    private static readonly string[] Bases =
    {
        "https://www.cometos.top",
        "http://www.cometos.top",
        "http://www.cometos.top:8181"
    };

    private static readonly HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "CometWorldLauncher/" + AppInfo.Version);
        return client;
    }

    private static string CacheDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CometWorld", "cache", "skins");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>取某玩家名在彗星皮肤站的皮肤；没绑定 / 网络失败都返回 null（调用方回退）</summary>
    public static async Task<(SkinTexture? Texture, SkinSource Source, string Model)> GetTextureAsync(
        string playerName, CancellationToken token, bool forceRefresh = false, IProgress<string>? log = null)
    {
        if (!IsValidPlayerName(playerName)) return (null, SkinSource.None, "");

        var info = await LookupAsync(playerName, token, log);
        if (info == null) return (null, SkinSource.None, "");

        var url = info.Pick();
        if (url.Length == 0) return (null, SkinSource.None, info.Model);

        // URL 里的 ?v= 就是内容哈希，所以直接按 URL 缓存，换皮肤自然换文件名
        var path = Path.Combine(CacheDir, "comet-" + Hash(url)[..16] + ".png");

        if (!forceRefresh && File.Exists(path))
        {
            var cached = await SkinService.DecodeFileAsync(path, token);
            if (cached != null) return (cached, SkinSource.Cache, info.Model);
        }

        var bytes = await SkinService.TryDownloadAsync(url, token);
        if (bytes == null)
        {
            log?.Report("彗星皮肤：图片下载失败。");
            return (null, SkinSource.None, info.Model);
        }

        var texture = await SkinService.DecodeBytesAsync(bytes, token);
        if (texture == null)
        {
            log?.Report($"彗星皮肤：图片解码失败（{bytes.Length} 字节）。");
            return (null, SkinSource.None, info.Model);
        }

        try
        {
            await File.WriteAllBytesAsync(path, bytes, token);
            PruneCache();
        }
        catch
        {
            // 缓存写不进去不影响显示
        }

        log?.Report($"彗星皮肤：已加载 {texture.Width}×{texture.Height}（{info.Model}）。");
        return (texture, SkinSource.CometSkin, info.Model);
    }

    /// <summary>查询玩家名的皮肤记录（/skinapi/{name}.json）；没绑定返回 null</summary>
    public static Task<CometSkinInfo?> LookupAsync(string playerName, CancellationToken token,
                                                   IProgress<string>? log = null) =>
        LookupCoreAsync(playerName, useApi: false, token, log);

    /// <summary>等价写法：/api/skin_api.php?name=玩家名（返回格式与 /skinapi/ 完全一致）</summary>
    public static Task<CometSkinInfo?> LookupBySkinApiAsync(string playerName, CancellationToken token,
                                                            IProgress<string>? log = null) =>
        LookupCoreAsync(playerName, useApi: true, token, log);

    private static async Task<CometSkinInfo?> LookupCoreAsync(string playerName, bool useApi,
                                                              CancellationToken token, IProgress<string>? log)
    {
        if (!IsValidPlayerName(playerName)) return null;

        foreach (var baseUrl in Bases)
        {
            try
            {
                var url = useApi
                    ? $"{baseUrl}/api/skin_api.php?name={Uri.EscapeDataString(playerName)}"
                    : $"{baseUrl}/skinapi/{Uri.EscapeDataString(playerName)}.json";
                using var response = await Http.GetAsync(url, token);
                if (!response.IsSuccessStatusCode) continue;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var code = GetInt(doc.RootElement, "code");
                var message = GetString(doc.RootElement, "msg");

                // 服务端口径（client-api §5.2）：0 有皮肤 / 4 名字合法但没绑 / 1 名字不合法 / 99 服务端异常
                if (code == 4)
                {
                    log?.Report("彗星皮肤：该玩家还没有绑定皮肤。");
                    return null;
                }

                if (code == 1)
                {
                    // 名字不合法只可能是客户端传错了名字，打日志别静默吞掉
                    log?.Report($"彗星皮肤：玩家名被服务端判为不合法（{playerName}）{message}");
                    return null;
                }

                if (code == 99)
                {
                    log?.Report("彗星皮肤：服务端异常（99），换下一个地址重试。");
                    continue;
                }

                if (code != 0) continue;
                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    continue;

                var defaultSkin = "";
                var slim = "";
                if (data.TryGetProperty("skins", out var skins) && skins.ValueKind == JsonValueKind.Object)
                {
                    defaultSkin = GetString(skins, "default");
                    slim = GetString(skins, "slim");
                }

                return new CometSkinInfo(defaultSkin, slim, GetString(data, "cape"), GetString(data, "model"));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 这个地址不通就换下一个（官方皮肤接口本来也不需要，失败一律静默）
            }
        }

        return null;
    }

    /// <summary>
    /// UniSkinAPI 风格：/api/skin_api.php?name=玩家名&amp;format=unis。
    /// 返回 SKIN{url,model} 与 CAPE；没绑皮肤返回 null。
    /// </summary>
    public static async Task<CometUniSkin?> GetUniSkinAsync(string playerName, CancellationToken token,
                                                            IProgress<string>? log = null)
    {
        if (!IsValidPlayerName(playerName)) return null;

        foreach (var baseUrl in Bases)
        {
            try
            {
                var url = $"{baseUrl}/api/skin_api.php?name={Uri.EscapeDataString(playerName)}&format=unis";
                using var response = await Http.GetAsync(url, token);
                if (!response.IsSuccessStatusCode) continue;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var code = GetInt(doc.RootElement, "code");

                if (code == 99) continue;
                if (code != 0) return null;

                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    continue;

                var skinUrl = "";
                var model = "";
                if (data.TryGetProperty("SKIN", out var skin) && skin.ValueKind == JsonValueKind.Object)
                {
                    skinUrl = GetString(skin, "url");
                    model = GetString(skin, "model");
                }

                var capeUrl = "";
                if (data.TryGetProperty("CAPE", out var cape) && cape.ValueKind == JsonValueKind.Object)
                    capeUrl = GetString(cape, "url");

                return new CometUniSkin(skinUrl, model, capeUrl.Length > 0 ? capeUrl : null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 换下一个地址
            }
        }

        return null;
    }

    /// <summary>
    /// 皮肤广场：/api/skin.php?action=gallery（公开，不需要登录）。
    /// 列表项里的 url 是相对路径，这里已经拼成完整地址。
    /// </summary>
    public static async Task<(List<CometGalleryItem> Items, int Total)> GetGalleryAsync(
        string kind = "skin", int page = 1, int size = 24, string? keyword = null,
        CancellationToken token = default, IProgress<string>? log = null)
    {
        var items = new List<CometGalleryItem>();

        foreach (var baseUrl in Bases)
        {
            try
            {
                var query = $"kind={Uri.EscapeDataString(kind)}&page={page}&size={size}";
                if (!string.IsNullOrWhiteSpace(keyword)) query += "&kw=" + Uri.EscapeDataString(keyword);

                var url = $"{baseUrl}/api/skin.php?action=gallery&{query}";
                using var response = await Http.GetAsync(url, token);
                if (!response.IsSuccessStatusCode) continue;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var code = GetInt(doc.RootElement, "code");
                if (code == 99) continue;
                if (code != 0) return (items, 0);

                if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                    return (items, 0);

                var total = GetInt(data, "total");

                if (data.TryGetProperty("list", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        var relative = GetString(item, "url");
                        var fullUrl = relative.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? relative
                            : baseUrl.TrimEnd('/') + "/" + relative.TrimStart('/');

                        items.Add(new CometGalleryItem(
                            Id: GetInt(item, "id"),
                            Url: fullUrl,
                            Kind: GetString(item, "kind"),
                            Model: GetString(item, "model"),
                            Width: GetInt(item, "w"),
                            Height: GetInt(item, "h"),
                            Author: GetString(item, "author"),
                            At: GetString(item, "at")));
                    }
                }

                return (items, total);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 换下一个地址
            }
        }

        return (items, 0);
    }

    /// <summary>缓存只留最近 200 张（按写入时间），多出来的删掉</summary>
    private static void PruneCache()
    {
        const int keep = 200;

        try
        {
            var files = new DirectoryInfo(CacheDir).GetFiles("comet-*.png");
            if (files.Length <= keep) return;

            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(keep))
            {
                try { file.Delete(); } catch { /* 正被占用就下次再说 */ }
            }
        }
        catch
        {
            // 清缓存失败不影响这次显示
        }
    }

    /// <summary>玩家名规则：3–16 位字母 / 数字 / 下划线（与服务端 §5.2 一致，写错就查不到皮肤）</summary>
    public static bool IsValidPlayerName(string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName)) return false;

        var name = playerName.Trim();
        if (name.Length is < 3 or > 16) return false;
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
    }

    private static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";

    private static int GetInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.TryGetInt32(out var i) ? i : 0,
            JsonValueKind.String => int.TryParse(v.GetString(), out var s) ? s : 0,
            _ => 0
        };
    }
}

/// <summary>UniSkinAPI 风格的一条皮肤结果（SKIN.url / SKIN.model / CAPE.url）</summary>
public sealed record CometUniSkin(string SkinUrl, string Model, string? CapeUrl);

/// <summary>皮肤广场列表项（url 已拼成完整地址）</summary>
public sealed record CometGalleryItem(int Id, string Url, string Kind, string Model,
                                      int Width, int Height, string Author, string At);
