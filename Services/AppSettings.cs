using System.Text.Json;
using System.Text.Json.Serialization;

namespace CometLauncher.Services;

/// <summary>启动器持久化配置</summary>
public class AppSettings
{
    public string GameDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public string? JavaPath { get; set; }

    /// <summary>Java 是否是用户用「手动选择」指定的（下拉里要显示完整文件路径）</summary>
    public bool JavaPathManual { get; set; }
    public string MaxMemoryMB { get; set; } = "4096";

    /// <summary>内存分配方式：true = 自动，false = 用 MaxMemoryMB 手动指定</summary>
    public bool AutoMemory { get; set; } = true;

    /// <summary>实际传给 -Xmx 的内存量（MB）</summary>
    public int EffectiveMemoryMB()
    {
        if (AutoMemory) return RecommendedMemoryMB();
        return int.TryParse(MaxMemoryMB, out var mb) && mb >= 512 ? Math.Clamp(mb, 512, 65536) : 4096;
    }

    /// <summary>自动分配：物理内存的一半，夹在 1024~8192 MB 之间，按 256 MB 对齐</summary>
    public static int RecommendedMemoryMB()
    {
        try
        {
            var (_, totalGb, _) = HardwareMonitor.GetMemory();
            if (totalGb <= 0) return 4096;
            var half = (int)(totalGb * 1024 / 2);
            half = Math.Clamp(half, 1024, 8192);
            return half / 256 * 256;
        }
        catch
        {
            return 4096;
        }
    }

    /// <summary>旧配置里的离线玩家名（迁移用）</summary>
    public string Username { get; set; } = "";
    public string DownloadSource { get; set; } = DownloadMirror.Auto; // 自动 / 官方 / BMCLAPI

    /// <summary>下载用的 HTTP 代理，如 http://127.0.0.1:7890</summary>
    public string HttpProxy { get; set; } = "";

    /// <summary>自定义模组镜像前缀，留空表示不用</summary>
    public string ModMirror { get; set; } = "";

    /// <summary>内置的 CurseForge API Key（开源版留空，请在设置页填自己的 Key，或走 cfwidget 免 Key 通道）</summary>
    public const string BuiltInCurseForgeApiKey = "";

    /// <summary>设置页里填的 Key（留空就用内置的那个）</summary>
    public string CurseForgeApiKey { get; set; } = "";

    /// <summary>实际生效的 Key：配置优先，其次内置；都没有则走 cfwidget 免 Key 通道</summary>
    [JsonIgnore]
    public string EffectiveCurseForgeApiKey =>
        string.IsNullOrWhiteSpace(CurseForgeApiKey) ? BuiltInCurseForgeApiKey : CurseForgeApiKey.Trim();

    /// <summary>内置的微软登录 Client ID（开源版使用公开的第三方 Azure 应用）</summary>
    public const string DefaultMicrosoftClientId = "90f9bc77-84aa-4c18-be6a-556bec07a7a2";

    /// <summary>微软登录使用的 Azure 应用 Client ID（覆盖内置值，一般不用填）</summary>
    public string MicrosoftClientId { get; set; } = "";

    /// <summary>实际生效的 Client ID：优先用配置里的，其次用内置的</summary>
    [JsonIgnore]
    public string EffectiveMicrosoftClientId =>
        string.IsNullOrWhiteSpace(MicrosoftClientId) ? DefaultMicrosoftClientId : MicrosoftClientId.Trim();

    /// <summary>是否有可用的 Client ID</summary>
    [JsonIgnore]
    public bool HasMicrosoftClientId => EffectiveMicrosoftClientId.Length > 0;

    /// <summary>微软浏览器登录的本地回环端口（重定向地址 = http://localhost:{port}/auth）</summary>
    public int MicrosoftRedirectPort { get; set; } = 17342;

    /// <summary>菜单样式：true = SAO 菜单，false = 侧滑菜单</summary>
    public bool UseSaoMenu { get; set; } = true;

    /// <summary>
    /// 菜单样式的完整标识：sao / legacy / plugin:&lt;插件id&gt;:&lt;样式id&gt;。
    /// 空表示还没写过，按 UseSaoMenu 兜底（老配置）。
    /// 插件菜单被禁用后这里会自动回落到 sao。
    /// </summary>
    public string MenuStyle { get; set; } = "";

