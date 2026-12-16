namespace CometLauncher.Services;

/// <summary>下载源镜像管理（官方 / BMCLAPI）。BMCLAPI 承诺 100% 兼容官方目录结构，故按域名整体替换。</summary>
public static class DownloadMirror
{
    public const string Official = "官方";
    public const string Bmclapi = "BMCLAPI";

    /// <summary>自动：启动时实测官方 / BMCLAPI 哪个快就用哪个</summary>
    public const string Auto = "自动";

    private const string MojangManifest = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";
    private const string BmclapManifest = "https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json";

    private const string MojangResources = "https://resources.download.minecraft.net/";
    private const string BmclapResources = "https://bmclapi2.bangbang93.com/assets/";

    private const string MojangLibraries = "https://libraries.minecraft.net/";
    private const string BmclapLibraries = "https://bmclapi2.bangbang93.com/maven/";

    private const string NeoForgeMavenRoot = "https://maven.neoforged.net/releases/";
    private const string ForgeMavenRoot = "https://maven.minecraftforge.net/";

    private const string FabricMetaRoot = "https://meta.fabricmc.net/";
    private const string QuiltMetaRoot = "https://meta.quiltmc.org/";
    private const string BmclapFabricMeta = "https://bmclapi2.bangbang93.com/fabric-meta/";
    private const string BmclapQuiltMeta = "https://bmclapi2.bangbang93.com/quilt-meta/";

    /// <summary>Fabric 自己的 maven（fabric-loader / intermediary / mixin 等库文件）</summary>
    private const string FabricMavenRoot = "https://maven.fabricmc.net/";

    /// <summary>老 Forge 的 maven 入口（和 maven.minecraftforge.net 是同一套仓库，路径前缀不同）</summary>
    private const string ForgeFilesMavenRoot = "https://files.minecraftforge.net/maven/";

    public const string BmclapRoot = "https://bmclapi2.bangbang93.com";

    /// <summary>客户端 jar 的 BMCLAPI 直连地址（文档里的 <c>/version/:version/:category</c>）。</summary>
    public static string VersionClientUrl(string versionId) =>
        $"{BmclapRoot}/version/{Uri.EscapeDataString(versionId)}/client";

    /// <summary>Modrinth 的模组文件 CDN</summary>
    public const string ModrinthCdnRoot = "https://cdn.modrinth.com";

    /// <summary>自定义模组镜像前缀（设置里填，留空 = 不用），用来替换 https://cdn.modrinth.com。</summary>
    public static string? CustomModMirror { get; set; }

    private const string ModrinthCdn = ModrinthCdnRoot;

    /// <summary>CurseForge 的两套文件前端，路径规则一致，可互换</summary>
    private const string CurseEdge = "https://edge.forgecdn.net";
    private const string CurseMedia = "https://mediafilez.forgecdn.net";

    /// <summary>把 Mojang 官方 URL 换成 BMCLAPI 镜像 URL（域名整体替换，路径保持 100% 兼容）</summary>
    public static string MirrorUrl(string url, string source)
    {
        if (source != Bmclapi) return url;

        if (url.Contains("resources.download.minecraft.net"))
            return url.Replace(MojangResources, BmclapResources);
        if (url.Contains("libraries.minecraft.net"))
            return url.Replace(MojangLibraries, BmclapLibraries);

        // 加载器 maven 走 BMCLAPI 镜像
        if (url.StartsWith(NeoForgeMavenRoot, StringComparison.OrdinalIgnoreCase))
            return BmclapLibraries + url.Substring(NeoForgeMavenRoot.Length);
        if (url.StartsWith(ForgeMavenRoot, StringComparison.OrdinalIgnoreCase))
            return BmclapLibraries + url.Substring(ForgeMavenRoot.Length);

        // piston-data / piston-meta / launchermeta / launcher 一律替换域名为 bmclapi2
        foreach (var domain in new[]
        {
            "https://piston-data.mojang.com",
            "https://piston-meta.mojang.com",
            "https://launchermeta.mojang.com",
            "https://launcher.mojang.com",
        })
        {
            if (url.StartsWith(domain))
                return "https://bmclapi2.bangbang93.com" + url.Substring(domain.Length);
        }

        return url;
    }

