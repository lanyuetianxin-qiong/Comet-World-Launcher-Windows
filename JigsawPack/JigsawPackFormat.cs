using System.Text.Json;
using System.Text.Json.Serialization;

namespace CometWorld.JigsawPack;

/// <summary>.jigpack 容器格式常量</summary>
/// <remarks>
/// 磁盘布局（小端）：
///   [0..8)   magic "JGKPACK1"
///   [8..12)  uint32 头部 JSON 长度
///   [12..)   头部 JSON（UTF-8，明文，未加密 —— 启动器不解密也能读平台标识并拦截）
///   之后     载荷（zip 字节；Encrypted=true 时为 nonce|tag|cipher 的 AES-GCM 密文）
/// </remarks>
public static class JigsawPackFormat
{
    public const string Extension = ".jigpack";

    /// <summary>当前格式版本</summary>
    public const int CurrentVersion = 1;

    /// <summary>头部最大字节数，防止读到垃圾文件时分配巨大内存</summary>
    public const int MaxHeaderBytes = 1024 * 1024;

    internal const int MagicLength = 8;

    internal static ReadOnlySpan<byte> Magic => "JGKPACK1"u8;

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

/// <summary>解包用途：启动器安装必须解包；开发工具解包受 AllowUnpack 限制</summary>
public enum JigsawPackPurpose
{
    /// <summary>安装到插件目录（运行必需，不受 AllowUnpack 限制）</summary>
    Install,

    /// <summary>解包回开发项目 / 查看内容（受 AllowUnpack 限制）</summary>
    Development,
}

/// <summary>加密参数（仅 Encrypted=true 时存在）</summary>
public sealed class JigsawPackKdf
{
    public string Alg { get; set; } = "PBKDF2-SHA256";

    public int Iterations { get; set; } = 200_000;

    /// <summary>base64 盐</summary>
    public string Salt { get; set; } = "";
}

/// <summary>插件包头部（明文）</summary>
public sealed class JigsawPackHeader
{
    public int Format { get; set; } = JigsawPackFormat.CurrentVersion;

    /// <summary>目标平台标识，如 windows-x64 / linux-x64 / osx-arm64</summary>
    public string Platform { get; set; } = "";

    /// <summary>插件要求的最低契约等级</summary>
    public int ApiLevel { get; set; } = 1;

    /// <summary>编译时引用的契约程序集版本</summary>
    public string ApiVersion { get; set; } = "1.0.0.0";

    public string PluginId { get; set; } = "";

    public string PluginName { get; set; } = "";

    public string PluginVersion { get; set; } = "";

    public string Author { get; set; } = "";

    public string Description { get; set; } = "";

    /// <summary>入口程序集（相对包根）</summary>
    public string Entry { get; set; } = "";

    /// <summary>实现 IJigsawPlugin 的完整类型名</summary>
    public string EntryType { get; set; } = "";

    public bool Encrypted { get; set; }

    /// <summary>是否允许解包回项目（发布者可关闭）</summary>
    public bool AllowUnpack { get; set; } = true;

    /// <summary>载荷 SHA-256（小写 hex）；加密时对密文计算</summary>
    public string PayloadSha256 { get; set; } = "";

    public long PayloadLength { get; set; }

    public JigsawPackKdf? Kdf { get; set; }

    public string CreatedUtc { get; set; } = "";

    /// <summary>打包工具标识</summary>
    public string Tool { get; set; } = "";
}