    /// <summary>实际生效的菜单样式标识（兼容只有 UseSaoMenu 的老配置）</summary>
    [JsonIgnore]
    public string EffectiveMenuStyle =>
        string.IsNullOrWhiteSpace(MenuStyle) ? (UseSaoMenu ? "sao" : "legacy") : MenuStyle;

    /// <summary>附加 JVM 参数（如 -XX:+UseG1GC），会追加到 -Xmx 之后</summary>
    public string JvmArgs { get; set; } = "";

    /// <summary>动态背景视频音量（0~100），0 表示静音</summary>
    public int BackgroundVolume { get; set; } = 60;

    /// <summary>动态背景视频是否静音（静音时保留音量数值，取消静音后恢复）</summary>
    public bool BackgroundMuted { get; set; }

    /// <summary>顶部横线下方区域的遮罩不透明度（0~100），100 为全遮罩</summary>
    public int ContentScrimOpacity { get; set; } = 40;

    /// <summary>液态玻璃质感档位：0 真实 / 1 自然 / 2 柔和</summary>
    public int GlassMode { get; set; }

    /// <summary>默认版本隔离策略：隔离所有实例</summary>
    public const string IsolationAll = "all";
    /// <summary>默认版本隔离策略：只隔离模组实例（装了加载器或有 jar 的）</summary>
    public const string IsolationModded = "modded";
    /// <summary>默认版本隔离策略：不隔离，所有实例共用游戏目录</summary>
    public const string IsolationNone = "none";

    /// <summary>默认版本隔离策略：all / modded / none，只影响新实例</summary>
    public string IsolationPolicy { get; set; } = IsolationAll;

    /// <summary>旧版全局隔离开关（迁移成 IsolationPolicy 用）</summary>
    public bool VersionIsolation { get; set; } = true;

    /// <summary>分段下载的总段数上限（1~32，默认 32）</summary>
    public int DownloadSegments { get; set; } = 32;

    /// <summary>下载卡死判定秒数：这么久没收到字节就换源（5~120）</summary>
    public int DownloadStallSeconds { get; set; } = 10;

    /// <summary>多源都失败时整体再来几轮（1~5）</summary>
    public int DownloadRetryRounds { get; set; } = 2;

    /// <summary>是否启用分段并发下载；关掉则单连接下载</summary>
    public bool SegmentedDownload { get; set; } = true;

    /// <summary>安装完成后保留下载的临时文件（整合包解压目录等）；关掉则装完就清理</summary>
    public bool KeepDownloadedFiles { get; set; } = true;

    /// <summary>游戏启动后启动器的行为：保持打开 / 最小化 / 退出</summary>
    public string LauncherAction { get; set; } = "保持打开";

    /// <summary>启动前是否校验游戏文件完整性（实例未单独设置时用这个，默认关闭）</summary>
    public bool CheckFileIntegrity { get; set; }

    /// <summary>「完整性检查默认关闭」已迁移过一次：老配置里那条 true 是旧默认值</summary>
    public bool CheckFileIntegrityDefaulted { get; set; }

    /// <summary>「画质增强默认关闭」已迁移过一次：老配置里那条 true 是旧默认值</summary>
    public bool UpscalingDefaulted { get; set; }

    /// <summary>「分段并发数默认 32」已迁移过一次：老配置里存的是 8 这类旧默认值</summary>
    public bool DownloadSegmentsDefaulted { get; set; }

    /// <summary>持续压制内存占用：后台按间隔回收工作集（设置页开关，默认开启）</summary>
    public bool AutoCleanMemory { get; set; } = true;

    /// <summary>持续压制的回收间隔（秒，默认 30）</summary>
    public int AutoCleanIntervalSeconds { get; set; } = 30;

    /// <summary>「内存压制默认开启」已迁移过一次：老配置里那条 false 是旧默认值，不是用户的选择</summary>
    public bool AutoCleanMemoryDefaulted { get; set; }

    /// <summary>老版本自动写入的离线账户 Player 已清理过：只清一次，之后用户自己建的 Player 不动</summary>
    public bool LegacyPlayerAccountRemoved { get; set; }

    /// <summary>旧字段：单个账户（已迁移进 Accounts）</summary>
    public Models.AccountInfo? Account { get; set; }

