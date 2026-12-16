using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>微软账号登录：OAuth2 设备码流程 → Xbox Live → XSTS → Minecraft 服务</summary>
public static class MicrosoftAuth
{
    private const string AuthorizeEndpoint =
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
    private const string DeviceCodeEndpoint =
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode";
    private const string TokenEndpoint =
        "https://login.microsoftonline.com/consumers/oauth2/v2.0/token";
    private const string XboxAuthEndpoint = "https://user.auth.xboxlive.com/user/authenticate";
    private const string XstsEndpoint = "https://xsts.auth.xboxlive.com/xsts/authorize";
    private const string MinecraftLoginEndpoint =
        "https://api.minecraftservices.com/authentication/login_with_xbox";
    private const string MinecraftProfileEndpoint = "https://api.minecraftservices.com/minecraft/profile";
    private const string MinecraftEntitlementEndpoint = "https://api.minecraftservices.com/entitlements/mcstore";
    private const string Scope = "XboxLive.signin offline_access";

    private static HttpClient Http = CreateHttp();

    private static HttpClient CreateHttp()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>登录请求沿用设置页配置的 HTTP 代理</summary>
    public static void ConfigureProxy(string? proxy)
    {
        var text = proxy?.Trim() ?? "";
        Uri? uri = null;
        if (text.Length > 0)
        {
            if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
            Uri.TryCreate(text, UriKind.Absolute, out uri);
        }

        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        if (uri != null) handler.Proxy = new System.Net.WebProxy(uri);

        Http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>把异常链拼成一行，包含内层异常信息</summary>
    public static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e != null && parts.Count < 4; e = e.InnerException)
            parts.Add(e.GetType().Name + ": " + e.Message);
        return string.Join(" ← ", parts);
    }

    /// <summary>浏览器登录使用的回环重定向地址（必须和 Azure 应用注册里填的一致）</summary>
    public static string BuildRedirectUri(int port) => $"http://localhost:{port}/auth";

    /// <summary>表单 POST + 重试（最多 3 次）</summary>
    private static async Task<HttpResponseMessage> PostFormAsync(
        string url, Dictionary<string, string> form, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var body = new FormUrlEncodedContent(form);
                return await Http.PostAsync(url, body, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
            {
                last = ex;
                if (attempt < 3)
                    await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct);
            }
        }

        throw new InvalidOperationException(
            "连不上微软登录服务器（" + Describe(last!) + "）。\n" +
            "多数是网络/代理问题：浏览器如果挂着代理插件，启动器这边是直连的——" +
            "请在设置页把 HTTP 代理填成同一个地址（或清空代理）后再试。");
    }

    /// <summary>浏览器交互式登录：打开系统浏览器 → 用户在网页里登录并授权 → 本地回环接收授权码 → 换取令牌。</summary>
    public static async Task<(string AccessToken, string RefreshToken)> LoginWithBrowserAsync(
        string clientId, int port, Func<string, Task> openBrowser,
        IProgress<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("未填写微软登录 Client ID，请先在账户页填写。");
        if (port is < 1 or > 65535) port = 17342;

        var redirect = BuildRedirectUri(port);
        var state = Guid.NewGuid().ToString("N");
        var verifier = NewCodeVerifier();
        var challenge = ComputeS256(verifier);

        var listener = new System.Net.HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/auth/");
        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"无法在本机 {port} 端口等待浏览器回调：{ex.Message}\n请换一个回环端口，或改用设备码登录。");
        }

        try
        {
            var url = $"{AuthorizeEndpoint}?client_id={Uri.EscapeDataString(clientId)}" +
                      $"&response_type=code&redirect_uri={Uri.EscapeDataString(redirect)}" +
                      $"&scope={Uri.EscapeDataString(Scope)}&state={state}" +
                      $"&code_challenge={challenge}&code_challenge_method=S256" +
                      "&prompt=select_account";

            log?.Report("正在打开浏览器，请在网页中登录微软账号并完成授权…");
            await openBrowser(url);

            var callback = listener.GetContextAsync();
            // 授权页被拒时不会回调本地端口，只等超时
            var timeout = Task.Delay(TimeSpan.FromMinutes(2), ct);
            if (await Task.WhenAny(callback, timeout) == timeout)
                throw new OperationCanceledException(
                    "等待浏览器授权超时：浏览器没能完成授权（常见原因是默认浏览器连不上 login.microsoftonline.com，" +
                    "比如开了 DNS-over-HTTPS、手动代理或代理插件）。请确认 " + redirect +
                    " 已登记为应用的重定向 URI，并检查浏览器网络；也可以改用设备码登录。");

            var ctx = await callback;
            var query = ctx.Request.QueryString;
            var code = query["code"] ?? "";
            var back = query["state"] ?? "";
            var error = query["error_description"] ?? query["error"] ?? "";

            WriteBrowserPage(ctx, string.IsNullOrEmpty(code) == false, error);

            if (string.IsNullOrEmpty(code))
                throw new InvalidOperationException("浏览器授权未完成：" + FriendlyAuthError(error));
            if (back != state)
                throw new InvalidOperationException("回调校验失败（state 不匹配），已中止登录。");

            log?.Report("已收到授权，正在换取令牌…");
            return await ExchangeCodeAsync(code, clientId, redirect, verifier, ct);
        }
        finally
        {
            try { listener.Stop(); listener.Close(); } catch { /* 忽略停止异常 */ }
        }
    }

    /// <summary>用授权码换取令牌（PKCE，公共客户端不需要 client_secret）</summary>
    private static async Task<(string AccessToken, string RefreshToken)> ExchangeCodeAsync(
        string code, string clientId, string redirectUri, string verifier, CancellationToken ct)
    {
        var resp = await PostFormAsync(TokenEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
            ["scope"] = Scope
        }, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("换取令牌失败：" + FriendlyAuthError(ExtractError(text)));

        using var doc = JsonDocument.Parse(text);
        var access = GetStr(doc.RootElement, "access_token");
        var refresh = GetStr(doc.RootElement, "refresh_token");
        if (string.IsNullOrEmpty(access))
            throw new InvalidOperationException("微软返回的令牌为空。");
        return (access, refresh);
    }

    private static string NewCodeVerifier()
    {
        var bytes = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return ToBase64Url(bytes);
    }

    private static string ComputeS256(string verifier)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return ToBase64Url(sha.ComputeHash(System.Text.Encoding.ASCII.GetBytes(verifier)));
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>回调页 logo：小尺寸 PNG 内联成 data URI</summary>
    private static string? _logoDataUri;

    private static string LogoDataUri()
    {
        if (_logoDataUri != null) return _logoDataUri;
        try
        {
            var bytes = AssetPack.Bytes("logo-oauth.png");
            _logoDataUri = bytes is { Length: > 0 }
                ? "data:image/png;base64," + Convert.ToBase64String(bytes)
                : "";
        }
        catch
        {
            _logoDataUri = "";
        }
        return _logoDataUri;
    }

    private static string HtmlEscape(string s) => s
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>浏览器里那页“授权完成”提示。整页自己生成，不依赖任何外部资源。</summary>
    private static void WriteBrowserPage(System.Net.HttpListenerContext ctx, bool ok, string detail)
    {
        var accent = ok ? "#6FE3B0" : "#FF7B7B";
        var title = ok ? "微软账号登录完成" : "微软账号登录未完成";
        var logo = LogoDataUri();

        var body = ok
            ? "<p class=\"thanks\">感谢您的使用</p>"
              + "<p class=\"line\">接下来，请尽情享受您的游戏旅程。</p>"
              + "<p class=\"foot\">现在可以关闭这个页面了</p>"
            : "<p class=\"line\">" + HtmlEscape(string.IsNullOrWhiteSpace(detail)
                  ? "授权没有完成，微软那边没有给出具体原因。"
                  : "授权没有完成：" + detail) + "</p>"
              + "<p class=\"foot\">请回到启动器重试，或改用设备码登录</p>";

        var mark = logo.Length == 0 ? "" : $"<img class=\"logo\" src=\"{logo}\" alt=\"Comet World\" />";

        var html = $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>Comet World Launcher</title>
<style>
  * { box-sizing: border-box; }
  html, body { height: 100%; }
  body {
    margin: 0;
    display: flex;
    align-items: center;
    justify-content: center;
    padding: 28px;
    background: radial-gradient(1200px 600px at 50% -10%, #16233A 0%, #0A0F18 55%, #05070C 100%);
    color: #E8EFF7;
    font-family: "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", sans-serif;
    -webkit-font-smoothing: antialiased;
  }
  .card {
    width: 100%;
    max-width: 460px;
    padding: 46px 40px 34px;
    text-align: center;
    border: 1px solid rgba(255,255,255,.09);
    border-radius: 20px;
    background: linear-gradient(180deg, rgba(22,32,48,.92) 0%, rgba(10,15,24,.94) 100%);
    box-shadow: 0 24px 70px rgba(0,0,0,.55);
  }
  .logo { width: 74px; height: auto; display: block; margin: 0 auto 16px; filter: drop-shadow(0 6px 18px rgba(90,160,255,.35)); }
  .brand { font-size: 12.5px; letter-spacing: .22em; text-transform: uppercase; color: #93A9C2; }
  .rule { height: 1px; margin: 22px 0 24px; background: linear-gradient(90deg, transparent, rgba(255,255,255,.18), transparent); }
  h1 { margin: 0 0 16px; font-size: 20px; font-weight: 600; letter-spacing: .04em; color: {{accent}}; }
  p { margin: 0 0 10px; line-height: 1.8; }
  .thanks { font-size: 14.5px; color: #DCE7F2; }
  .line { font-size: 13.5px; color: #9CADC1; }
  .foot { margin: 26px 0 0; padding-top: 18px; font-size: 12.5px; color: #6E7F94; border-top: 1px solid rgba(255,255,255,.07); }
</style>
</head>
<body>
  <main class="card">
    {{mark}}
    <div class="brand">Comet World Launcher</div>
    <div class="rule"></div>
    <h1>{{title}}</h1>
    {{body}}
  </main>
</body>
</html>
""";

        var buf = System.Text.Encoding.UTF8.GetBytes(html);

        try
        {
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = buf.Length;
            ctx.Response.OutputStream.Write(buf, 0, buf.Length);
            ctx.Response.OutputStream.Close();
        }
        catch
        {
            // 浏览器已关闭时忽略
        }
    }

    /// <summary>设备码登录第一步：拿到用户需要输入的代码与验证网址</summary>
    public static async Task<DeviceCodeInfo> RequestDeviceCodeAsync(
        string clientId, IProgress<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("未填写微软登录 Client ID，请先在设置页填写。");

        var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["scope"] = Scope
        });

        var resp = await Http.PostAsync(DeviceCodeEndpoint, body, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("申请设备码失败：" + FriendlyAuthError(ExtractError(text)));

        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        var info = new DeviceCodeInfo
        {
            DeviceCode = GetStr(root, "device_code"),
            UserCode = GetStr(root, "user_code"),
            VerificationUri = GetStr(root, "verification_uri"),
            ExpiresIn = GetInt(root, "expires_in", 900),
            Interval = GetInt(root, "interval", 5)
        };

        if (string.IsNullOrEmpty(info.DeviceCode) || string.IsNullOrEmpty(info.UserCode))
            throw new InvalidOperationException("设备码返回内容不完整。");

        log?.Report($"已获取设备码 {info.UserCode}，请在 {info.VerificationUri} 完成授权。");
        return info;
    }

    /// <summary>设备码入口页</summary>
    private static readonly (string ProbeUrl, string Template)[] EntryPoints =
    {
        ("https://www.microsoft.com/link", "https://www.microsoft.com/link?otc={0}"),
        ("https://login.live.com/oauth20_remoteconnect.srf", "https://login.live.com/oauth20_remoteconnect.srf"),
        // 备用授权端点：AAD 授权点
        ("https://login.microsoftonline.com/consumers/oauth2/deviceauth",
            "https://login.microsoftonline.com/consumers/oauth2/deviceauth?otc={0}")
    };

    public static async Task<string> PickVerificationUrlAsync(DeviceCodeInfo info, CancellationToken ct)
    {
        var code = Uri.EscapeDataString(info.UserCode);

        foreach (var (probeUrl, template) in EntryPoints)
        {
            if (!await CanReachAsync(probeUrl, ct)) continue;
            return template.Replace("{0}", code);
        }

        return EntryPoints[0].Template.Replace("{0}", code);
    }

    private static async Task<bool> CanReachAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;   // 超时 / DNS 不通都当成「这个入口不能用」
        }
    }

    /// <summary>设备码登录第二步：轮询直到用户完成授权，返回微软令牌</summary>
    public static async Task<(string AccessToken, string RefreshToken)> PollForTokenAsync(
        DeviceCodeInfo info, string clientId, IProgress<string>? log, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = DateTime.Now.AddSeconds(info.ExpiresIn);
        var interval = Math.Max(3, info.Interval);

        while (!cts.IsCancellationRequested && DateTime.Now < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), cts.Token).ConfigureAwait(false);

            var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = clientId,
                ["device_code"] = info.DeviceCode
            });

            var resp = await Http.PostAsync(TokenEndpoint, body, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;

            if (resp.IsSuccessStatusCode)
            {
                var access = GetStr(root, "access_token");
                var refresh = GetStr(root, "refresh_token");
                if (string.IsNullOrEmpty(access))
                    throw new InvalidOperationException("微软返回的令牌为空。");
                log?.Report("微软授权成功，正在换取 Xbox 令牌…");
                return (access, refresh);
            }

            var error = GetStr(root, "error");
            if (error == "expired_token")
                throw new DeviceCodeExpiredException();
            if (error is not ("authorization_pending" or "slow_down"))
                throw new InvalidOperationException("登录失败：" +
                    FriendlyAuthError(GetStr(root, "error_description") is { } d && d.Length > 0 ? d : error));

            if (error == "slow_down") interval += 2;
        }

        if (ct.IsCancellationRequested)
            throw new OperationCanceledException("登录已取消。");

        // 走到这里说明 15 分钟的有效期用完了，回去换一个新代码
        throw new DeviceCodeExpiredException();
    }

    /// <summary>用微软访问令牌换取 Minecraft 账户信息</summary>
    public static async Task<Models.AccountInfo> LoginWithMicrosoftAsync(
        string accessToken, string refreshToken, IProgress<string>? log, CancellationToken ct)
    {
        var xbl = await AuthenticateXboxAsync(accessToken, ct);
        log?.Report("已取得 Xbox Live 令牌。");

        var xsts = await AuthorizeXstsAsync(xbl.Token, ct);
        log?.Report("已取得 XSTS 令牌。");

        var mcToken = await LoginMinecraftAsync(xsts.UserHash, xsts.Token, ct);
        log?.Report("已登录 Minecraft 服务，正在读取档案…");

        var (uuid, name) = await GetProfileAsync(mcToken, ct);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(uuid))
            throw new InvalidOperationException(
                "Minecraft 返回了空的游戏档案，无法作为正版账户登录。请稍后重试，或改用离线账户。");

        return new Models.AccountInfo
        {
            Type = "微软",
            Name = name,
            Uuid = uuid,
            AccessToken = mcToken,
            RefreshToken = refreshToken,
            ExpiresAt = DateTime.Now.AddHours(24)
        };
    }

    /// <summary>用刷新令牌静默续期</summary>
    public static async Task<string> RefreshMicrosoftTokenAsync(
        string clientId, string refreshToken, CancellationToken ct)
    {
        var resp = await PostFormAsync(TokenEndpoint, new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["scope"] = Scope
        }, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("刷新微软令牌失败：" + FriendlyAuthError(ExtractError(text)));

        using var doc = JsonDocument.Parse(text);
        return GetStr(doc.RootElement, "access_token");
    }

    private static async Task<(string Token, string UserHash)> AuthenticateXboxAsync(string accessToken, CancellationToken ct)
    {
        var payload = new
        {
            Properties = new
            {
                AuthMethod = "RPS",
                SiteName = "user.auth.xboxlive.com",
                RpsTicket = "d=" + accessToken
            },
            RelyingParty = "http://auth.xboxlive.com",
            TokenType = "JWT"
        };

        var json = await PostJsonAsync(XboxAuthEndpoint, payload, ct);
        using var doc = JsonDocument.Parse(json);
        var token = GetStr(doc.RootElement, "Token");
        var uhs = doc.RootElement.TryGetProperty("DisplayClaims", out var dc)
                  && dc.TryGetProperty("xui", out var xui)
                  && xui.ValueKind == JsonValueKind.Array
                  && xui.GetArrayLength() > 0
            ? GetStr(xui[0], "uhs")
            : "";

        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(uhs))
            throw new InvalidOperationException("Xbox Live 认证失败：" + json);
        return (token, uhs);
    }

    private static async Task<(string Token, string UserHash)> AuthorizeXstsAsync(string xblToken, CancellationToken ct)
    {
        var payload = new
        {
            Properties = new
            {
                SandboxId = "RETAIL",
                UserTokens = new[] { xblToken }
            },
            RelyingParty = "rp://api.minecraftservices.com/",
            TokenType = "JWT"
        };

        var json = await PostJsonAsync(XstsEndpoint, payload, ct);
        using var doc = JsonDocument.Parse(json);
        var token = GetStr(doc.RootElement, "Token");
        var uhs = doc.RootElement.TryGetProperty("DisplayClaims", out var dc)
                  && dc.TryGetProperty("xui", out var xui)
                  && xui.ValueKind == JsonValueKind.Array
                  && xui.GetArrayLength() > 0
            ? GetStr(xui[0], "uhs")
            : "";

        if (string.IsNullOrEmpty(token))
        {
            var hint = XstsHint(json);
            throw new InvalidOperationException(
                (hint.Length > 0 ? hint : "XSTS 授权失败，请确认该微软账号已创建 Xbox 档案。") +
                "\n原始信息：" + ExtractError(json));
        }
        return (token, uhs);
    }

    /// <summary>XSTS 常见错误码翻译</summary>
    private static string XstsHint(string json)
    {
        if (json.Contains("2148916233", StringComparison.Ordinal))
            return "这个微软账号还没有 Xbox 档案：先在 xbox.com 用同一个账号登录一次、建好档案，再回来登录。";
        if (json.Contains("2148916238", StringComparison.Ordinal))
            return "这是未成年人账号：需要家长在 family.microsoft.com 里批准，或把账号加入 Microsoft 家庭组。";
        if (json.Contains("2148916235", StringComparison.Ordinal))
            return "该账号所在地区不支持 Xbox Live，需要换账号或换地区。";
        return "";
    }

    private static async Task<string> LoginMinecraftAsync(string userHash, string xstsToken, CancellationToken ct)
    {
        var payload = new { identityToken = $"XBL3.0 x={userHash};{xstsToken}" };
        var content = new StringContent(JsonSerializer.Serialize(payload),
            System.Text.Encoding.UTF8, "application/json");

        using var resp = await Http.PostAsync(MinecraftLoginEndpoint, content, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);

        // 403 + Invalid app registration：Azure 应用未获准调用 Minecraft API
        if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden && text.Contains("Invalid app registration"))
            throw new InvalidOperationException(
                "微软账号已授权，但这个应用还没有 Minecraft API 权限，所以换不到游戏账号。\n" +
                "请按 https://aka.ms/AppRegInfo 的说明为这个 Client ID 申请授权，通过后再登录一次。");

        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Minecraft 登录失败（{(int)resp.StatusCode}）：{ExtractError(text)}");

        using var doc = JsonDocument.Parse(text);
        var token = GetStr(doc.RootElement, "access_token");
        if (string.IsNullOrEmpty(token))
            throw new InvalidOperationException("Minecraft 登录失败：" + ExtractError(text));
        return token;
    }

    /// <summary>读 Java 版档案。失败时不能一律说「没买游戏」。</summary>
    private static async Task<(string Uuid, string Name)> GetProfileAsync(string mcToken, CancellationToken ct)
    {
        System.Net.HttpStatusCode status;
        string body;

        using (var req = new HttpRequestMessage(HttpMethod.Get, MinecraftProfileEndpoint))
        {
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcToken);
            using var resp = await Http.SendAsync(req, ct);
            status = resp.StatusCode;
            body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                return (GetStr(doc.RootElement, "id"), GetStr(doc.RootElement, "name"));
            }
        }

        if (status == System.Net.HttpStatusCode.NotFound)
        {
            if (await HasJavaEntitlementAsync(mcToken, ct))
                throw new InvalidOperationException(
                    "这个微软账号有 Minecraft Java 版授权，但还没有游戏档案（从没进过 Java 版）。\n" +
                    "请先到 https://www.minecraft.net/msaprofile/mygames/editprofile 设一次游戏名，再回来重新登录。");

            throw new InvalidOperationException(
                "这个微软账号没有 Minecraft Java 版授权，换不到游戏档案。\n" +
                "常见原因：登录的不是买游戏的那个微软账号；或该账号只买过基岩版 / 从未购买 Java 版。\n" +
                "可以换账号再试，或先用离线账户玩。");
        }

        if (status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new InvalidOperationException(
                $"读取 Minecraft 档案被拒绝（{(int)status}），访问令牌可能已失效，请重新登录。\n{ExtractError(body)}");

        throw new InvalidOperationException($"读取 Minecraft 档案失败（{(int)status}）：{ExtractError(body)}");
    }

    /// <summary>授权查询：mcstore 的 items 里出现 game_minecraft 才算拥有 Java 版</summary>
    private static async Task<bool> HasJavaEntitlementAsync(string mcToken, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, MinecraftEntitlementEndpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", mcToken);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return false;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in items.EnumerateArray())
            {
                var name = GetStr(item, "name");
                if (name.Contains("game_minecraft", StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 查询失败时按「没有授权」处理，但上面的 404 提示已经把两种可能都说出来了
        }

        return false;
    }

    private static async Task<string> PostJsonAsync(string url, object payload, CancellationToken ct)
    {
        var content = new StringContent(JsonSerializer.Serialize(payload),
            System.Text.Encoding.UTF8, "application/json");
        var resp = await Http.PostAsync(url, content, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"请求 {url} 失败（{(int)resp.StatusCode}）：{ExtractError(text)}");
        return text;
    }

    private static string GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : fallback;

    /// <summary>把 AAD/MSA 的原文错误翻成人话。</summary>
    private static string FriendlyAuthError(string raw)
    {
        if (raw.Contains("first party", StringComparison.OrdinalIgnoreCase))
            return "微软把这次请求当成「第一方应用」并拒绝用户授权（invalid_request）。" +
                   "这是设备码验证页（login.live.com/…remoteconnect）对 AAD 应用的限制，" +
                   "换用浏览器授权（localhost 回环）即可正常登录。\n原始信息：" + raw;
        return raw;
    }

    private static string ExtractError(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var msg = GetStr(root, "error_description");
            if (string.IsNullOrEmpty(msg)) msg = GetStr(root, "error");
            if (string.IsNullOrEmpty(msg) && root.TryGetProperty("message", out var m)) msg = m.ToString();
            return msg.Length > 200 ? msg[..200] : (msg.Length > 0 ? msg : json.Length > 200 ? json[..200] : json);
        }
        catch
        {
            return json.Length > 200 ? json[..200] : json;
        }
    }
}

/// <summary>设备码过期（15 分钟没输完），换一个新代码就能继续</summary>
public sealed class DeviceCodeExpiredException : Exception
{
    public DeviceCodeExpiredException() : base("设备码已过期。") { }
}

/// <summary>设备码登录第一步返回的信息</summary>
public sealed class DeviceCodeInfo
{
    public string DeviceCode { get; set; } = "";
    public string UserCode { get; set; } = "";
    public string VerificationUri { get; set; } = "https://www.microsoft.com/link";
    public int ExpiresIn { get; set; } = 900;
    public int Interval { get; set; } = 5;
}