    public static string VersionManifestUrl(string source) =>
        source == Bmclapi ? BmclapManifest : MojangManifest;

    /// <summary>主资源库前缀（assets）</summary>
    public static string AssetsBase(string source) =>
        source == Bmclapi ? BmclapResources : MojangResources;

    /// <summary>库文件前缀（libraries）</summary>
    public static string LibraryBase(string source) =>
        source == Bmclapi ? BmclapLibraries : MojangLibraries;

    /// <summary>「自动」模式测速出来的结果（官方 / BMCLAPI），只测一次</summary>
    public static string? AutoChoice { get; private set; }

    private static Task<string>? _autoProbe;

    /// <summary>把配置里的下载源解析成实际要用的源。</summary>
    public static Task<string> ResolveSourceAsync(string configured)
    {
        if (configured == Bmclapi) return Task.FromResult(Bmclapi);
        if (configured != Auto) return Task.FromResult(Official);
        return _autoProbe ??= Task.Run(ProbeBestSourceAsync);
    }

    private static async Task<string> ProbeBestSourceAsync()
    {
        // 两边都提供的同一个文件：版本清单（几百 KB，顺便能看出一点带宽差）
        var officialTask = FileDownloader.ProbeAsync(MojangManifest);
        var mirrorTask = FileDownloader.ProbeAsync(BmclapManifest);
        var ms = await Task.WhenAll(officialTask, mirrorTask);

        LogHub.Write($"[下载源] 测速：官方 {Describe(ms[0])}，BMCLAPI {Describe(ms[1])}");

        var best = (ms[0], ms[1]) switch
        {
            (-1, -1) => Official,
            (-1, _) => Bmclapi,
            (_, -1) => Official,
            // 国内带宽优先：BMCLAPI 不比官方慢太多就用镜像（官方在国内容易只有一两百 KB/s）
            var (o, m) => m <= o * 2 ? Bmclapi : Official
        };

        AutoChoice = best;
        LogHub.Write($"[下载源] 自动选择：{best}");
        return best;
    }

    private static string Describe(long ms) => ms < 0 ? "不可用" : $"{ms} ms";

