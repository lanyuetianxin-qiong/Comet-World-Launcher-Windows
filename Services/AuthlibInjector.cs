using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>
/// authlib-injector：外置登录必须往游戏 JVM 里挂的 javaagent。
/// 第一次用外置账户启动时自动下载到 软件目录\authlib-injector\authlib-injector.jar。
/// </summary>
public static class AuthlibInjector
{
    /// <summary>官方发布元数据；第一个不通就换 BMCLAPI 镜像</summary>
    private static readonly string[] MetadataUrls =
    {
        "https://authlib-injector.yushi.moe/artifact/latest.json",
        "https://bmclapi2.bangbang93.com/mirrors/authlib-injector/artifact/latest.json"
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>jar 落地位置</summary>
    public static string JarPath => Path.Combine(AppContext.BaseDirectory, "authlib-injector", "authlib-injector.jar");

    /// <summary>已经下好了就是现成的；没有就联网下载。返回 jar 路径</summary>
    public static async Task<string> EnsureJarAsync(IProgress<string>? log, CancellationToken token)
    {
        var jar = JarPath;
        if (File.Exists(jar) && new FileInfo(jar).Length > 50_000) return jar;   // 正常情况下 300 KB 左右

        var dir = Path.GetDirectoryName(jar)!;
        Directory.CreateDirectory(dir);

        foreach (var metaUrl in MetadataUrls)
        {
            try
            {
                log?.Report("正在获取 authlib-injector 版本信息：" + metaUrl);
                var meta = await Http.GetStringAsync(metaUrl, token);

                using var doc = JsonDocument.Parse(meta);
                var downloadUrl = GetString(doc.RootElement, "download_url");
                if (downloadUrl.Length == 0) continue;

                var (algorithm, expected) = ReadChecksum(doc.RootElement);

                log?.Report("正在下载 authlib-injector…");
                var bytes = await Http.GetByteArrayAsync(downloadUrl, token);
                if (bytes.Length < 50_000)
                    throw new InvalidOperationException("下载到的文件不完整。");

                if (expected.Length > 0)
                {
                    var actual = algorithm == "sha256"
                        ? Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                        : Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("下载校验失败。");
                }

                var temp = jar + ".tmp";
                await File.WriteAllBytesAsync(temp, bytes, token);
                File.Move(temp, jar, true);

                log?.Report($"authlib-injector 已就绪（{bytes.Length / 1024} KB）。");
                return jar;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                log?.Report("这个源没成功（" + ex.Message + "），换下一个。");
            }
        }

        throw new InvalidOperationException(
            "下载 authlib-injector 失败。\n请检查网络（或设置里的下载镜像）后重试；实在不行可以手动把 authlib-injector.jar 放到：\n" + JarPath);
    }

    /// <summary>
    /// 元数据里的 checksums 各版本写法不太一样：当前最新版给的是 "sha256":"<hex>"，
    /// 老版本可能是 sha1 或 {digest: ...} 结构。认不出就返回空（不校验）。
    /// </summary>
    private static (string Algorithm, string Hex) ReadChecksum(JsonElement root)
    {
        if (!root.TryGetProperty("checksums", out var checksums) || checksums.ValueKind != JsonValueKind.Object)
            return ("", "");

        foreach (var algorithm in new[] { "sha256", "sha1" })
        {
            if (!checksums.TryGetProperty(algorithm, out var node)) continue;

            if (node.ValueKind == JsonValueKind.String)
                return (algorithm, node.GetString() ?? "");

            if (node.ValueKind == JsonValueKind.Object)
            {
                var digest = GetString(node, "digest");
                if (digest.Length == 0) digest = GetString(node, "value");
                if (digest.Length > 0) return (algorithm, digest);
            }
        }

        return ("", "");
    }

    private static string GetString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}