    /// <summary>已保存的账户列表（离线 / 微软）</summary>
    public List<Models.AccountInfo> Accounts { get; set; } = new();

    /// <summary>当前账户在 <see cref="Accounts"/> 里的下标；列表为空时无意义</summary>
    public int SelectedAccountIndex { get; set; }

    /// <summary>首页小组件列表：类型 + 画布坐标</summary>
    public List<Models.HomeWidget> HomeWidgets { get; set; } = new();

    /// <summary>旧字段：首次运行是否已放过默认小组件（当前未使用，保留兼容）</summary>
    public bool HomeWidgetsSeeded { get; set; }

    /// <summary>被禁用的 Jigsaw 插件 id 列表</summary>
    public List<string> DisabledPlugins { get; set; } = new();

    /// <summary>插件入口文件的指纹（id → SHA256）。批准过的插件被换成别的 dll 时不再加载</summary>
    public Dictionary<string, string> PluginHashes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前使用的账户；没有账户时为 null</summary>
    [JsonIgnore]
    public Models.AccountInfo? CurrentAccount =>
        SelectedAccountIndex >= 0 && SelectedAccountIndex < Accounts.Count
            ? Accounts[SelectedAccountIndex]
            : null;

    /// <summary>
    /// 把账户放进列表（同类型、同服务器、同名才算重复），返回下标。
    /// 服务器也要参与比较：LittleSkin 和红石皮肤站可以有同名角色，不能互相覆盖。
    /// </summary>
    public int AddOrUpdateAccount(Models.AccountInfo account, bool select = true)
    {
        var index = Accounts.FindIndex(a =>
            string.Equals(a.Type, account.Type, StringComparison.Ordinal) &&
            string.Equals(a.ServerUrl ?? "", account.ServerUrl ?? "", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(a.Name, account.Name, StringComparison.OrdinalIgnoreCase));

        if (index >= 0)
        {
            Accounts[index] = account;
        }
        else
        {
            Accounts.Add(account);
            index = Accounts.Count - 1;
        }

        if (select) SelectedAccountIndex = index;
        return index;
    }

    /// <summary>创建离线账户（UUID / AccessToken 由 OfflineAccount 按名称生成）</summary>
    public static Models.AccountInfo MakeOfflineAccount(string name)
    {
        var (uuid, token) = OfflineAccount.Create(name);
        return new Models.AccountInfo
        {
            Type = "离线",
            Name = name,
            Uuid = uuid,
            AccessToken = token,
            ExpiresAt = DateTime.MaxValue
        };
    }

    /// <summary>离线账户使用的本地皮肤文件（64x64 PNG）。空 = 用内置默认 Steve；微软账户忽略此项</summary>
    public string SkinPath { get; set; } = "";

    /// <summary>深色模式</summary>
    public bool DarkMode { get; set; }

    /// <summary>动态背景文件路径（视频或图片），空则使用内置默认背景；按扩展名区分是视频还是图片</summary>
    public string BackgroundVideo { get; set; } = "";

    /// <summary>自定义背景音乐文件路径；空则用内置 music/background.mp3</summary>
    public string BackgroundMusic { get; set; } = "";

    /// <summary>背景列表循环：当前背景视频播完自动切到列表下一个（关 = 单个背景循环）</summary>
    public bool BackgroundVideoLoopList { get; set; }

    /// <summary>音乐列表循环：当前音乐播完自动切到列表下一首（关 = 单曲循环）</summary>
    public bool BackgroundMusicLoopList { get; set; }

    /// <summary>画质增强（超分 + 滤镜）设置</summary>
    [JsonPropertyName("Upscaling")]
    public Filter.FilterSettings Filter { get; set; } = new();

    [JsonIgnore]
    public string VersionsDir => Path.Combine(GameDirectory, "versions");
    [JsonIgnore]
    public string LibrariesDir => Path.Combine(GameDirectory, "libraries");
    [JsonIgnore]
    public string AssetsDir => Path.Combine(GameDirectory, "assets");
    [JsonIgnore]
    public string NativesDir => Path.Combine(GameDirectory, "versions", ".natives");
    [JsonIgnore]
    public string ModsDir => Path.Combine(GameDirectory, "mods");
    [JsonIgnore]
    public string InstancesDir => Path.Combine(GameDirectory, "instances");

    private static readonly string FilePath = ResolveConfigPath();

    /// <summary>
    /// 配置默认跟 exe 放一起（绿色版）；装进 Program Files 后那里只读，
    /// 自动退到 %APPDATA%\CometWorld\comet.config.json，免得设置存不下来。
    /// </summary>
    private static string ResolveConfigPath()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "comet.config.json");