    /// <summary>备用地址（镜像 ↔ 官方）</summary>
    public static IEnumerable<string> OfficialFallbacks(string url)
    {
        // ---- BMCLAPI 的 /v1/objects/… 与 /version/*.json → 官方 ----
        // 老版本 / 愚人节版 client.jar 的官方地址：launcher.mojang.com、piston-data.mojang.com
        if (url.StartsWith(BmclapRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            var rel = url.Substring(BmclapRoot.Length);
            if (rel.StartsWith("/v1/objects/", StringComparison.OrdinalIgnoreCase))
            {
                yield return "https://piston-data.mojang.com" + rel;
                yield return "https://launcher.mojang.com" + rel;   // 2015 年以前的版本定义用这个域名
            }
            else if (rel.StartsWith("/version/", StringComparison.OrdinalIgnoreCase)
                     && rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                yield return "https://piston-meta.mojang.com" + rel;   // 版本定义 json
            }
            else if (rel.StartsWith("/v1/packages/", StringComparison.OrdinalIgnoreCase))
            {
                // 现代版本定义（版本清单里直接给的是 piston-meta 的 /v1/packages/<sha1>/<ver>.json）。
                // BMCLAPI 镜像的同一路径偶尔会解析到挂掉的 CDN 节点，必须能退回官方，否则一次解析失败就整包安装失败。
                yield return "https://piston-meta.mojang.com" + rel;
            }
        }

        // ---- 加载器 maven：官方 ↔ BMCLAPI maven 代理 ----
        if (url.StartsWith(NeoForgeMavenRoot, StringComparison.OrdinalIgnoreCase))
        {
            // NeoForge 下载失败后自动改走 BMCLAPI 的 maven 代理
            yield return BmclapLibraries + url.Substring(NeoForgeMavenRoot.Length);
        }
        else if (url.StartsWith(ForgeMavenRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapLibraries + url.Substring(ForgeMavenRoot.Length);
        }
        else if (url.StartsWith(BmclapLibraries, StringComparison.OrdinalIgnoreCase))
        {
            var rel = url.Substring(BmclapLibraries.Length);
            // 镜像路径还原到原仓库，不当成 Mojang libraries
            if (rel.StartsWith("net/neoforged/", StringComparison.OrdinalIgnoreCase))
                yield return NeoForgeMavenRoot + rel;
            else if (rel.StartsWith("net/minecraftforge/", StringComparison.OrdinalIgnoreCase))
                yield return ForgeMavenRoot + rel;
            else if (rel.StartsWith("net/fabricmc/", StringComparison.OrdinalIgnoreCase))
                yield return FabricMavenRoot + rel;   // fabric 的库在 Mojang 仓库里不存在，回落要回原仓库
            else
                yield return MojangLibraries + rel;
        }
        else if (url.Contains("bmclapi2.bangbang93.com/assets/"))
        {
            yield return url.Replace("https://bmclapi2.bangbang93.com/assets/", "https://resources.download.minecraft.net/");
        }
        else if (url.Equals(BmclapManifest, StringComparison.OrdinalIgnoreCase))
        {
            yield return MojangManifest;
        }

        // ---- Mojang 官方库 / 资源 / 元数据 → BMCLAPI ----
        // 单文件卡顿时自动落到 BMCLAPI
        if (url.StartsWith(MojangLibraries, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapLibraries + url.Substring(MojangLibraries.Length);
        }
        else if (url.StartsWith(MojangResources, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapResources + url.Substring(MojangResources.Length);
        }
        else
        {
            foreach (var from in new[]
            {
                "https://piston-data.mojang.com",
                "https://piston-meta.mojang.com",
                "https://launchermeta.mojang.com",
            })
            {
                if (url.StartsWith(from, StringComparison.OrdinalIgnoreCase))
                {
                    yield return "https://bmclapi2.bangbang93.com" + url.Substring(from.Length);
                    break;
                }
            }
        }

        // ---- Fabric / Quilt 的 meta（版本列表、loader profile json）→ BMCLAPI ----
        if (url.StartsWith(FabricMetaRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapFabricMeta + url.Substring(FabricMetaRoot.Length);
        }
        else if (url.StartsWith(QuiltMetaRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapQuiltMeta + url.Substring(QuiltMetaRoot.Length);
        }

        // ---- Fabric / 老 Forge 的 maven → BMCLAPI 的 /maven ----
        // Quilt 的 maven 不走官方候选
        if (url.StartsWith(FabricMavenRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapLibraries + url.Substring(FabricMavenRoot.Length);
        }
        else if (url.StartsWith(ForgeFilesMavenRoot, StringComparison.OrdinalIgnoreCase))
        {
            yield return BmclapLibraries + url.Substring(ForgeFilesMavenRoot.Length);
        }

        // ---- Modrinth 模组文件 → 用户自己填的镜像（路径规则与官方 CDN 一致）----
        if (CustomModMirror is { Length: > 0 } mirror
            && url.StartsWith(ModrinthCdn + "/", StringComparison.OrdinalIgnoreCase))
        {
            yield return mirror.TrimEnd('/') + url.Substring(ModrinthCdn.Length);
        }

        // ---- CurseForge 模组文件：edge ↔ mediafilez ----
        if (url.StartsWith(CurseEdge + "/", StringComparison.OrdinalIgnoreCase))
        {
            yield return CurseMedia + url.Substring(CurseEdge.Length);
        }
        else if (url.StartsWith(CurseMedia + "/", StringComparison.OrdinalIgnoreCase))
        {
            yield return CurseEdge + url.Substring(CurseMedia.Length);
        }
    }
}
