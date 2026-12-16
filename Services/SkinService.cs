using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;

namespace CometLauncher.Services;

/// <summary>一张皮肤纹理的原始像素（BGRA，直通 alpha）</summary>
public sealed record SkinTexture(byte[] Bgra, int Width, int Height);

/// <summary>这张皮肤是从哪儿来的：界面上要据此提示「刷新成功」还是「没连上官服」</summary>
public enum SkinSource
{
    None,        // 一张都没拿到
    Official,    // 官方档案接口（最准）
    ThirdParty,  // mc-heads / crafatar
    Cache,          // 本机缓存
    Local,          // 离线账户选的本地文件
    Default,        // 内置 Steve
    ExternalNoSkin, // 皮肤站确实回话了，但这个角色还没设置皮肤
    CometSkin       // 彗星皮肤站（按玩家名查，CSL v2）
}

/// <summary>取「当前账户的皮肤纹理」（64x64 的原始皮肤图）。</summary>
public static class SkinService
{
    private static readonly HttpClient Http = CreateHttp();

    /// <summary>官方档案接口：skins/active 只有 POST / DELETE</summary>
    private const string OfficialProfileEndpoint = "https://api.minecraftservices.com/minecraft/profile";

    private static HttpClient CreateHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        // 有的 CDN（mc-heads 之类）没 UA 直接 403
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) CometWorldLauncher/0.1");
        return client;
    }

    private static string GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string CacheDir
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CometWorld", "cache", "skins");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>默认皮肤（资源包里的 skins/steve.png，解到 %TEMP% 用）</summary>
    private static string DefaultSkinPath => AssetPack.FilePath("skins/steve.png") ?? "";

    /// <param name="microsoft">是否微软账户</param>
    /// <param name="uuid">账户 UUID（微软账户才有真实皮肤）</param>
    /// <param name="localPath">离线账户在设置里选的本地皮肤文件</param>
    /// <param name="accessToken">微软账户的 Minecraft 访问令牌</param>
    /// <param name="forceRefresh">true = 跳过 1 天缓存，重新联网取</param>
    public static async Task<SkinTexture?> GetTextureAsync(bool microsoft, string uuid, string? localPath,
                                                           CancellationToken token, string accessToken = "",
                                                           bool forceRefresh = false)
        => (await GetTextureDetailedAsync(microsoft, uuid, localPath, token, accessToken, forceRefresh)).Texture;

    /// <summary>和 GetTextureAsync 一样，但额外告诉调用方这张图是从哪个源来的</summary>
    public static async Task<(SkinTexture? Texture, SkinSource Source)> GetTextureDetailedAsync(
        bool microsoft, string uuid, string? localPath, CancellationToken token,
        string accessToken = "", bool forceRefresh = false)
    {
        // ① 微软账户：官方档案优先，其次按 UUID 查第三方皮肤站
        if (microsoft && !string.IsNullOrWhiteSpace(uuid))
        {
            var (texture, source) = await GetMicrosoftTextureAsync(uuid.Trim(), accessToken, token, forceRefresh);
            if (texture != null) return (texture, source);
        }

        // ② 离线账户：本地皮肤文件
        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            var local = await DecodeFileAsync(localPath, token);
            if (local != null) return (local, SkinSource.Local);
        }

        // ③ 默认 Steve
        return (await DecodeFileAsync(DefaultSkinPath, token), SkinSource.Default);
    }

    /// <summary>微软账户：先看当天缓存，再走官方接口 / 第三方皮肤站；失败返回 null（交给上层退回 Steve）</summary>
    private static async Task<(SkinTexture? Texture, SkinSource Source)> GetMicrosoftTextureAsync(
        string uuid, string accessToken, CancellationToken token, bool forceRefresh)
    {
        var path = Path.Combine(CacheDir, uuid.Replace("-", "") + ".png");

        // 缓存 1 天内直接复用：换皮肤的频率远低于打开菜单的频率
        if (!forceRefresh && File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < TimeSpan.FromDays(1))
        {
            var hit = await DecodeFileAsync(path, token);
            if (hit != null) return (hit, SkinSource.Cache);
        }

        // 官方接口：查询当前账号使用的皮肤
        var official = await GetOfficialTextureAsync(accessToken, path, token);
        if (official != null) return (official, SkinSource.Official);

        // 备用：按 UUID 查第三方皮肤站
        var safe = uuid.Replace("-", "");
        foreach (var url in new[]
                 {
                     $"https://mc-heads.net/skin/{safe}",
                     $"https://crafatar.com/skins/{safe}"
                 })
        {
            var bytes = await TryDownloadAsync(url, token);
            if (bytes == null) continue;

            await TryWriteCacheAsync(path, bytes, token);
            var texture = await DecodeBytesAsync(bytes, token);
            if (texture != null) return (texture, SkinSource.ThirdParty);
        }

        return File.Exists(path)
            ? (await DecodeFileAsync(path, token), SkinSource.Cache)
            : (null, SkinSource.None);
    }

    /// <summary>外置账户：皮肤站 /sessionserver 的 textures 里取 SKIN 地址 → 下载 PNG</summary>
    public static async Task<(SkinTexture? Texture, SkinSource Source)> GetExternalTextureAsync(
        string apiRoot, string uuid, CancellationToken token, bool forceRefresh = false,
        IProgress<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(apiRoot) || string.IsNullOrWhiteSpace(uuid))
        {
            log?.Report($"外置皮肤：缺少{(apiRoot.Length == 0 ? "皮肤站地址" : "角色 UUID")}，跳过。");
            return (null, SkinSource.None);
        }

        // 缓存前缀 ext- ：同一个 UUID 在微软和外置两套体系里可能撞车
        var path = Path.Combine(CacheDir, "ext-" + uuid.Replace("-", "") + ".png");

        if (!forceRefresh && File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < TimeSpan.FromDays(1))
        {
            var hit = await DecodeFileAsync(path, token);
            if (hit != null) return (hit, SkinSource.Cache);
        }

        var (url, noSkin) = await YggdrasilService.GetSkinUrlAsync(apiRoot, uuid, token, log);
        if (url.Length > 0)
        {
            var bytes = await TryDownloadAsync(url, token);
            if (bytes == null)
            {
                log?.Report("外置皮肤：图片下载失败。");
            }
            else
            {
                await TryWriteCacheAsync(path, bytes, token);
                var texture = await DecodeBytesAsync(bytes, token);
                if (texture == null)
                    log?.Report($"外置皮肤：图片解码失败（{bytes.Length} 字节）。");
                else
                {
                    log?.Report($"外置皮肤：已加载 {texture.Width}×{texture.Height}。");
                    return (texture, SkinSource.ThirdParty);
                }
            }
        }

        // 皮肤站明确说「这角色没皮肤」：不要让界面提示成网络错误
        if (noSkin) return (null, SkinSource.ExternalNoSkin);

        return File.Exists(path)
            ? (await DecodeFileAsync(path, token), SkinSource.Cache)
            : (null, SkinSource.None);
    }

    /// <summary>官方皮肤：GET /minecraft/profile → skins[] 里 state=ACTIVE 的 url → 下载 PNG。</summary>
    private static async Task<SkinTexture?> GetOfficialTextureAsync(string accessToken, string cachePath,
                                                                    CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(accessToken)) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, OfficialProfileEndpoint);
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await Http.SendAsync(req, token);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(token);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("skins", out var skins)
                || skins.ValueKind != JsonValueKind.Array
                || skins.GetArrayLength() == 0)
                return null;

            var url = "";
            foreach (var skin in skins.EnumerateArray())
            {
                var u = GetStr(skin, "url");
                if (u.Length == 0) continue;

                if (GetStr(skin, "state").Equals("ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    url = u;   // 生效的那张，优先
                    break;
                }

                if (url.Length == 0) url = u;   // 没有 ACTIVE 标记时退回第一张
            }

            if (url.Length == 0) return null;

            // 接口给的是 http://textures.minecraft.net/...，统一升到 https
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url[7..];

            var bytes = await TryDownloadAsync(url, token);
            if (bytes == null) return null;

            await TryWriteCacheAsync(cachePath, bytes, token);
            return await DecodeBytesAsync(bytes, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<byte[]?> TryDownloadAsync(string url, CancellationToken token)
    {
        try
        {
            using var resp = await Http.GetAsync(url, token);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(token);
            return bytes.Length < 300 ? null : bytes;   // 错误页 / 空图
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static async Task TryWriteCacheAsync(string path, byte[] bytes, CancellationToken token)
    {
        try
        {
            await File.WriteAllBytesAsync(path, bytes, token);
        }
        catch
        {
            // 缓存写不进去不影响这次显示
        }
    }

    internal static async Task<SkinTexture?> DecodeFileAsync(string path, CancellationToken token)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, token);
            return await DecodeBytesAsync(bytes, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal static async Task<SkinTexture?> DecodeBytesAsync(byte[] bytes, CancellationToken token)
    {
        using var stream = new MemoryStream(bytes);
        using var ras = stream.AsRandomAccessStream();

        var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(token);
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,          // 不预乘，3D 渲染自己算混合
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(token);

        return new SkinTexture(data.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
    }
}
