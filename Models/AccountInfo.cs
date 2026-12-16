using System.Text.Json.Serialization;

namespace CometLauncher.Models;

/// <summary>启动器账户：离线账户、微软账户，或外置登录（Yggdrasil / authlib-injector）账户</summary>
public class AccountInfo
{
    /// <summary>账户类型：离线 / 微软 / 外置</summary>
    public string Type { get; set; } = "离线";

    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string AccessToken { get; set; } = "";

    /// <summary>微软账户的刷新令牌；外置账户存 Yggdrasil 的 clientToken</summary>
    public string RefreshToken { get; set; } = "";

    /// <summary>外置登录服务器（皮肤站）的 Yggdrasil API 根地址，离线/微软账户为空</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>访问令牌过期时间</summary>
    public DateTime ExpiresAt { get; set; }

    [JsonIgnore]
    public bool IsMicrosoft => Type == "微软";

    /// <summary>外置登录（LittleSkin / 红石皮肤站等皮肤站）</summary>
    [JsonIgnore]
    public bool IsExternal => Type == "外置";

    /// <summary>彗星账户（官网账号登录后进游戏用，本质是带身份校验的离线账户）</summary>
    [JsonIgnore]
    public bool IsComet => Type == "彗星";

    [JsonIgnore]
    public bool HasToken => (IsMicrosoft || IsExternal) && !string.IsNullOrEmpty(AccessToken);

    /// <summary>启动参数里的 user_type：微软账户为 msa，外置为 mojang，离线为 legacy</summary>
    [JsonIgnore]
    public string UserType => IsMicrosoft ? "msa" : IsExternal ? "mojang" : "legacy";
}
