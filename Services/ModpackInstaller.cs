using System.IO.Compression;
using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>整合包安装：Modrinth .mrpack 与 CurseForge manifest 两种格式</summary>
public class ModpackInstaller
{
    private readonly AppSettings _settings;
    private readonly VersionManager _versions;
    private readonly ModLoaderInstaller _loaders;
    private readonly CurseForgeService _curseforge;
    private readonly FileDownloader _downloader = new();

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public ModpackInstaller(AppSettings settings, VersionManager versions,
        ModLoaderInstaller loaders, CurseForgeService curseforge)
    {
        _settings = settings;
        _versions = versions;
        _loaders = loaders;
        _curseforge = curseforge;
    }

    /// <summary>安装整合包，返回创建出的实例（含版本 id）</summary>
    public async Task<Instance> InstallAsync(string zipPath, string instanceName, string javaPath,
        IProgress<string> log, IProgress<double> progress, CancellationToken ct = default)
    {
        if (!File.Exists(zipPath)) throw new FileNotFoundException("整合包文件不存在：" + zipPath);

        var tempDir = Path.Combine(Path.GetTempPath(), "CometWorld", "modpack",
            FileDownloader.SanitizeFileName(instanceName));
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        Directory.CreateDirectory(tempDir);

        progress.Report(5);
        log.Report("解压整合包…");
        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, tempDir, true), ct);

        var mrpackIndex = Path.Combine(tempDir, "modrinth.index.json");
        var curseManifest = Path.Combine(tempDir, "manifest.json");

        var instance = File.Exists(mrpackIndex)
            ? await InstallMrpackAsync(tempDir, instanceName, javaPath, log, progress, ct)
            : File.Exists(curseManifest)
                ? await InstallCurseAsync(tempDir, instanceName, javaPath, log, progress, ct)
                : throw new InvalidOperationException("无法识别的整合包格式（缺少 modrinth.index.json 或 manifest.json）。");

        // 设置里没勾「保留下载完的游戏文件」就顺手把解压出来的临时目录清掉
        if (!_settings.KeepDownloadedFiles)
        {
            try
            {
                Directory.Delete(tempDir, true);
                log.Report("已清理整合包临时文件。");
            }
            catch (Exception ex)
            {
                log.Report("清理临时文件失败：" + ex.Message);
            }
        }

        return instance;
    }

    // ===================== Modrinth =====================

    private async Task<Instance> InstallMrpackAsync(string tempDir, string instanceName, string javaPath,
        IProgress<string> log, IProgress<double> progress, CancellationToken ct)
    {
        var index = JsonSerializer.Deserialize<MrpackIndex>(
            await File.ReadAllTextAsync(Path.Combine(tempDir, "modrinth.index.json"), ct), Json)
                    ?? throw new InvalidOperationException("modrinth.index.json 解析失败。");

        var packName = string.IsNullOrWhiteSpace(index.Name) ? instanceName : index.Name;
        var mc = index.MinecraftVersion;
        if (string.IsNullOrWhiteSpace(mc))
            throw new InvalidOperationException("整合包未声明 Minecraft 版本。");

        log.Report($"整合包：{packName}（Minecraft {mc}）");

        // 关闭版本隔离时整合包装进公共游戏目录
        var gameDir = _settings.IsolationPolicy != AppSettings.IsolationNone
            ? Path.Combine(_settings.InstancesDir, FileDownloader.SanitizeFileName(instanceName))
            : _settings.GameDirectory;
        Directory.CreateDirectory(gameDir);

        // 1. overrides 覆盖文件
        var overrides = Path.Combine(tempDir, "overrides");
        if (Directory.Exists(overrides))
        {
            log.Report("写入 overrides 覆盖文件…");
            await Task.Run(() => CopyDirectory(overrides, gameDir), ct);
        }
        var clientOverrides = Path.Combine(tempDir, "client-overrides");
        if (Directory.Exists(clientOverrides))
            await Task.Run(() => CopyDirectory(clientOverrides, gameDir), ct);

        progress.Report(15);

        // 2. 下载文件
        var files = index.Files.Where(f => f.IsClientSide).ToList();
        var total = files.Count;
        var done = 0;
        log.Report($"下载 {total} 个整合包文件…");

        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (f, token) =>
            {
                var url = f.Downloads.FirstOrDefault();
                if (string.IsNullOrWhiteSpace(url)) return;

                var dest = SafeCombine(gameDir, f.Path);
                if (dest == null) return;

                await _downloader.DownloadFileAsync(url, dest, f.Sha1, null, log, token);
                var pct = (int)(Interlocked.Increment(ref done) * 100.0 / Math.Max(total, 1));
                progress.Report(15 + pct * 0.55);
            });

        progress.Report(72);

        // 3. 原版 + 加载器
        var nativesDir = _settings.IsolationPolicy != AppSettings.IsolationNone
            ? Path.Combine(gameDir, "natives")
            : _settings.NativesDir;
        Directory.CreateDirectory(nativesDir);
        await EnsureMinecraftAsync(mc, gameDir, nativesDir, log, progress, ct);

        var (loader, loaderVersion) = index.LoaderInfo;
        var versionId = mc;
        if (!string.IsNullOrEmpty(loader))
        {
            var normalized = loader switch
            {
                "fabric-loader" => "fabric",
                "quilt-loader" => "quilt",
                _ => loader
            };
            log.Report($"安装加载器 {normalized} {loaderVersion}…");
            versionId = await _loaders.InstallAsync(normalized, mc, loaderVersion, javaPath, log, progress, ct);
        }

        progress.Report(98);

        var instance = new Instance
        {
            Name = FileDownloader.SanitizeFileName(instanceName),
            McVersion = mc,
            Loader = loader switch
            {
                "fabric-loader" => "fabric",
                "quilt-loader" => "quilt",
                _ => string.IsNullOrEmpty(loader) ? "" : loader
            },
            LoaderVersion = loaderVersion,
            VersionId = versionId,
            CreatedAt = DateTime.Now
        };
        return instance;
    }

    // ===================== CurseForge =====================

    private async Task<Instance> InstallCurseAsync(string tempDir, string instanceName, string javaPath,
        IProgress<string> log, IProgress<double> progress, CancellationToken ct)
    {
        var manifest = JsonSerializer.Deserialize<CurseManifest>(
            await File.ReadAllTextAsync(Path.Combine(tempDir, "manifest.json"), ct), Json)
                      ?? throw new InvalidOperationException("manifest.json 解析失败。");

        var mc = manifest.Minecraft?.Version ?? "";
        if (string.IsNullOrWhiteSpace(mc))
            throw new InvalidOperationException("整合包未声明 Minecraft 版本。");

        log.Report($"整合包：{manifest.Name}（Minecraft {mc}）");

        // 关闭版本隔离时整合包装进公共游戏目录
        var gameDir = _settings.IsolationPolicy != AppSettings.IsolationNone
            ? Path.Combine(_settings.InstancesDir, FileDownloader.SanitizeFileName(instanceName))
            : _settings.GameDirectory;
        Directory.CreateDirectory(gameDir);

        var overrides = Path.Combine(tempDir, "overrides");
        if (Directory.Exists(overrides))
        {
            log.Report("写入 overrides 覆盖文件…");
            await Task.Run(() => CopyDirectory(overrides, gameDir), ct);
        }

        progress.Report(15);

        var files = manifest.Files.Where(f => f.FileId > 0).ToList();
        var total = files.Count;
        var done = 0;
        var modsDir = Path.Combine(gameDir, "mods");
        Directory.CreateDirectory(modsDir);
        log.Report($"下载 {total} 个模组文件…");

        await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct },
            async (f, token) =>
            {
                try
                {
                    var url = await _curseforge.GetFileDownloadUrlAsync(f.ProjectId, f.FileId, token);
                    if (string.IsNullOrWhiteSpace(url)) return;

                    var name = FileDownloader.SanitizeFileName(Path.GetFileName(new Uri(url).LocalPath));
                    if (name is "" or "download") name = $"{f.ProjectId}-{f.FileId}.jar";
                    await _downloader.DownloadFileAsync(url, Path.Combine(modsDir, name), null, null, log, token);
                }
                catch (Exception ex)
                {
                    log.Report($"模组 {f.ProjectId}/{f.FileId} 下载失败：{ex.Message}");
                }

                var pct = (int)(Interlocked.Increment(ref done) * 100.0 / Math.Max(total, 1));
                progress.Report(15 + pct * 0.55);
            });

        progress.Report(72);

        var nativesDir = _settings.IsolationPolicy != AppSettings.IsolationNone
            ? Path.Combine(gameDir, "natives")
            : _settings.NativesDir;
        Directory.CreateDirectory(nativesDir);
        await EnsureMinecraftAsync(mc, gameDir, nativesDir, log, progress, ct);

        var loaderId = manifest.Minecraft?.ModLoaders?.FirstOrDefault(x => x.Primary)
                       ?.Id ?? manifest.Minecraft?.ModLoaders?.FirstOrDefault()?.Id ?? "";

        var (loader, loaderVersion) = ParseCurseLoader(loaderId);
        var versionId = mc;
        if (!string.IsNullOrEmpty(loader))
        {
            log.Report($"安装加载器 {loader} {loaderVersion}…");
            versionId = await _loaders.InstallAsync(loader, mc, loaderVersion, javaPath, log, progress, ct);
        }

        progress.Report(98);

        return new Instance
        {
            Name = FileDownloader.SanitizeFileName(instanceName),
            McVersion = mc,
            Loader = loader,
            LoaderVersion = loaderVersion,
            VersionId = versionId,
            CreatedAt = DateTime.Now
        };
    }

    /// <summary>解析 CurseForge 的 modLoaders id，如 forge-1.20.1-47.1.0 / fabric-loader-0.15.0-1.20.1</summary>
    public static (string Loader, string Version) ParseCurseLoader(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return ("", "");
        var parts = id.Split('-');
        if (parts.Length < 2) return ("", "");

        // forge-1.20.1-47.1.0：版本在最后
        if (parts[0].Equals("forge", StringComparison.OrdinalIgnoreCase))
            return ("forge", parts[^1]);

        // neoforge-1.20.4-20.4.146 或 neoforge-20.4.146
        if (parts[0].Equals("neoforge", StringComparison.OrdinalIgnoreCase))
            return ("neoforge", parts[^1]);

        // fabric-loader-0.15.0-1.20.1 / quilt-loader-0.24.0-1.20.1
        if (parts.Length >= 3 && parts[0].Equals("fabric", StringComparison.OrdinalIgnoreCase))
            return ("fabric", parts[2]);
        if (parts.Length >= 3 && parts[0].Equals("quilt", StringComparison.OrdinalIgnoreCase))
            return ("quilt", parts[2]);

        return ("", "");
    }

    // ===================== 公共辅助 =====================

    private async Task EnsureMinecraftAsync(string mc, string gameDir, string nativesDir,
        IProgress<string> log, IProgress<double> progress, CancellationToken ct)
    {
        if (_versions.LoadLocal(mc) == null)
        {
            log.Report($"下载 Minecraft {mc} 版本定义…");
            var manifest = await _versions.GetManifestAsync(log);
            var mv = manifest.Versions.FirstOrDefault(v => v.Id == mc)
                     ?? throw new InvalidOperationException($"版本清单中没有 {mc}。");
            await _versions.DownloadVersionJsonAsync(mv, log);
        }

        progress.Report(78);
        log.Report($"安装 Minecraft {mc} 主文件与依赖…");
        // 主文件与依赖占本阶段的 78~96
        var launcher = new MinecraftLauncher(_settings, log, new Mapped(progress, 78, 96), ct, gameDir, nativesDir);
        await launcher.InstallAsync(mc);
    }

    /// <summary>把 0~100 的局部进度映射到整体进度区间 [start, end]</summary>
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

    /// <summary>把整合包内的相对路径安全拼到游戏目录下（拒绝 .. 与绝对路径）</summary>
    private static string? SafeCombine(string gameDir, string relative)
    {
        var rel = (relative ?? "").Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..")) return null;

        var full = Path.GetFullPath(Path.Combine(gameDir, rel));
        var root = Path.GetFullPath(gameDir);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static void CopyDirectory(string source, string dest)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(dest, dir.Substring(source.Length).TrimStart('\\', '/')));

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dest, file.Substring(source.Length).TrimStart('\\', '/'));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, true);
            }
            catch
            {
                // 单个文件复制失败不中断整体安装
            }
        }
    }
}
