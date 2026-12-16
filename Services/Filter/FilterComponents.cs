using System.IO.Compression;
using System.Text.Json;

namespace CometLauncher.Services.Filter;

/// <summary>
/// 一个注入组件（只描述「去哪拿、拿来放哪」，不内嵌任何二进制）。
/// RequireAll=true 表示 ProbeFiles 必须全部存在才算就绪（例如 NGX 的两个 dll）。
/// </summary>
public sealed record FilterComponent(
    string Id,
    string Name,
    string Description,
    string DefaultUrl,
    bool Required,
    string[] ProbeFiles,
    bool RequireAll = false);

/// <summary>组件准备状态</summary>
public enum ComponentState
{
    /// <summary>缓存里已经齐了</summary>
    Ready,
    /// <summary>缺失（没配地址或自动下载关着）</summary>
    Missing,
    /// <summary>下载 / 解压失败</summary>
    Failed,
    /// <summary>拿到的是官方安装器，需要用户自己装一次（我们不执行 exe）</summary>
    NeedsManual
}

public sealed record ComponentStatus(FilterComponent Component, ComponentState State, string Message)
{
    public bool IsReady => State == ComponentState.Ready;
}

/// <summary>
/// 组件仓库：负责把 OptiScaler / DLSS5-Feeder / ReShade 拉到本地缓存。
/// 版权约束：本类只做「下载器」，DLSS 的闭源 dll（nvngx.dll、dlss.dll）不随启动器分发，
/// 也不读取、不修改它们，只按显卡在运行时按需拉取。
/// </summary>
public static class FilterComponents
{
    public const string OptiScalerId = "optiscaler";
    public const string FeederId = "dlss5-feeder";
    public const string ReShadeId = "reshade";

    /// <summary>神经渲染消费端（Deep Fried Chicken / RenoDX DLSS5 addon），闭源分发受限，只能用户自备</summary>
    public const string NeuralId = "neural";

    /// <summary>NVIDIA NGX 运行时（nvngx_dlssnr.dll + nvngx_dlss.dll），闭源，只能用户自备</summary>
    public const string NgxId = "ngx";

    /// <summary>缓存根：%LOCALAPPDATA%\CometWorld\upscaling\components</summary>
    public static string CacheRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CometWorld", "upscaling", "components");

    private static string DownloadRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CometWorld", "upscaling", "downloads");

    /// <summary>三个组件。地址可在设置里覆盖（组件 id → URL），默认地址只是「官方发布页」级别</summary>
    public static readonly FilterComponent[] All =
    {
        new(OptiScalerId, "OptiScaler",
            "负责把 DLSS / XeSS 的输入接到游戏的 OpenGL 后置帧上",
            "https://api.github.com/repos/optiscaler/OptiScaler/releases/latest",
            Required: true,
            ProbeFiles: new[] { "OptiScaler.dll", "OptiScaler.ini" }),

        new(FeederId, "DLSS5-Feeder",
            "DLSS 5 的输入喂给器（RTX 50 系优先启用）",
            "https://gh-proxy.com/https://github.com/jlrouzies-fr/DLSS5-Feeder/releases/download/v2.0.0/DLSS5-Feeder-2.0.0.zip",
            Required: false,
            ProbeFiles: new[] { "dlss5-feed.addon64", "DLSS5Feeder.dll", @"layer-x64\VkLayer_feed_vk.dll" }),

        new(ReShadeId, "ReShade（含 Addon 支持）",
            "注入层本体：opengl32.dll 代理 + Addon。官方只给 exe 安装器与源码包，成品 ReShade64.dll 需要自行编译",
            "https://gh-proxy.com/https://github.com/crosire/reshade/archive/refs/heads/main.zip",
            Required: true,
            ProbeFiles: new[] { "ReShade64.dll", "opengl32.dll", "vulkan-1.dll" }),

        // 下面两个是神经渲染链路才需要的：内容闭源（泄露模型），启动器只做识别/摆放/还原，
        // 不提供下载，也不打包；用户自己放进 upscaling\neural\ 与 upscaling\ngx\ 即可。
        new(NeuralId, "神经渲染消费端（自备）",
            "Deep Fried Chicken 或 RenoDX DLSS5 addon：真正执行 AI 重绘的那一层。"
            + "把 deep-fried-chicken.addon64（或 renodx-dlss5.addon64）放进 upscaling\\neural\\",
            "",
            Required: false,
            ProbeFiles: new[] { "deep-fried-chicken.addon64", "renodx-dlss5.addon64" }),

        new(NgxId, "NVIDIA NGX 运行时（自备）",
            "nvngx_dlssnr.dll（神经渲染模型）+ nvngx_dlss.dll（超分运行时），"
            + "把这两个文件放进 upscaling\\ngx\\",
            "",
            Required: false,
            ProbeFiles: new[] { "nvngx_dlssnr.dll", "nvngx_dlss.dll" },
            RequireAll: true)
    };

