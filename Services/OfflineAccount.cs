using System.Security.Cryptography;
using System.Text;

namespace CometLauncher.Services;

/// <summary>离线账户：根据用户名生成固定 UUID（符合 Minecraft 离线规则）</summary>
public static class OfflineAccount
{
    public static (string Uuid, string AccessToken) Create(string username)
    {
        var uuid = GetOfflineUuid(username);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        return (uuid, token);
    }

    /// <summary>Minecraft 离线 UUID = md5("OfflinePlayer:" + name) 后按 UUID v3 格式位处理</summary>
    public static string GetOfflineUuid(string username)
    {
        var raw = "OfflinePlayer:" + username;
        var md5 = MD5.HashData(Encoding.UTF8.GetBytes(raw));
        // 设置为 version 3 (name-based MD5)
        md5[6] = (byte)((md5[6] & 0x0F) | 0x30);
        md5[8] = (byte)((md5[8] & 0x3F) | 0x80);

        var hex = Convert.ToHexString(md5).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }
}