using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>外置登录成功后拿到的东西</summary>
public sealed record ExternalLoginResult(string AccessToken, string ClientToken, string Name, string Uuid);

/// <summary>Yggdrasil（authlib-injector）协议客户端：LittleSkin、红石皮肤站这类皮肤站都用这套接口</summary>
public static class YggdrasilService
{
    /// <summary>点一下就填进去的预置皮肤站</summary>
    public static readonly (string Name, string ApiRoot)[] Presets =
    {
        ("LittleSkin", "https://littleskin.cn/api/yggdrasil"),
        ("红石皮肤站", "https://mcskin.cn/api/yggdrasil")
    };

    private static readonly HttpClient Http = CreateHttp();

    /// <summary>API 元数据缓存：皮肤站地址 → 原始 JSON（prefetched 用，省得每次启动都请求）</summary>
    private static readonly Dictionary<string, string> MetadataCache = new(StringComparer.OrdinalIgnoreCase);

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "CometWorldLauncher/" + AppInfo.Version);
        return client;
    }

    /// <summary>把用户随手填的地址补成能用的 API 根：没协议就补 https，去掉末尾斜杠</summary>
    public static string Normalize(string input)
    {
        var url = (input ?? "").Trim().Trim('"');
        if (url.Length == 0) return "";

        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        return url.TrimEnd('/');
    }

    /// <summary>
    /// 解析 API 根地址：支持直接填完整的 /api/yggdrasil，也支持只填站点域名
    /// （靠 authlib-injector 的 ALI 响应头 X-Authlib-Injector-API-Location 自动补全）
    /// </summary>
    public static async Task<string> ResolveApiRootAsync(string input, CancellationToken token)
    {
        var url = Normalize(input);
        if (url.Length == 0) return "";

        if (url.Contains("/api/yggdrasil", StringComparison.OrdinalIgnoreCase)) return url;

        try
        {
            using var resp = await Http.GetAsync(url, token);
            if (resp.Headers.TryGetValues("X-Authlib-Injector-API-Location", out var values))
            {
                var location = values.FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(location))
                    return location.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? location.TrimEnd('/')
                        : url + "/" + location.Trim('/');
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 超时：当作没开 ALI，往下走默认规则
        }
        catch
        {
            // 网络不通 / 站点没有 ALI：交给下面的默认规则，真正登录失败时再报错
        }

        return url + "/api/yggdrasil";
    }

    /// <summary>登录（邮箱 / 用户名 + 密码），拿到 accessToken 与角色档案</summary>
    public static async Task<ExternalLoginResult> LoginAsync(string apiRoot, string account, string password,
                                                             CancellationToken token)
    {
        var clientToken = Guid.NewGuid().ToString("N");
        var body = JsonSerializer.Serialize(new
        {
            agent = new { name = "Minecraft", version = 1 },
            username = account,
            password,
            clientToken,
            requestUser = false
        });

        using var resp = await PostAsync(apiRoot + "/authserver/authenticate", body, token);
        var json = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(ExplainError(resp.StatusCode, json));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var accessToken = GetString(root, "accessToken");
        var tokenOut = GetString(root, "clientToken");
        if (tokenOut.Length == 0) tokenOut = clientToken;
        if (accessToken.Length == 0) throw new InvalidOperationException("皮肤站没有返回访问令牌，请稍后再试。");

        var (uuid, name) = ReadProfile(root);
        if (uuid.Length == 0) throw new InvalidOperationException("这个皮肤站账户还没有创建角色，请先去皮肤站网站建一个。");

        return new ExternalLoginResult(accessToken, tokenOut, name, uuid);
    }

    /// <summary>用 accessToken 续期，返回新的 accessToken（失败抛异常）</summary>
    public static async Task<(string AccessToken, string ClientToken)> RefreshAsync(
        string apiRoot, string accessToken, string clientToken, CancellationToken token)
    {
        var body = JsonSerializer.Serialize(new { accessToken, clientToken, requestUser = false });
        using var resp = await PostAsync(apiRoot + "/authserver/refresh", body, token);
        var json = await resp.Content.ReadAsStringAsync(token);

        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException(ExplainError(resp.StatusCode, json));

        using var doc = JsonDocument.Parse(json);
        var access = GetString(doc.RootElement, "accessToken");
        var client = GetString(doc.RootElement, "clientToken");
        if (access.Length == 0) throw new InvalidOperationException("续期失败：皮肤站没有返回新的访问令牌。");
        return (access, client.Length == 0 ? clientToken : client);
    }

    /// <summary>读取角色当前的名字（外置账户刷新资料用）；取不到返回空串</summary>
    public static async Task<string> GetProfileNameAsync(string apiRoot, string uuid, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(uuid)) return "";

        try
        {
            var url = $"{apiRoot}/sessionserver/session/minecraft/profile/{uuid.Replace("-", "")}";
            using var resp = await Http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode) return "";

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            return GetString(doc.RootElement, "name");
        }
        catch
        {
            // 读不到名字不影响令牌续期
            return "";
        }
    }

    /// <summary>令牌是否还有效（204 = 有效）</summary>
    public static async Task<bool> ValidateAsync(string apiRoot, string accessToken, string clientToken,
                                                 CancellationToken token)
    {
        try
        {
            var body = JsonSerializer.Serialize(new { accessToken, clientToken });
            using var resp = await PostAsync(apiRoot + "/authserver/validate", body, token);
            return resp.StatusCode == HttpStatusCode.NoContent || resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 取角色当前的皮肤图片地址。NoSkin=true 表示「皮肤站确实回话了，但这个角色没设置皮肤」，
    /// 和网络失败要区分开，界面上提示不一样。
    /// </summary>
    public static async Task<(string Url, bool NoSkin)> GetSkinUrlAsync(string apiRoot, string uuid,
                                                                        CancellationToken token,
                                                                        IProgress<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(uuid))
        {
            log?.Report("外置皮肤：账户没有 UUID，跳过。");
            return ("", false);
        }

        try
        {
            var url = $"{apiRoot}/sessionserver/session/minecraft/profile/{uuid.Replace("-", "")}";
            using var resp = await Http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode)
            {
                // 204 = 皮肤站查不到这个角色（UUID 对不上），也算「没皮肤」，别提示成网络错误
                var noSkin = resp.StatusCode == HttpStatusCode.NoContent;
                log?.Report(noSkin
                    ? "外置皮肤：皮肤站查不到这个角色。"
                    : $"外置皮肤：profile 接口返回 {(int)resp.StatusCode}（{url}）");
                return ("", noSkin);
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
            if (!doc.RootElement.TryGetProperty("properties", out var props)
                || props.ValueKind != JsonValueKind.Array)
            {
                log?.Report("外置皮肤：profile 里没有 properties。");
                return ("", true);
            }

            foreach (var prop in props.EnumerateArray())
            {
                if (!GetString(prop, "name").Equals("textures", StringComparison.OrdinalIgnoreCase)) continue;

                var raw = GetString(prop, "value");
                if (raw.Length == 0) continue;

                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(raw));
                using var textures = JsonDocument.Parse(decoded);
                if (!textures.RootElement.TryGetProperty("textures", out var texturesNode))
                {
                    log?.Report("外置皮肤：textures 解出来没有 textures 节点。");
                    return ("", true);
                }
                if (!texturesNode.TryGetProperty("SKIN", out var skin))
                {
                    log?.Report("外置皮肤：这个角色在皮肤站没有设置皮肤。");
                    return ("", true);
                }

                var skinUrl = GetString(skin, "url");
                if (skinUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    skinUrl = "https://" + skinUrl[7..];

                log?.Report("外置皮肤地址：" + skinUrl);
                return (skinUrl, false);
            }

            log?.Report("外置皮肤：profile 里没有 textures 属性。");
            return ("", true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 皮肤取不到就退回默认，不影响登录
            log?.Report("外置皮肤：取皮肤地址失败（" + ex.Message + "）");
            return ("", false);
        }
    }

    /// <summary>API 元数据原文（XML/JSON），游戏启动时通过 prefetched 参数直接喂给 authlib-injector</summary>
    public static async Task<string> GetMetadataAsync(string apiRoot, CancellationToken token)
    {
        if (MetadataCache.TryGetValue(apiRoot, out var cached)) return cached;

        var json = await Http.GetStringAsync(apiRoot, token);
        MetadataCache[apiRoot] = json;
        return json;
    }

    /// <summary>base64 的 API 元数据，作为 -Dauthlibinjector.yggdrasil.prefetched 的值</summary>
    public static async Task<string> GetPrefetchedAsync(string apiRoot, CancellationToken token)
    {
        try
        {
            var json = await GetMetadataAsync(apiRoot, token);
            return json.Length == 0 ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        }
        catch
        {
            return "";     // 拿不到就让 authlib-injector 自己联网取
        }
    }

    /// <summary>角色档案里的 id / name（selectedProfile 优先，没有就取第一个可用角色）</summary>
    private static (string Uuid, string Name) ReadProfile(JsonElement root)
    {
        if (root.TryGetProperty("selectedProfile", out var selected) && selected.ValueKind == JsonValueKind.Object)
        {
            var id = GetString(selected, "id");
            if (id.Length > 0) return (FormatUuid(id), GetString(selected, "name"));
        }

        if (root.TryGetProperty("availableProfiles", out var profiles)
            && profiles.ValueKind == JsonValueKind.Array
            && profiles.GetArrayLength() > 0)
        {
            var first = profiles[0];
            var id = GetString(first, "id");
            if (id.Length > 0) return (FormatUuid(id), GetString(first, "name"));
        }

        return ("", "");
    }

    /// <summary>32 位十六进制 → 带连字符的标准 UUID</summary>
    private static string FormatUuid(string id)
    {
        var hex = id.Replace("-", "").Trim();
        if (hex.Length != 32) return id;
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }

    private static async Task<HttpResponseMessage> PostAsync(string url, string json, CancellationToken token)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await Http.PostAsync(url, content, token);
    }

    private static string ExplainError(HttpStatusCode code, string body)
    {
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            detail = GetString(doc.RootElement, "errorMessage");
            if (detail.Length == 0) detail = GetString(doc.RootElement, "error");
        }
        catch
        {
            // body 不是 JSON，忽略
        }

        if (code is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return "登录被拒绝：邮箱 / 用户名或密码不对。" + (detail.Length > 0 ? $"\n（{detail}）" : "");

        if (code == HttpStatusCode.TooManyRequests)
            return "请求太频繁，皮肤站限流了，过一会儿再试。";

        return $"皮肤站返回 {(int)code} {code}。" + (detail.Length > 0 ? $"\n{detail}" : "");
    }

    private static string GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
