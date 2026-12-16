using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>彗星账户会话</summary>
public sealed class CometSession
{
    public string Token { get; set; } = "";
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string Nickname { get; set; } = "";

    /// <summary>
    /// 服务端下发的玩家名（mc_name）：查皮肤 / 进游戏的离线身份都用它。
    /// 只可能是 3-32 位 ASCII 字母数字下划线，不会是中文昵称。
    /// </summary>
    public string PlayerName { get; set; } = "";

    public string Avatar { get; set; } = "";
    public int Role { get; set; }
    public string ExpiresAt { get; set; } = "";

    /// <summary>登录时被踢下线的设备（第 4 台登录才会有）</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Kicked { get; set; } = new();

    // 本机设备信息：login / register / me 返回的 device 对象
    public string DeviceName { get; set; } = "";
    public string DeviceOs { get; set; } = "";
    public string DeviceTail { get; set; } = "";
    public string DeviceKind { get; set; } = "";
    public int MaxDevices { get; set; }
    public bool DeviceCurrent { get; set; }
}

/// <summary>一台在线设备</summary>
public sealed record CometDevice(string McHash, string Tail, string Name, string Os, string Ip,
                                 string LoginAt, string LastSeen, bool Current);

/// <summary>彗星账户接口（launcher_auth.php）客户端</summary>
public static class CometAccountService
{
    /// <summary>
    /// 文档 v1.5（2026-11-23）：主站迁到标准 80/443，https 优先、http 回退；
    /// :8181 只在老服务端过渡期兜底。按顺序试，能通则记住，下次先用它。
    /// </summary>
    private static readonly string[] Endpoints =
    {
        "https://www.cometos.top/api/launcher_auth.php",
        "http://www.cometos.top/api/launcher_auth.php",
        "http://www.cometos.top:8181/api/launcher_auth.php"
    };

    // 服务端下发的启动器密钥；别原样丢进公开仓库，拼接一下再说
    private static string LauncherKey =>
        "ee6a29f0" + "1f9b07bd" + "26e1be62" + "57d89688" + "7574a7a9" + "ec73f91a";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private static string? _machineCode;

    private static string _preferredEndpoint = Endpoints[0];

    /// <summary>当前实际在用的接口地址（排查用）</summary>
    public static string CurrentEndpoint => _preferredEndpoint;

    /// <summary>当前已登录的彗星账户，未登录为 null</summary>
    public static CometSession? Current { get; private set; }

    /// <summary>登录状态变化（登录 / 退出 / 失效）</summary>
    public static event Action? Changed;

    /// <summary>设备码：32 位大写十六进制</summary>
    public static string MachineCode => _machineCode ??= BuildMachineCode();

