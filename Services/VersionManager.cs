using System.Net.Http;
using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>Minecraft 版本管理：本地扫描 + 清单 + 版本 JSON 下载</summary>
public class VersionManager
{
    private readonly AppSettings _settings;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public VersionManager(AppSettings settings) => _settings = settings;

    /// <summary>扫描本地已安装版本</summary>
    public List<LocalVersion> ScanLocal()
    {
        var list = new List<LocalVersion>();
        var dir = _settings.VersionsDir;
        if (!Directory.Exists(dir)) return list;

        foreach (var d in Directory.GetDirectories(dir))
        {
            var name = Path.GetFileName(d);
            var json = Path.Combine(d, name + ".json");
            if (!File.Exists(json)) continue;
            try
            {
                var vj = JsonSerializer.Deserialize<VersionJson>(File.ReadAllText(json))!;
                list.Add(new LocalVersion
                {
                    Id = vj.Id,
                    Type = vj.Type,
                    LaunchTime = Directory.GetLastWriteTime(d)
                });
            }
            catch { /* 跳过损坏的版本 */ }
        }
        return list.OrderByDescending(x => x.LaunchTime).ToList();
    }

    /// <summary>获取远程版本清单</summary>
    public async Task<VersionManifest> GetManifestAsync(IProgress<string>? log = null)
    {
        var source = await DownloadMirror.ResolveSourceAsync(_settings.DownloadSource);
        var url = DownloadMirror.VersionManifestUrl(source);
        log?.Report($"获取版本清单：{url}");
        var json = await GetStringAsync(url, log);
        return JsonSerializer.Deserialize<VersionManifest>(json) ?? new VersionManifest();
    }

    /// <summary>文本下载（清单 / 版本 JSON）：官方慢了就自动换镜像。</summary>
    private static async Task<string> GetStringAsync(string url, IProgress<string>? log)
    {
        var candidates = new List<string> { url };
        foreach (var f in DownloadMirror.OfficialFallbacks(url))
            if (!candidates.Contains(f)) candidates.Add(f);

        Exception? last = null;
        foreach (var u in candidates)
        {
            try
            {
                return await Http.GetStringAsync(u);
            }
            catch (Exception ex)
            {
                last = ex;
                log?.Report($"下载失败（{u}）：{ex.Message}");
            }
        }
        throw new InvalidOperationException(last?.Message ?? "没有可用的下载源", last);
    }

    /// <summary>下载单个版本的 JSON 定义文件</summary>
    public async Task<VersionJson> DownloadVersionJsonAsync(ManifestVersion mv, IProgress<string>? log = null)
    {
        var source = await DownloadMirror.ResolveSourceAsync(_settings.DownloadSource);
        var url = DownloadMirror.MirrorUrl(mv.Url, source);
        log?.Report($"下载版本定义 {mv.Id}");
        var json = await GetStringAsync(url, log);
        var vj = JsonSerializer.Deserialize<VersionJson>(json) ?? new VersionJson();

        // 保存到本地：id 来自远端 JSON，净化校验防路径穿越（异常时回退清单里的 mv.Id）
        var safeId = !string.IsNullOrWhiteSpace(vj.Id)
                     && Path.GetFileName(vj.Id) == vj.Id
                     && vj.Id.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? vj.Id
            : mv.Id;
        vj.Id = safeId;
        var dir = Path.Combine(_settings.VersionsDir, safeId);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, safeId + ".json"), json);
        return vj;
    }

    /// <summary>读取本地某版本的 JSON 定义</summary>
    public VersionJson? LoadLocal(string id)
    {
        var path = Path.Combine(_settings.VersionsDir, id, id + ".json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<VersionJson>(File.ReadAllText(path));
    }
}