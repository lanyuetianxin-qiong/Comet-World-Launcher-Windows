using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>模组加载器安装：Fabric / Quilt 直接落地官方 profile JSON（依赖 inheritsFrom 合并启动）。</summary>
public class ModLoaderInstaller
{
    private const string FabricMeta = "https://meta.fabricmc.net/v2";
    private const string QuiltMeta = "https://meta.quiltmc.org/v3";
    private const string BmclapiForge = "https://bmclapi2.bangbang93.com/forge";
    private const string ForgeMaven = "https://maven.minecraftforge.net";
    private const string NeoForgeMaven = "https://maven.neoforged.net/releases/net/neoforged/neoforge";

    /// <summary>BMCLAPI 的 maven 代理地址</summary>
    private const string BmclapiMaven = "https://bmclapi2.bangbang93.com/maven";
    private const string NeoForgeMavenMirror = BmclapiMaven + "/net/neoforged/neoforge";

    /// <summary>NeoForge 版本列表这次是不是从镜像拿的（安装器也得跟着走镜像）</summary>
    private bool _neoForgeFromMirror;

    private readonly AppSettings _settings;
    private readonly FileDownloader _downloader = new();

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    static ModLoaderInstaller() =>
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");

    public ModLoaderInstaller(AppSettings settings) => _settings = settings;

    public static string DisplayName(string loader) => loader switch
    {
        "fabric" => "Fabric",
        "quilt" => "Quilt",
        "forge" => "Forge",
        "neoforge" => "NeoForge",
        _ => loader
    };

    // ===== 版本列表 =====

    /// <summary>获取该加载器支持的 Minecraft 版本（从新到旧）</summary>
    public async Task<List<string>> GetMinecraftVersionsAsync(string loader, CancellationToken ct = default)
    {
        try
        {
            switch (loader)
            {
                case "fabric":
                case "quilt":
                {
                    var metaBase = loader == "fabric" ? FabricMeta : QuiltMeta;
                    var list = JsonSerializer.Deserialize<List<GameVersionEntry>>(
                        await GetMetaStringAsync($"{metaBase}/versions/game", ct), Json) ?? new();
                    return list.Select(x => x.Version).Where(v => !string.IsNullOrWhiteSpace(v))
                               .OrderByDescending(VersionOrder).ToList();
                }

                case "forge":
                {
                    // BMCLAPI 返回 ["1.20.1", ...] 或 [{mcversion:...}]
                    var text = await Http.GetStringAsync($"{BmclapiForge}/minecraft", ct);
                    return ParseStringOrObjectArray(text).OrderByDescending(VersionOrder).ToList();
                }

                case "neoforge":
                {
                    var versions = await GetNeoForgeVersionsAsync(ct);
                    return versions.Select(NeoForgeToMc).Where(v => v.Length > 0)
                                   .Distinct().OrderByDescending(VersionOrder).ToList();
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"获取 {DisplayName(loader)} 支持的版本失败：{ex.Message}");
        }

        return new List<string>();
    }

    /// <summary>获取某个 MC 版本可用的加载器版本（从新到旧）</summary>
    public async Task<List<LoaderVersionItem>> GetLoaderVersionsAsync(string loader, string mcVersion,
        CancellationToken ct = default)
    {
        try
        {
            switch (loader)
            {
                case "fabric":
                case "quilt":
                {
                    var metaBase = loader == "fabric" ? FabricMeta : QuiltMeta;
                    var list = JsonSerializer.Deserialize<List<LoaderEntry>>(
                        await GetMetaStringAsync($"{metaBase}/versions/loader/{mcVersion}", ct), Json) ?? new();

                    // meta 返回顺序不固定，按「正式版优先 + 版本号从新到旧」排序
                    return list.Where(x => x.Loader?.Version != null)
                        .Select(x => new LoaderVersionItem
                        {
                            Version = x.Loader!.Version!,
                            Stable = x.Loader.Stable,
                            Extra = x.Intermediary?.Version ?? ""
                        })
                        .OrderByDescending(x => x.Stable)
                        .ThenByDescending(x => VersionOrder(x.Version))
                        .ToList();
                }

                case "forge":
                {
                    var text = await GetMetaStringAsync($"{BmclapiForge}/minecraft/{mcVersion}", ct);
                    using var doc = JsonDocument.Parse(text);
                    var items = new List<LoaderVersionItem>();
                    var recommended = await GetForgeRecommendedAsync(mcVersion, ct);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                        {
                            var v = el.ValueKind == JsonValueKind.Object && el.TryGetProperty("version", out var p)
                                ? p.GetString()
                                : el.ValueKind == JsonValueKind.String ? el.GetString() : null;
                            if (string.IsNullOrWhiteSpace(v)) continue;
                            items.Add(new LoaderVersionItem
                            {
                                Version = v!,
                                Stable = true,
                                Recommended = v == recommended
                            });
                        }
                    }
                    // 接口旧版本在前：推荐版本排最前，其余按版本号从新到旧
                    return items.OrderByDescending(x => x.Recommended)
                        .ThenByDescending(x => VersionOrder(x.Version))
                        .ToList();
                }

                case "neoforge":
                {
                    // 先查 BMCLAPI 的 /neoforge/list/:mcversion 获取可用的 NeoForge 版本
                    var fromApi = await GetNeoForgeListAsync(mcVersion, ct);
                    if (fromApi.Count > 0)
                    {
                        return fromApi
                            .Select(v => new LoaderVersionItem { Version = v, Stable = IsNeoForgeStable(v) })
                            .OrderByDescending(x => x.Stable)
                            .ThenByDescending(x => VersionOrder(x.Version))
                            .ToList();
                    }

                    var versions = await GetNeoForgeVersionsAsync(ct);
                    return versions.Where(v => NeoForgeMatches(v, mcVersion))
                        .Select(v => new LoaderVersionItem { Version = v, Stable = IsNeoForgeStable(v) })
                        .OrderByDescending(x => x.Stable)
                        .ThenByDescending(x => VersionOrder(x.Version))
                        .ToList();
                }
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"获取 {DisplayName(loader)} 版本列表失败：{ex.Message}");
        }

        return new List<LoaderVersionItem>();
    }