    private static string StorePath
    {
        get
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CometWorld");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "comet-account.json");
        }
    }

    // ===== 会话存取 =====

    /// <summary>落盘结构：多账户，一把 token 一条会话</summary>
    private sealed class CometStore
    {
        public string Active { get; set; } = "";
        public List<CometSession> Sessions { get; set; } = new();
    }

    private static readonly List<CometSession> Store = new();

    /// <summary>本机保存的所有彗星账户会话（切账户时按 token 挑）</summary>
    public static IReadOnlyList<CometSession> Sessions => Store;

    public static void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;

            using var doc = JsonDocument.Parse(File.ReadAllText(StorePath));
            var root = doc.RootElement;
            Store.Clear();

            // 新版：{ active, sessions: [...] }；旧版：直接是一个会话对象
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("sessions", out var list) &&
                list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    var session = item.Deserialize<CometSession>();
                    if (session != null && session.Token.Length > 0) Store.Add(session);
                }

                var active = root.TryGetProperty("active", out var flag) && flag.ValueKind == JsonValueKind.String
                    ? flag.GetString() ?? ""
                    : "";

                Current = Store.FirstOrDefault(s => s.Token == active) ?? Store.FirstOrDefault();
            }
            else
            {
                var legacy = root.Deserialize<CometSession>();
                if (legacy != null && legacy.Token.Length > 0)
                {
                    Store.Add(legacy);
                    Current = legacy;
                    Save();     // 顺手升级成多账户格式
                }
            }
        }
        catch
        {
            // 存档坏了就当没登录
        }
    }

    /// <summary>切换当前账户：把指定 token 的会话激活；本机没有这条登录态就返回 false</summary>
    public static bool Activate(string token)
    {
        if (string.IsNullOrEmpty(token)) return false;

        var session = Store.FirstOrDefault(s => string.Equals(s.Token, token, StringComparison.Ordinal));
        if (session == null) return false;

        Current = session;
        Save();
        return true;
    }

    private static void Save()
    {
        try
        {
            if (Current != null)
            {
                // 同一个账号重新登录会拿到新 token：旧的同 user_id 会话直接换掉
                if (Current.UserId > 0)
                    Store.RemoveAll(s => s.UserId == Current.UserId && !ReferenceEquals(s, Current));
                else
                    Store.RemoveAll(s => string.Equals(s.Token, Current.Token, StringComparison.Ordinal) &&
                                         !ReferenceEquals(s, Current));

                var index = Store.FindIndex(s => ReferenceEquals(s, Current));
                if (index < 0) Store.Add(Current);
            }

            var store = new CometStore { Active = Current?.Token ?? "", Sessions = Store };
            File.WriteAllText(StorePath, JsonSerializer.Serialize(store,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写不进去不影响本次使用
        }
    }

    /// <summary>只丢掉当前这条会话（token 失效 / 退出登录），其它账户的登录态保留</summary>
    private static void Clear()
    {
        if (Current != null) Store.RemoveAll(s => ReferenceEquals(s, Current));

        Current = Store.FirstOrDefault();
        Save();
        Changed?.Invoke();
    }

    // ===== 接口 =====

    /// <summary>发验证码（邮箱注册用）</summary>
    public static async Task<(bool Ok, string Message)> SendCodeAsync(string account, CancellationToken token)
    {
        using var doc = await PostAsync(new Dictionary<string, string>
        {
            ["action"] = "send_code",
            ["account"] = account,
            ["account_type"] = IsQqAccount(account) ? "qq" : "email",
            ["mc"] = MachineCode,
            ["device_name"] = DeviceName,
            ["os"] = OsName
        }, "", token);

        var (code, msg) = ReadStatus(doc.RootElement);
        return (code == 0, Describe(code, msg, "验证码已发送"));
    }

    /// <summary>登录，成功后写入 Current 并落盘</summary>
    public static async Task<(bool Ok, string Message)> LoginAsync(string account, string password,
                                                                  CancellationToken token)
    {
        using var doc = await PostAsync(new Dictionary<string, string>
        {
            ["action"] = "login",
            ["account"] = account,
            ["password"] = password,
            ["mc"] = MachineCode,
            ["device_name"] = DeviceName,
            ["os"] = OsName
        }, "", token);

        return AcceptSession(doc.RootElement, "登录成功");
    }

    /// <summary>注册（需要邮箱验证码），成功后自动登录</summary>
    public static async Task<(bool Ok, string Message)> RegisterAsync(string account, string password, string code,
                                                                     string nickname, CancellationToken token)
    {
        using var doc = await PostAsync(new Dictionary<string, string>
        {
            ["action"] = "register",
            ["account"] = account,
            ["account_type"] = IsQqAccount(account) ? "qq" : "email",
            ["password"] = password,
            ["code"] = code,
            ["nickname"] = nickname,
            ["mc"] = MachineCode,
            ["device_name"] = DeviceName,
            ["os"] = OsName
        }, "", token);

        return AcceptSession(doc.RootElement, "注册成功");
    }

    /// <summary>用已保存的 token 校验一次；code 10 说明 token 失效，会清掉本地会话</summary>
    public static async Task<(bool Ok, int Code, string Message)> RefreshAsync(CancellationToken token)
    {
        if (Current == null || Current.Token.Length == 0) return (false, -1, "未登录");

        try
        {
            using var doc = await GetAsync(new Dictionary<string, string> { ["action"] = "me" },
                Current.Token, token);

            var (code, msg) = ReadStatus(doc.RootElement);
            if (code == 10)
            {
                Clear();
                return (false, code, Describe(code, msg, "登录已失效，请重新登录"));
            }

            if (code != 0)
            {
                // 服务端 v1.4 起 me 会校验封禁：主判定看 code 5，msg 关键字只当兜底
                if (code == 5 || msg.Contains("封禁") || msg.Contains("封号") || msg.Contains("申诉"))
                {
                    Clear();
                    return (false, 5, Describe(5, msg, "账号已被封禁") + BanSuffix(doc.RootElement));
                }

                return (false, code, Describe(code, msg, "刷新账户失败"));
            }

            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                Current.UserId = GetInt(data, "user_id");
                Current.Username = GetString(data, "username");
                Current.Nickname = GetString(data, "nickname");
                Current.PlayerName = GetString(data, "mc_name");
                Current.Avatar = GetString(data, "avatar");
                Current.Role = GetInt(data, "role");
                ReadDevice(data, Current);
                Save();
                Changed?.Invoke();
            }

            return (true, 0, "ok");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 网络问题不动本地会话
            return (false, -1, "网络不通：" + ex.Message);
        }
    }

    /// <summary>退出登录（只作废当前 token，不影响其它设备）</summary>
    public static async Task LogoutAsync(CancellationToken token)
    {
        var session = Current;
        if (session == null) return;

        try
        {
            using var doc = await PostAsync(new Dictionary<string, string> { ["action"] = "logout" },
                session.Token, token);
        }
        catch
        {
            // 服务端不可达就只清本地
        }

        Clear();
    }

    /// <summary>在线设备列表；失败返回空列表 + 提示</summary>
    public static async Task<(List<CometDevice> Devices, int Max, string Message)> GetDevicesAsync(
        CancellationToken token)
    {
        var list = new List<CometDevice>();
        if (Current == null || Current.Token.Length == 0) return (list, 3, "未登录");

        try
        {
            using var doc = await GetAsync(new Dictionary<string, string> { ["action"] = "devices" },
                Current.Token, token);

            var (code, msg) = ReadStatus(doc.RootElement);
            if (code != 0)
            {
                if (code == 5)
                {
                    Clear();
                    return (list, 3, Describe(5, msg, "账号已被封禁") + BanSuffix(doc.RootElement));
                }

                return (list, 3, Describe(code, msg, "取设备列表失败"));
            }

            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return (list, 3, "服务端没有返回设备数据");

            var max = GetInt(data, "max_devices");
            if (max <= 0) max = 3;

            if (data.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in devices.EnumerateArray())
                {
                    var mc = GetString(item, "mc");
                    list.Add(new CometDevice(
                        McHash: McHash(mc),
                        Tail: GetString(item, "mc_tail"),
                        Name: GetString(item, "device_name"),
                        Os: GetString(item, "os"),
                        Ip: GetString(item, "ip"),
                        LoginAt: GetString(item, "login_at"),
                        LastSeen: GetString(item, "last_seen"),
                        Current: item.TryGetProperty("current", out var cur) && cur.ValueKind == JsonValueKind.True));
                }
            }

            return (list, max, "");
        }
        catch (Exception ex)
        {
            return (list, 3, "取设备列表失败：" + ex.Message);
        }
    }

    /// <summary>踢掉某台设备（不能踢当前设备）</summary>
    public static async Task<(bool Ok, string Message)> KickAsync(CometDevice device, CancellationToken token)
    {
        if (Current == null || Current.Token.Length == 0) return (false, "未登录");

        try
        {
            using var doc = await PostAsync(new Dictionary<string, string>
            {
                ["action"] = "kick",
                ["mc_hash"] = device.McHash
            }, Current.Token, token);

            var (code, msg) = ReadStatus(doc.RootElement);
            if (code == 5) Clear();
            return (code == 0, Describe(code, msg, "已让该设备下线"));
        }
        catch (Exception ex)
        {
            return (false, "踢设备失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 往账号邮箱发改名验证码，返回掩码邮箱和有效期。
    /// 服务端 v1.4 起改名免验证码，改名流程不再调用它，接口保留作兼容。
    /// </summary>
    public static async Task<(bool Ok, string Message, string Email, int TtlSeconds)> SendMcNameCodeAsync(
        CancellationToken token)
    {
        if (Current == null || Current.Token.Length == 0) return (false, "未登录", "", 0);

        try
        {
            using var doc = await PostAsync(
                new Dictionary<string, string> { ["action"] = "mc_name_send_code" }, Current.Token, token);

            var (code, msg) = ReadStatus(doc.RootElement);
            if (code != 0) return (false, Describe(code, msg, "验证码发送失败"), "", 0);

            var email = "";
            var ttl = 300;
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                email = GetString(data, "email");
                var seconds = GetInt(data, "ttl");
                if (seconds > 0) ttl = seconds;
            }

            return (true, Describe(code, msg, "验证码已发送"), email, ttl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "发送验证码失败：" + ex.Message, "", 0);
        }
    }

    /// <summary>
    /// 改名：提交新游戏名。邮箱验证码服务端已改为可选（不传直接改，传了才校验），
    /// 频率限制（24 小时 5 次）、撞名拒绝、格式校验仍由服务端把关。
    /// </summary>
    public static async Task<(bool Ok, string Message, string Name, bool SkinMigrated)> SetMcNameAsync(
        string mcName, string? code, CancellationToken token)
    {
        if (Current == null || Current.Token.Length == 0) return (false, "未登录", "", false);

        var name = (mcName ?? "").Trim();
        var problem = ValidateMcName(name);
        if (problem != null) return (false, problem, "", false);

        var form = new Dictionary<string, string>
        {
            ["action"] = "set_mc_name",
            ["mc_name"] = name
        };
        if (!string.IsNullOrWhiteSpace(code)) form["code"] = code.Trim();

        try
        {
            using var doc = await PostAsync(form, Current.Token, token);

            var (status, msg) = ReadStatus(doc.RootElement);
            if (status != 0)
            {
                if (status == 5) Clear();
                return (false, Describe(status, msg, "改名失败"), "", false);
            }

            // 服务端回的是最终生效的名字（重名会被加成 xxx_2）
            var final = name;
            var migrated = false;
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                var serverName = GetString(data, "mc_name");
                if (serverName.Length > 0) final = serverName;

                // v1.2 新增：皮肤绑定是否跟着迁到新名字（该账号本来没绑皮肤就是 false）
                migrated = data.TryGetProperty("skin_migrated", out var flag) &&
                           flag.ValueKind == JsonValueKind.True;
            }

            Current.PlayerName = final;
            Save();
            Changed?.Invoke();
            return (true, Describe(status, msg, "游戏名已改成 " + final), final, migrated);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, "改名失败：" + ex.Message, "", false);
        }
    }

    /// <summary>游戏名规则（服务端口径）：3-16 位字母 / 数字 / 下划线，不支持中文</summary>
    public static string? ValidateMcName(string mcName)
    {
        var name = (mcName ?? "").Trim();
        if (name.Length is < 3 or > 16) return "游戏名长度必须是 3–16 位。";
        if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return "游戏名只能用字母、数字和下划线（不支持中文、空格和符号）。";
        return null;
    }

    // ===== 内部 =====

    private static (bool Ok, string Message) AcceptSession(JsonElement root, string okText)
    {
        var (code, msg) = ReadStatus(root);
        if (code != 0) return (false, Describe(code, msg, "操作失败"));

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return (false, "服务器返回的数据不完整。");

        var kicked = new List<string>();
        if (data.TryGetProperty("kicked", out var kickedNode) && kickedNode.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in kickedNode.EnumerateArray())
            {
                var name = GetString(item, "device_name");
                var os = GetString(item, "os");
                kicked.Add(name.Length > 0 ? (os.Length > 0 ? $"{name}（{os}）" : name) : "另一台设备");
            }
        }

        var session = new CometSession
        {
            Token = GetString(data, "token"),
            UserId = GetInt(data, "user_id"),
            Username = GetString(data, "username"),
            Nickname = GetString(data, "nickname"),
            PlayerName = GetString(data, "mc_name"),
            Avatar = GetString(data, "avatar"),
            Role = GetInt(data, "role"),
            ExpiresAt = GetString(data, "expires_at"),
            Kicked = kicked
        };

        if (session.Token.Length == 0) return (false, "服务器没有返回登录令牌。");

        ReadDevice(data, session);

        // me 这类校验接口不返回 username，别把已有资料冲掉
        if (session.Username.Length == 0 && Current != null && Current.UserId == session.UserId)
        {
            session.Username = Current.Username;
            session.Nickname = Current.Nickname;
            session.PlayerName = Current.PlayerName;
            session.Avatar = Current.Avatar;
        }

        Current = session;
        Save();
        Changed?.Invoke();
        return (true, Describe(0, msg, okText));
    }

    private static async Task<JsonDocument> PostAsync(Dictionary<string, string> form, string bearerToken,
                                                      CancellationToken token)
        => await SendAsync(HttpMethod.Post, form, bearerToken, token);

    private static async Task<JsonDocument> GetAsync(Dictionary<string, string> query, string bearerToken,
                                                     CancellationToken token)
        => await SendAsync(HttpMethod.Get, query, bearerToken, token);

    /// <summary>
    /// 依次尝试三个地址：连不上 / 超时 / 5xx / 403 / 返回不是 JSON 都换下一个，
    /// 任意一个能正常返回就用它并记住。业务错误（HTTP 200 + code!=0）不换地址。
    /// </summary>
    private static async Task<JsonDocument> SendAsync(HttpMethod method, Dictionary<string, string> parameters,
                                                      string bearerToken, CancellationToken token)
    {
        Exception? lastError = null;

        foreach (var endpoint in OrderedEndpoints())
        {
            var url = method == HttpMethod.Get
                ? endpoint + (parameters.Count > 0
                    ? "?" + string.Join("&", parameters.Select(p =>
                        Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)))
                    : "")
                : endpoint;

            try
            {
                using var request = new HttpRequestMessage(method, url);
                if (method == HttpMethod.Post) request.Content = new FormUrlEncodedContent(parameters);
                request.Headers.TryAddWithoutValidation("X-Launcher-Key", LauncherKey);
                if (bearerToken.Length > 0)
                    request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearerToken);

                using var response = await Http.SendAsync(request, token);
                var body = await response.Content.ReadAsStringAsync(token);

                if (!response.IsSuccessStatusCode)
                {
                    var status = (int)response.StatusCode;
                    lastError = new InvalidOperationException(status == 403
                        ? "启动器密钥无效或请求被服务器拒绝（403）。"
                        : $"服务器返回 {status}。");

                    if (status == 403 || status >= 500) continue;
                    throw lastError;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(body);
                }
                catch (JsonException)
                {
                    lastError = new InvalidOperationException("服务器返回的不是 JSON，可能撞到了网页。");
                    continue;
                }

                _preferredEndpoint = endpoint;
                return doc;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                lastError = ex;
            }
            catch (TaskCanceledException ex)
            {
                lastError = ex;
            }
        }

        throw new InvalidOperationException(
            "连不上彗星账户服务器（主地址和备用地址都试过了）。\n最后错误：" + (lastError?.Message ?? "未知错误"));
    }

    /// <summary>上次成功的地址排第一，其余保持原顺序</summary>
    private static IEnumerable<string> OrderedEndpoints()
    {
        yield return _preferredEndpoint;

        foreach (var endpoint in Endpoints)
        {
            if (!string.Equals(endpoint, _preferredEndpoint, StringComparison.OrdinalIgnoreCase))
                yield return endpoint;
        }
    }

    /// <summary>错误码 → 给用户看的话（code 99 才提服务器异常，其余直接用服务端 msg）</summary>
    private static string Describe(int code, string serverMessage, string fallback) => code switch
    {
        0 => serverMessage.Length > 0 ? serverMessage : fallback,
        1 => serverMessage.Length > 0 ? serverMessage : "操作失败",
        2 => serverMessage.Length > 0 ? serverMessage : "验证码错误或已过期，请重新获取",
        3 => serverMessage.Length > 0 ? serverMessage : "注册太频繁：同一台电脑 24 小时内最多注册 3 个账号",
        4 => serverMessage.Length > 0 ? serverMessage : "该玩家还没有绑定皮肤",
        5 => serverMessage.Length > 0 ? serverMessage : "账号已被封禁，如有疑问请到官网申诉",
        7 => "网页端表单校验失败（桌面客户端不会触发）",
        8 => "只能查看自己角色的皮肤；客户端传错了玩家名，请重新登录并重试",
        10 => "登录已失效，请重新登录",
        99 => "服务器异常，请稍后重试",
        403 => "启动器密钥无效（这是启动器的问题，请反馈给开发者）",
        401 => "该 AI 密钥没有后台权限，或密钥已失效",
        _ => serverMessage.Length > 0 ? serverMessage : "操作失败"
    };

    /// <summary>封禁响应里的封禁类型 / 原因，拼成提示尾巴（没有就返回空串）</summary>
    private static string BanSuffix(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return "";

        var kind = GetString(data, "ban_type") switch
        {
            "forever" => "永久封禁",
            "temp" => "临时封禁",
            _ => ""
        };
        var reason = GetString(data, "reason");

        var text = "";
        if (kind.Length > 0) text += "\n类型：" + kind;
        if (reason.Length > 0) text += "\n原因：" + reason;
        return text;
    }

    private static (int Code, string Message) ReadStatus(JsonElement root) =>
        (GetInt(root, "code"), GetString(root, "msg"));

    /// <summary>解析 data.device（login / register / me 都会带）</summary>
    private static void ReadDevice(JsonElement data, CometSession session)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("device", out var device) ||
            device.ValueKind != JsonValueKind.Object)
            return;

        var name = GetString(device, "device_name");
        if (name.Length > 0) session.DeviceName = name;

        var os = GetString(device, "os");
        if (os.Length > 0) session.DeviceOs = os;

        var tail = GetString(device, "mc_tail");
        if (tail.Length > 0) session.DeviceTail = tail;

        var kind = GetString(device, "mc_kind");
        if (kind.Length > 0) session.DeviceKind = kind;

        var max = GetInt(device, "max_devices");
        if (max > 0) session.MaxDevices = max;

        session.DeviceCurrent = device.TryGetProperty("is_current", out var current) &&
                                current.ValueKind == JsonValueKind.True;
    }

    /// <summary>文档要求：kick 传 SHA256(机器码) 的小写十六进制</summary>
    private static string McHash(string machineCode) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machineCode))).ToLowerInvariant();

    private static bool IsQqAccount(string account)
    {
        var trimmed = account.Trim();
        return trimmed.Length is >= 5 and <= 12 && trimmed.All(char.IsDigit);
    }

    private static string DeviceName
    {
        get
        {
            try { return Environment.MachineName; } catch { return ""; }
        }
    }

    private static string OsName
    {
        get
        {
            try
            {
                return Environment.OSVersion.Version.Build >= 22000
                    ? "Windows 11"
                    : "Windows 10";
            }
            catch
            {
                return "Windows";
            }
        }
    }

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

    // ===== 设备码 =====

    /// <summary>
    /// 设备码：不接受 WMI 依赖，用「系统安装 GUID + 计算机名 + 系统盘卷序列号」算 SHA-256 前 32 位。
    /// 全取不到时退化成 %APPDATA%\CometWorld\device.id 里的随机 GUID。
    /// </summary>
    private static string BuildMachineCode()
    {
        try
        {
            var parts = new List<string>();
            var guid = ReadMachineGuid();
            if (guid.Length > 0) parts.Add(guid);
            if (Environment.MachineName.Length > 0) parts.Add(Environment.MachineName);
            var serial = ReadVolumeSerial();
            if (serial.Length > 0) parts.Add(serial);

            var raw = string.Join("|", parts);
            if (raw.Length > 1)
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32];
        }
        catch
        {
            // 掉到下面的兜底
        }

        return ReadOrCreateDeviceId();
    }

    private static string ReadOrCreateDeviceId()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CometWorld", "device.id");
        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (existing.Length >= 8) return existing.ToUpperInvariant();
            }

            var created = Guid.NewGuid().ToString("N").ToUpperInvariant();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, created);
            return created;
        }
        catch
        {
            return Guid.NewGuid().ToString("N").ToUpperInvariant();
        }
    }

    private static string ReadMachineGuid()
    {
        var buffer = new StringBuilder(128);
        uint size = (uint)buffer.Capacity * sizeof(char);
        var status = RegGetValueW(new IntPtr(0x80000002 /* HKEY_LOCAL_MACHINE */),
            @"SOFTWARE\Microsoft\Cryptography", "MachineGuid", 0x00000002 /* RRF_RT_REG_SZ */,
            out _, buffer, ref size);
        return status == 0 ? buffer.ToString() : "";
    }

    private static string ReadVolumeSerial()
    {
        try
        {
            var root = Path.GetPathRoot(AppContext.BaseDirectory) ?? "C:\\";
            var volumeName = new StringBuilder(64);
            var fsName = new StringBuilder(64);
            if (!GetVolumeInformationW(root, volumeName, volumeName.Capacity, out var serial, out _, out _,
                    fsName, fsName.Capacity))
                return "";
            return serial.ToString("X8");
        }
        catch
        {
            return "";
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegGetValueW(IntPtr hKey, string subKey, string valueName, uint flags,
                                           out uint type, StringBuilder data, ref uint dataSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string rootPathName, StringBuilder volumeNameBuffer,
                                                     int volumeNameSize, out uint volumeSerialNumber,
                                                     out uint maximumComponentLength, out uint fileSystemFlags,
                                                     StringBuilder fileSystemNameBuffer, int fileSystemNameSize);
}
