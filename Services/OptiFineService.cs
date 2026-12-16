using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>高清修复 OptiFine，统一走 BMCLAPI 镜像</summary>
public class OptiFineService
{
    private const string Base = "https://bmclapi2.bangbang93.com";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    static OptiFineService() =>
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");

    private readonly FileDownloader _downloader = new();

    private sealed class Row
    {
        public string? Mcversion { get; set; }
        public string? Type { get; set; }
        public string? Patch { get; set; }
        public string? Filename { get; set; }
        public string? Forge { get; set; }
    }

    /// <summary>取该 Minecraft 版本可用的 OptiFine。正式版排在前面（新的在前），预览版垫底；</summary>
    public async Task<List<OptiFineVersion>> GetVersionsAsync(string mc, IProgress<string>? log = null,
        CancellationToken ct = default)
    {
        var url = $"{Base}/optifine/{Uri.EscapeDataString(mc)}";
        string body;
        try
        {
            body = await Http.GetStringAsync(url, ct);
        }
        catch (Exception ex)
        {
            log?.Report($"获取 OptiFine 列表失败（{mc}）：{ex.Message}");
            return new List<OptiFineVersion>();
        }

        // 没有 OptiFine 的版本，接口会回 "[]" 甚至 "null"，别当成错误
        if (string.IsNullOrWhiteSpace(body) || body.Trim() is "[]" or "null") return new List<OptiFineVersion>();

        List<Row>? rows;
        try
        {
            rows = JsonSerializer.Deserialize<List<Row>>(body, Json);
        }
        catch (JsonException)
        {
            log?.Report($"OptiFine 列表格式不认识（{mc}），已跳过。");
            return new List<OptiFineVersion>();
        }
        if (rows == null) return new List<OptiFineVersion>();

        var list = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Type) && !string.IsNullOrWhiteSpace(r.Patch))
            .Select(r => new OptiFineVersion
            {
                McVersion = string.IsNullOrWhiteSpace(r.Mcversion) ? mc : r.Mcversion!,
                Type = r.Type!.Trim(),
                Patch = r.Patch!.Trim(),
                FileName = string.IsNullOrWhiteSpace(r.Filename)
                    ? $"OptiFine_{mc}_{r.Type}_{r.Patch}.jar"
                    : r.Filename!.Trim(),
                Forge = r.Forge?.Trim() ?? ""
            })
            .ToList();

        // 正式版优先，其次按补丁号倒序（I6 排在 I5 前面）；预览版整体排后面
        return list
            .OrderBy(v => v.IsPreview)
            .ThenByDescending(v => v.Patch, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>下载地址（不含文件名）</summary>
    public static string GetDownloadUrl(OptiFineVersion v) =>
        $"{Base}/optifine/{Uri.EscapeDataString(v.McVersion)}/{v.Type}/{v.Patch}";

    /// <summary>把 OptiFine 下到实例的 mods 目录，返回落地路径</summary>
    public async Task<string> InstallToModsAsync(OptiFineVersion v, string modsDir,
        IProgress<double>? progress = null, IProgress<string>? log = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(modsDir);
        var dest = Path.Combine(modsDir, v.FileName);
        await _downloader.DownloadFileAsync(GetDownloadUrl(v), dest, null, progress, log, ct);
        return dest;
    }
}