    // ===== 安装 =====

    /// <summary>安装加载器，返回生成的可启动版本 id</summary>
    public async Task<string> InstallAsync(string loader, string mcVersion, string loaderVersion,
        string javaPath, IProgress<string> log, IProgress<double> progress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) throw new InvalidOperationException("请先选择 Minecraft 版本。");

        // 切加载器过快时可能残留上一个加载器的版本号，提前校验
        if (loader == "neoforge" && !NeoForgeMatches(loaderVersion, mcVersion))
            throw new InvalidOperationException(
                $"{loaderVersion} 不是 NeoForge 为 {mcVersion} 提供的版本，请重新选择加载器版本。");

        switch (loader)
        {
            case "fabric":
            case "quilt":
                return await InstallProfileAsync(loader, mcVersion, loaderVersion, log, progress, ct);

            case "forge":
            case "neoforge":
                return await InstallByInstallerAsync(loader, mcVersion, loaderVersion, javaPath, log, progress, ct);

            default:
                throw new InvalidOperationException("不支持的加载器类型：" + loader);
        }
    }

    private async Task<string> InstallProfileAsync(string loader, string mcVersion, string loaderVersion,
        IProgress<string> log, IProgress<double> progress, CancellationToken ct)
    {
        progress.Report(10);
        var metaBase = loader == "fabric" ? FabricMeta : QuiltMeta;
        var profileUrl = $"{metaBase}/versions/loader/{mcVersion}/{loaderVersion}/profile/json";
        log.Report($"获取 {DisplayName(loader)} {loaderVersion} 的启动配置…");

        // 保留安装器原始 JSON
        var raw = await GetMetaStringAsync(profileUrl, ct);
        var node = JsonNode.Parse(raw) ?? throw new InvalidOperationException("加载器配置为空。");

        var id = loader == "fabric"
            ? $"fabric-loader-{loaderVersion}-{mcVersion}"
            : $"quilt-loader-{loaderVersion}-{mcVersion}";

        node["id"] = id;
        progress.Report(40);

        var dir = Path.Combine(_settings.VersionsDir, id);
        Directory.CreateDirectory(dir);
        var jsonPath = Path.Combine(dir, id + ".json");
        await File.WriteAllTextAsync(jsonPath, node.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true
        }), ct);

        progress.Report(60);
        log.Report($"已写入版本配置 {id}，开始下载依赖库…");

        // 下载加载器自身依赖（主 jar 与资源由调用方准备）
        try
        {
            // 依赖补齐占本阶段的 60~100
            var launcher = new MinecraftLauncher(_settings, log, new Mapped(progress, 60, 100), ct);
            await launcher.InstallAsync(id);
        }
        catch (Exception ex)
        {
            log.Report($"部分依赖没下完（{ex.Message}），首次启动时会继续补下。");
        }

        log.Report($"{DisplayName(loader)} {loaderVersion} 安装完成，版本 id：{id}");
        return id;
    }

    private async Task<string> InstallByInstallerAsync(string loader, string mcVersion, string loaderVersion,
        string javaPath, IProgress<string> log, IProgress<double> progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath))
            throw new InvalidOperationException("未找到可用的 Java，无法运行加载器安装器。");

        var tempDir = Path.Combine(Path.GetTempPath(), "CometWorld", "installer");
        Directory.CreateDirectory(tempDir);

        var jarName = loader == "forge"
            ? $"forge-{mcVersion}-{loaderVersion}-installer.jar"
            : $"neoforge-{loaderVersion}-installer.jar";
        var jarPath = Path.Combine(tempDir, jarName);

        // 官方 NeoForge 仓库不通时，安装器和依赖都走镜像
        var source = await DownloadMirror.ResolveSourceAsync(_settings.DownloadSource);
        var useMirror = source == DownloadMirror.Bmclapi || _neoForgeFromMirror;

        // NeoForge 优先用 list 接口的 installerPath
        var url = loader == "forge"
            ? $"{BmclapiForge}/download?mcversion={mcVersion}&version={loaderVersion}&category=installer&format=jar"
            : await GetNeoForgeInstallerUrlAsync(mcVersion, loaderVersion, ct)
              ?? (useMirror
                  ? $"{NeoForgeMavenMirror}/{loaderVersion}/neoforge-{loaderVersion}-installer.jar"
                  : $"{NeoForgeMaven}/{loaderVersion}/neoforge-{loaderVersion}-installer.jar");

        var fallbacks = loader == "forge"
            ? new[] { $"{ForgeMaven}/net/minecraftforge/forge/{mcVersion}-{loaderVersion}/forge-{mcVersion}-{loaderVersion}-installer.jar" }
            : new[]
            {
                $"{NeoForgeMaven}/{loaderVersion}/neoforge-{loaderVersion}-installer.jar",
                $"{NeoForgeMavenMirror}/{loaderVersion}/neoforge-{loaderVersion}-installer.jar"
            };

        // Forge 的 API 提供安装器 SHA1
        var installerSha1 = loader == "forge"
            ? await GetForgeInstallerSha1Async(mcVersion, loaderVersion, ct)
            : null;

        progress.Report(5);
        log.Report($"下载 {DisplayName(loader)} {loaderVersion} 安装器…");
        await _downloader.DownloadFileAsync(url, jarPath, installerSha1, new Mapped(progress, 5, 35), log, ct, fallbacks);

        progress.Report(40);
        EnsureLauncherProfiles(_settings.GameDirectory);

        // 安装器会复用缓存的合并 client jar，使用前校验是否为坏文件
        VerifyLoaderClientJar(loader, mcVersion, loaderVersion, log);

        log.Report("运行安装器（需要联网下载依赖，请耐心等待）…");

        var before = SnapshotVersions();
        // --mirror：安装器改走 BMCLAPI 的 maven 代理
        var mirror = loader == "neoforge" && useMirror ? BmclapiMaven + "/" : null;
        var exitCode = await RunInstallerAsync(javaPath, jarPath, _settings.GameDirectory, mirror, log, ct);

        progress.Report(85);
        var newId = DiffVersions(before);
        // 重复安装同一版本时不会出现“新目录”，按安装器约定的 id 规则再找一次
        if (string.IsNullOrEmpty(newId)) newId = FindLoaderVersionDir(loader, mcVersion, loaderVersion);
        if (exitCode != 0 && string.IsNullOrEmpty(newId))
            throw new InvalidOperationException($"安装器异常退出（代码 {exitCode}），详情请查看日志。");
        if (string.IsNullOrEmpty(newId))
            throw new InvalidOperationException("安装器执行完成，但未能识别到新版本目录，请检查日志。");

        log.Report($"{DisplayName(loader)} 安装完成，版本 id：{newId}");
        progress.Report(95);

        // 版本目录已落地，后续失败也要返回 newId
        try
        {
            log.Report($"补齐 {newId} 的依赖（版本 json / 库 / 资源）…");
            // 依赖补齐占 95~100
            var launcher = new MinecraftLauncher(_settings, log, new Mapped(progress, 95, 100), ct);
            await launcher.InstallAsync(newId);
            log.Report($"{newId} 的依赖已补齐。");
        }
        catch (Exception ex)
        {
            log.Report($"部分依赖没下完（{ex.Message}），首次启动时会继续补下。");
        }

        return newId;
    }

    /// <summary>校验安装器缓存的 client jar 是否可用，坏了就删掉</summary>
    private void VerifyLoaderClientJar(string loader, string mcVersion, string loaderVersion, IProgress<string> log)
    {
        var path = loader == "forge"
            ? Path.Combine(_settings.LibrariesDir, "net", "minecraftforge", "forge",
                $"{mcVersion}-{loaderVersion}", $"forge-{mcVersion}-{loaderVersion}-client.jar")
            : Path.Combine(_settings.LibrariesDir, "net", "neoforged", "neoforge",
                loaderVersion, $"neoforge-{loaderVersion}-client.jar");

        if (!File.Exists(path)) return;

        var broken = false;
        try
        {
            using (var zip = ZipFile.OpenRead(path))
            {
                if (zip.Entries.Any(e => e.FullName == "net/minecraft/client/Minecraft.class"))
                {
                    log.Report($"{DisplayName(loader)} 的 client jar 可复用（{zip.Entries.Count} 个条目）。");
                    return;
                }
                broken = true;
                log.Report($"{DisplayName(loader)} 的 client jar 里没有原版类（net/minecraft/client/Minecraft.class），判定残缺，删除后重新生成。");
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            broken = true;
            log.Report($"{DisplayName(loader)} 的 client jar 打不开（{ex.Message}），删除后重新生成。");
        }

        if (!broken) return;
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            log.Report($"删除残缺的 client jar 失败（不影响继续安装）：{ex.Message}");
        }
    }

    /// <summary>确保 launcher_profiles.json 存在</summary>
    private static void EnsureLauncherProfiles(string gameDir)
    {
        Directory.CreateDirectory(gameDir);
        var path = Path.Combine(gameDir, "launcher_profiles.json");
        if (File.Exists(path)) return;

        File.WriteAllText(path, """
        {
          "profiles": {},
          "settings": {
            "enableSnapshots": false,
            "enableAdvanced": false,
            "keepLauncherOpen": false,
            "showMenu": false
          },
          "version": 3
        }
        """);
    }

    /// <summary>按安装器约定的版本 id 命名规则找已装好的目录（重复安装时用）</summary>
    private string FindLoaderVersionDir(string loader, string mcVersion, string loaderVersion)
    {
        var candidates = loader == "forge"
            ? new[] { $"{mcVersion}-forge-{loaderVersion}", $"forge-{loaderVersion}-{mcVersion}" }
            : new[] { $"neoforge-{loaderVersion}", $"{mcVersion}-neoforge-{loaderVersion}" };

        foreach (var id in candidates)
        {
            if (File.Exists(Path.Combine(_settings.VersionsDir, id, id + ".json"))) return id;
        }
        return "";
    }

    private static async Task<int> RunInstallerAsync(string javaPath, string jarPath, string gameDir,
        string? mirror, IProgress<string> log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = javaPath,
            WorkingDirectory = gameDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-jar");
        psi.ArgumentList.Add(jarPath);
        psi.ArgumentList.Add("--installClient");
        psi.ArgumentList.Add(gameDir);
        if (!string.IsNullOrEmpty(mirror))
        {
            psi.ArgumentList.Add("--mirror");
            psi.ArgumentList.Add(mirror);
        }

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Report(e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);
        return proc.ExitCode;
    }

    private HashSet<string> SnapshotVersions()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(_settings.VersionsDir)) return set;
        foreach (var d in Directory.GetDirectories(_settings.VersionsDir)) set.Add(Path.GetFileName(d));
        return set;
    }

    /// <summary>找出安装器新写入的版本目录（含同名 json 的最新一个）</summary>
    private string DiffVersions(HashSet<string> before)
    {
        if (!Directory.Exists(_settings.VersionsDir)) return "";

        var created = Directory.GetDirectories(_settings.VersionsDir)
            .Select(d => (Name: Path.GetFileName(d), Time: Directory.GetCreationTimeUtc(d)))
            .Where(x => !before.Contains(x.Name))
            .Where(x => File.Exists(Path.Combine(_settings.VersionsDir, x.Name, x.Name + ".json")))
            .OrderByDescending(x => x.Time)
            .ToList();

        return created.Count > 0 ? created[0].Name : "";
    }

    // ===== 辅助 =====

    /// <summary>meta / 配置 JSON 的 GET：官方不通自动换 BMCLAPI 的 fabric-meta / quilt-meta 镜像。</summary>
    private static async Task<string> GetMetaStringAsync(string url, CancellationToken ct)
    {
        var candidates = new List<string> { url };
        foreach (var f in DownloadMirror.OfficialFallbacks(url))
            if (!candidates.Contains(f)) candidates.Add(f);

        Exception? last = null;
        foreach (var u in candidates)
        {
            try
            {
                return await Http.GetStringAsync(u, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = ex;
            }
        }
        throw last!;
    }

    /// <summary>NeoForge 的 beta / prerelease / alpha 一律当测试版</summary>
    private static bool IsNeoForgeStable(string version) =>
        !version.Contains("beta", StringComparison.OrdinalIgnoreCase)
        && !version.Contains("prerelease", StringComparison.OrdinalIgnoreCase)
        && !version.Contains("alpha", StringComparison.OrdinalIgnoreCase);

    /// <summary>Forge 官方推荐的构建号（BMCLAPI 的 /forge/promos）。优先 {mc}-recommended。</summary>
    private async Task<string> GetForgeRecommendedAsync(string mcVersion, CancellationToken ct)
    {
        try
        {
            var text = await GetMetaStringAsync($"{BmclapiForge}/promos", ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return "";

            string? latest = null;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                // 有些条目是 {"name":"…","build":null}：不先看 ValueKind 直接 TryGetProperty 会抛
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("name", out var n)) continue;
                if (!el.TryGetProperty("build", out var build) || build.ValueKind != JsonValueKind.Object) continue;
                if (!build.TryGetProperty("version", out var v)) continue;

                var name = n.GetString() ?? "";
                var version = v.GetString();
                if (string.IsNullOrWhiteSpace(version)) continue;

                if (name.Equals($"{mcVersion}-recommended", StringComparison.OrdinalIgnoreCase))
                    return version!;
                if (name.Equals($"{mcVersion}-latest", StringComparison.OrdinalIgnoreCase))
                    latest = version;
            }
            return latest ?? "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>NeoForge 在某个游戏版本下可用的版本列表（BMCLAPI /neoforge/list/:mcversion），失败返回空</summary>
    private async Task<List<string>> GetNeoForgeListAsync(string mcVersion, CancellationToken ct)
    {
        var list = new List<string>();
        try
        {
            var text = await GetMetaStringAsync($"{DownloadMirror.BmclapRoot}/neoforge/list/{mcVersion}", ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                var version = el.ValueKind == JsonValueKind.String
                    ? el.GetString()
                    : el.ValueKind == JsonValueKind.Object && el.TryGetProperty("version", out var v)
                        ? v.GetString()
                        : null;
                if (!string.IsNullOrWhiteSpace(version)) list.Add(version!);
            }
        }
        catch
        {
            // 拿不到就让调用方回落到 maven-metadata
        }
        return list;
    }

    /// <summary>NeoForge 安装器直链：list 接口的 installerPath</summary>
    private async Task<string?> GetNeoForgeInstallerUrlAsync(string mcVersion, string loaderVersion, CancellationToken ct)
    {
        try
        {
            var text = await GetMetaStringAsync($"{DownloadMirror.BmclapRoot}/neoforge/list/{mcVersion}", ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("version", out var v) || v.GetString() != loaderVersion) continue;
                if (!el.TryGetProperty("installerPath", out var p)) continue;

                var path = p.GetString();
                if (string.IsNullOrWhiteSpace(path)) return null;
                return DownloadMirror.BmclapRoot + (path!.StartsWith('/') ? path : "/" + path);
            }
        }
        catch
        {
            // 回落调用方原有的 maven 拼路径
        }
        return null;
    }

    /// <summary>Forge 安装器 jar 的 SHA1（/forge/minecraft/:id 里 files[category=installer, format=jar].hash）</summary>
    private async Task<string?> GetForgeInstallerSha1Async(string mcVersion, string loaderVersion, CancellationToken ct)
    {
        try
        {
            var text = await GetMetaStringAsync($"{BmclapiForge}/minecraft/{mcVersion}", ct);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                if (!el.TryGetProperty("version", out var v) || v.GetString() != loaderVersion) continue;
                if (!el.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array) return null;

                foreach (var f in files.EnumerateArray())
                {
                    var format = f.TryGetProperty("format", out var fo) ? fo.GetString() : null;
                    var category = f.TryGetProperty("category", out var ca) ? ca.GetString() : null;
                    if (format != "jar" || category != "installer") continue;

                    var hash = f.TryGetProperty("hash", out var h) ? h.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(hash)) return hash;
                }
                return null;
            }
        }
        catch
        {
            // 拿不到 SHA1 就不校验
        }
        return null;
    }

    private async Task<List<string>> GetNeoForgeVersionsAsync(CancellationToken ct)
    {
        Exception? last = null;
        _neoForgeFromMirror = false;

        // 官方源先试，连不上（国内很常见）再走 BMCLAPI 的 maven 代理
        foreach (var baseUrl in new[] { NeoForgeMaven, NeoForgeMavenMirror })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var xml = await Http.GetStringAsync($"{baseUrl}/maven-metadata.xml", timeout.Token);
                var doc = XDocument.Parse(xml);
                var ns = doc.Root?.Name.Namespace;
                var node = ns == null || ns == XNamespace.None
                    ? doc.Descendants("version").ToList()
                    : doc.Descendants(ns + "version").ToList();

                var list = node.Select(e => e.Value.Trim())
                               .Where(v => v.Length > 0 && char.IsDigit(v[0]))
                               .OrderByDescending(VersionOrder)
                               .ToList();
                if (list.Count > 0)
                {
                    _neoForgeFromMirror = baseUrl == NeoForgeMavenMirror;
                    return list;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = ex;
            }
        }

        throw new InvalidOperationException(
            "NeoForge 版本列表获取失败（官方 maven.neoforged.net 与 BMCLAPI 镜像都不通）：" + (last?.Message ?? "无响应"));
    }

    /// <summary>NeoForge 版本号 → MC 版本。旧格式 20.4.146 → 1.20.4、21.0.x → 1.21；</summary>
    private static string NeoForgeToMc(string v)
    {
        var p = v.Split('.');
        if (p.Length < 2) return "";
        if (!int.TryParse(p[0], out var a) || !int.TryParse(p[1], out var b)) return "";

        if (a >= 25) return $"{a}.{b}";          // 26.1.2.124 → 26.1
        return b == 0 ? $"1.{a}" : $"1.{a}.{b}"; // 20.4.146 → 1.20.4 / 21.0.115 → 1.21
    }

    private static bool NeoForgeMatches(string v, string mc) => NeoForgeToMc(v) == mc;

    private static List<string> ParseStringOrObjectArray(string json)
    {
        var list = new List<string>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var v = el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Object => el.TryGetProperty("mcversion", out var p)
                    ? p.GetString()
                    : el.TryGetProperty("version", out var p2) ? p2.GetString() : null,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(v)) list.Add(v!);
        }
        return list;
    }

    /// <summary>版本号排序键：把 1.20.4 / 20.4.146 之类解析成可比较的整数</summary>
    private static long VersionOrder(string v)
    {
        var parts = (v ?? "").Split('.');
        long key = 0;
        for (var i = 0; i < 4; i++)
        {
            key = key * 1000 + (i < parts.Length && int.TryParse(parts[i], out var n) ? n : 0);
        }
        return key;
    }

    private sealed class Mapped : IProgress<double>
    {
        private readonly IProgress<double> _inner;
        private readonly double _start;
        private readonly double _span;

        public Mapped(IProgress<double> inner, double start, double end)
        {
            _inner = inner;
            _start = start;
            _span = end - start;
        }

        public void Report(double value) => _inner.Report(_start + _span * Math.Clamp(value, 0, 100) / 100.0);
    }

    private sealed class GameVersionEntry
    {
        public string Version { get; set; } = "";
        public bool Stable { get; set; }
    }

    private sealed class LoaderEntry
    {
        public LoaderSub? Loader { get; set; }
        public LoaderSub? Intermediary { get; set; }
    }

    private sealed class LoaderSub
    {
        public string? Version { get; set; }
        public bool Stable { get; set; }
    }
}