    /// <summary>
    /// 默认下载地址（配置里 Sources 没写引擎时兜底）：
    /// 两条都是 gh-proxy 加速的源码 zip。源码包解出来是工程，代码会标记「需手动安装 / 编译」。
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> DefaultSources =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ReShadeId] = "https://gh-proxy.com/https://github.com/crosire/reshade/archive/refs/heads/main.zip",
            [FeederId] = "https://gh-proxy.com/https://github.com/jlrouzies-fr/DLSS5-Feeder/releases/download/v2.0.0/DLSS5-Feeder-2.0.0.zip"
        };

    public static string ComponentDir(string id) => Path.Combine(CacheRoot, id);

    /// <summary>随启动器一起发布的组件目录（安装包内置，开箱即用，不需要联网）</summary>
    public static string BundledRoot => Path.Combine(AppContext.BaseDirectory, "upscaling");

    /// <summary>缓存里是否已经有能用的文件（RequireAll 的组件要全部齐）</summary>
    public static bool IsReady(FilterComponent component) =>
        Probe(ComponentDir(component.Id), component);

    /// <summary>这个组件是否已经随启动器内置（<c>upscaling\&lt;id&gt;\</c>）</summary>
    public static bool IsBundled(FilterComponent component) =>
        Probe(Path.Combine(BundledRoot, component.Id), component);

    /// <summary>按 RequireAll 判断目录里的探测文件是否满足</summary>
    private static bool Probe(string dir, FilterComponent component)
    {
        if (!Directory.Exists(dir)) return false;

        var exists = component.ProbeFiles.Select(name => File.Exists(Path.Combine(dir, name))).ToList();
        return component.RequireAll ? exists.All(x => x) : exists.Any(x => x);
    }

    /// <summary>按 id 找组件定义</summary>
    public static FilterComponent? Find(string id) =>
        All.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 组件实际可用目录：缓存 → 内置 → 本机外部（用户自己装的 DLSS 5 工具，如 DLSS 5 Swapper）。
    /// 外部目录只读，不会被复制进安装包。
    /// </summary>
    public static string? ResolveSourceDir(FilterComponent component, FilterSettings settings)
    {
        var cache = ComponentDir(component.Id);
        if (Probe(cache, component)) return cache;

        var bundled = Path.Combine(BundledRoot, component.Id);
        if (Probe(bundled, component)) return bundled;

        foreach (var root in ExternalRoots(settings))
        {
            // ngx 的 dll 通常在 streamline\ 下；addon 在根目录或 feeder\host64\ 下
            foreach (var sub in new[] { "", "streamline", Path.Combine("feeder", "host64") })
            {
                var dir = sub.Length == 0 ? root : Path.Combine(root, sub);
                if (Probe(dir, component)) return dir;
            }
        }

        return null;
    }

    /// <summary>外部资源根：用户配置的优先，其次自动探测常见安装位置</summary>
    private static IEnumerable<string> ExternalRoots(FilterSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ExternalComponentRoot))
            yield return settings.ExternalComponentRoot;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Programs", "DLSS 5 Swapper", "resources", "payload");
    }

    /// <summary>把内置组件复制到缓存：安装目录可能在 Program Files，缓存才是可写工作副本</summary>
    public static bool SeedFromBundled(FilterComponent component)
    {
        try
        {
            var source = Path.Combine(BundledRoot, component.Id);
            if (!Directory.Exists(source)) return false;

            var target = ComponentDir(component.Id);
            foreach (var path in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(target, Path.GetRelativePath(source, path));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(path, dest, overwrite: true);
            }

            return IsReady(component);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 补齐所有组件。返回每个组件的状态；失败不抛异常，交给调用方提示。
    /// progress 报的是「第几个组件 / 共几个」，log 里写具体在做什么。
    /// </summary>
    public static async Task<List<ComponentStatus>> EnsureAllAsync(
        FilterSettings settings, IProgress<string>? log, CancellationToken ct)
    {
        var results = new List<ComponentStatus>();

        Directory.CreateDirectory(CacheRoot);
        Directory.CreateDirectory(DownloadRoot);

        for (var i = 0; i < All.Length; i++)
        {
            var component = All[i];
            ct.ThrowIfCancellationRequested();

            // 缓存 / 内置 / 本机外部（如 DLSS 5 Swapper 的 payload）任意一处可用就算齐
            var source = ResolveSourceDir(component, settings);
            if (source != null)
            {
                var inCache = string.Equals(source, ComponentDir(component.Id), StringComparison.OrdinalIgnoreCase);
                var inBundled = string.Equals(source, Path.Combine(BundledRoot, component.Id), StringComparison.OrdinalIgnoreCase);

                if (!inCache && inBundled)
                {
                    // 内置：复制到缓存，安装目录可能在 Program Files，缓存才是可写工作副本
                    var seeded = SeedFromBundled(component);
                    results.Add(new ComponentStatus(component,
                        seeded ? ComponentState.Ready : ComponentState.Failed,
                        seeded ? "内置组件（开箱即用）" : "内置组件复制失败，请检查安装目录权限"));
                    continue;
                }

                results.Add(new ComponentStatus(component, ComponentState.Ready,
                    inCache ? "已就绪" : "本机已有（" + source + "）"));
                continue;
            }

            // 之前下过源码包（ReShade / Feeder 的 main 分支）：别再重复拉几十 MB，直接提示要编译
            if (IsSourcePackage(ComponentDir(component.Id)))
            {
                results.Add(new ComponentStatus(component, ComponentState.NeedsManual,
                    "已下载源码包，需自行编译出 " + string.Join(" / ", component.ProbeFiles)));
                continue;
            }

            var url = ResolveUrl(settings, component);
            if (string.IsNullOrWhiteSpace(url))
            {
                var manual = component.Id is NeuralId or NgxId;
                results.Add(new ComponentStatus(component, ComponentState.Missing,
                    manual
                        ? "需自备（版权原因不提供下载）：放进 upscaling\\" + component.Id + "\\"
                        : component.Required ? "未配置下载地址（可在超分面板里填写）" : "未配置，运行时跳过"));
                continue;
            }

            if (!settings.AutoDownload)
            {
                results.Add(new ComponentStatus(component, ComponentState.Missing, "已关闭自动下载"));
                continue;
            }

            log?.Report($"[超分] 准备组件 {i + 1}/{All.Length}：{component.Name}");
            results.Add(await DownloadOneAsync(component, url, log, ct));
        }

        return results;
    }

    /// <summary>设置里写的最优先，其次内置默认地址（gh-proxy 源码 zip / GitHub Release API）</summary>
    private static string ResolveUrl(FilterSettings settings, FilterComponent component)
    {
        if (settings.Sources.TryGetValue(component.Id, out var custom) && custom.Length > 0) return custom;
        if (DefaultSources.TryGetValue(component.Id, out var fallback) && fallback.Length > 0) return fallback;
        return component.DefaultUrl;
    }

    private static async Task<ComponentStatus> DownloadOneAsync(
        FilterComponent component, string url, IProgress<string>? log, CancellationToken ct)
    {
        try
        {
            var dir = ComponentDir(component.Id);
            Directory.CreateDirectory(dir);

            // GitHub 的 releases/latest 给的是 JSON，先解析出真正的资产下载地址
            var realUrl = url;
            if (url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                realUrl = await ResolveGithubAssetAsync(url, ct)
                          ?? throw new InvalidOperationException("GitHub Release 里没有可用的 zip 资产");
                log?.Report($"[超分] {component.Name} 下载地址：{realUrl}");
            }

            var fileName = Path.GetFileName(new Uri(realUrl).AbsolutePath);
            if (string.IsNullOrWhiteSpace(fileName)) fileName = component.Id + ".bin";

            var downloadPath = Path.Combine(DownloadRoot, component.Id + "-" + fileName);
            if (File.Exists(downloadPath)) File.Delete(downloadPath);

            var downloader = new FileDownloader();
            await downloader.DownloadFileAsync(realUrl, downloadPath, null, null, log, ct);

            var ext = Path.GetExtension(fileName).ToLowerInvariant();

            // 单个可注入的文件（addon64 / dll / ini）：直接放进组件目录就算齐了
            if (ext is ".dll" or ".addon64" or ".ini")
            {
                File.Copy(downloadPath, Path.Combine(dir, fileName), overwrite: true);

                return IsReady(component)
                    ? new ComponentStatus(component, ComponentState.Ready, "已下载")
                    : new ComponentStatus(component, ComponentState.NeedsManual,
                        "文件已下载，但还需要手动补齐：" + string.Join(" / ", component.ProbeFiles));
            }

            // exe 安装器：只保存，不执行（不碰用户系统，也不做静默安装这种危险动作）
            if (ext != ".zip")
            {
                log?.Report($"[超分] {component.Name} 拿到的是安装器，请手动安装后把文件放到 {dir}");
                return new ComponentStatus(component, ComponentState.NeedsManual,
                    "需要手动安装一次（安装器：" + downloadPath + "）");
            }

            log?.Report($"[超分] 解压 {fileName} → {dir}");
            ZipFile.ExtractToDirectory(downloadPath, dir, overwriteFiles: true);
            FlattenSingleFolder(dir);

            if (IsReady(component))
                return new ComponentStatus(component, ComponentState.Ready, "已下载并解压");

            // ReShade / Feeder 的 main 分支是源码包：解压出来是工程，没有成品 dll
            if (IsSourcePackage(dir))
            {
                log?.Report($"[超分] {component.Name} 下载的是源码包，需要自行编译出 "
                            + string.Join(" / ", component.ProbeFiles) + $"（目录：{dir}）");
                return new ComponentStatus(component, ComponentState.NeedsManual,
                    "这是源码包，需要自行编译出 " + string.Join(" / ", component.ProbeFiles)
                    + "，或把成品文件直接放进 " + dir);
            }

            return new ComponentStatus(component, ComponentState.Failed,
                "压缩包里没找到需要的文件（" + string.Join(" / ", component.ProbeFiles) + "）");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report($"[超分] {component.Name} 准备失败：{ex.Message}");
            return new ComponentStatus(component, ComponentState.Failed, ex.Message);
        }
    }

    /// <summary>从 GitHub Release JSON 里挑 zip 资产（优先名字里带 addon / win64 的）</summary>
    private static async Task<string?> ResolveGithubAssetAsync(string apiUrl, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "CometWorld-Launcher");

        var json = await http.GetStringAsync(apiUrl, ct);
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("assets", out var assets) ||
            assets.ValueKind != JsonValueKind.Array)
            return null;

        string? fallback = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var link = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(link)) continue;
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

            fallback ??= link;
            if (name.Contains("win64", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Addon", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("ReShade", StringComparison.OrdinalIgnoreCase))
                return link;
        }

        return fallback;
    }

    /// <summary>解压结果是工程源码（.sln / CMakeLists / source 目录），不是能直接注入的二进制</summary>
    public static bool IsSourcePackage(string dir)
    {
        try
        {
            if (Directory.GetFiles(dir, "*.sln", SearchOption.TopDirectoryOnly).Length > 0) return true;
            if (File.Exists(Path.Combine(dir, "CMakeLists.txt"))) return true;
            if (File.Exists(Path.Combine(dir, "premake5.lua"))) return true;
            if (Directory.Exists(Path.Combine(dir, "source"))) return true;

            return Directory.GetDirectories(dir)
                .Any(d => d.EndsWith("source", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>zip 里如果只有一层同名目录，把内容提到组件根，后面的文件名判断才准</summary>
    private static void FlattenSingleFolder(string dir)
    {
        try
        {
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length != 1) return;
            if (!Directory.Exists(entries[0])) return;

            var inner = entries[0];
            foreach (var path in Directory.GetFileSystemEntries(inner))
            {
                var target = Path.Combine(dir, Path.GetFileName(path));
                if (Directory.Exists(path)) Directory.Move(path, target);
                else File.Copy(path, target, overwrite: true);
            }

            Directory.Delete(inner, recursive: true);
        }
        catch
        {
            // 拍平失败不影响「文件在不在」的判断
        }
    }
}