        try
        {
            if (File.Exists(beside)) return beside;      // 老配置就在 exe 旁边，别搬家

            var probe = Path.Combine(AppContext.BaseDirectory, ".comet-write-test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return beside;
        }
        catch
        {
            try
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CometWorld");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, "comet.config.json");
            }
            catch
            {
                return beside;      // 实在不行就按原样，保存时会自己失败
            }
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AppSettings>(json);
                if (s != null)
                {
                    var def = new AppSettings();
                    if (string.IsNullOrWhiteSpace(s.GameDirectory)) s.GameDirectory = def.GameDirectory;
                    if (string.IsNullOrWhiteSpace(s.MaxMemoryMB)) s.MaxMemoryMB = def.MaxMemoryMB;

                    s.MigrateLegacyAccounts();
                    s.PluginHashes ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    // 迁移：关闭过全局隔离的老配置 → 不隔离
                    if (!s.VersionIsolation) s.IsolationPolicy = IsolationNone;

                    // 迁移：内存压制改为默认开启。老配置里的 false 是旧默认值而不是用户的选择，
                    // 所以只纠正一次（标记写进配置），之后用户在设置页关掉就一直保持关闭。
                    if (!s.AutoCleanMemoryDefaulted)
                    {
                        s.AutoCleanMemoryDefaulted = true;
                        s.AutoCleanMemory = true;
                    }

                    // 迁移：完整性检查改为默认关闭。老配置里的 true 是旧默认值而不是用户的选择，
                    // 只纠正一次，之后用户自己打开就一直保持开启。
                    if (!s.CheckFileIntegrityDefaulted)
                    {
                        s.CheckFileIntegrityDefaulted = true;
                        s.CheckFileIntegrity = false;
                    }

                    // 迁移：画质增强改为默认关闭。老配置里的 true 是旧默认值，只纠正一次。
                    if (!s.UpscalingDefaulted)
                    {
                        s.UpscalingDefaulted = true;
                        s.Filter.Enabled = false;
                    }

                    // 迁移：分段并发数默认 32。老配置里存的是 8 这类旧默认值，只纠正一次。
                    if (!s.DownloadSegmentsDefaulted)
                    {
                        s.DownloadSegmentsDefaulted = true;
                        s.DownloadSegments = 32;
                    }

                    return s;
                }
            }
        }
        catch { /* 配置损坏则使用默认值 */ }
        return new AppSettings();
    }

    /// <summary>把旧配置里的单个账户搬进账户列表</summary>
    private void MigrateLegacyAccounts()
    {
        if (Accounts.Count == 0)
        {
            if (Account is { IsMicrosoft: true } ms && !string.IsNullOrWhiteSpace(ms.Name))
            {
                Accounts.Add(ms);
            }
            else
            {
                var legacyName = Username.Trim();
                if (legacyName.Length > 0 &&
                    !string.Equals(legacyName, "Player", StringComparison.OrdinalIgnoreCase))
                {
                    Accounts.Add(MakeOfflineAccount(legacyName));
                }
                else if (Account is { } offline && !string.IsNullOrWhiteSpace(offline.Name) &&
                         !string.Equals(offline.Name, "Player", StringComparison.OrdinalIgnoreCase))
                {
                    Accounts.Add(offline);
                }
            }
        }

        // 老版本会自动写入一个离线账户 Player，用户明确不要这种「自带账户」：清一次，之后不再动
        if (!LegacyPlayerAccountRemoved)
        {
            LegacyPlayerAccountRemoved = true;
            Accounts.RemoveAll(a => !a.IsMicrosoft && !a.IsExternal &&
                                    string.Equals(a.Name, "Player", StringComparison.OrdinalIgnoreCase));
        }

        SelectedAccountIndex = Accounts.Count == 0
            ? 0
            : Math.Clamp(SelectedAccountIndex, 0, Accounts.Count - 1);
    }

    public void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json);
        }
        catch { /* 忽略保存失败 */ }
    }
}