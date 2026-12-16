namespace CometLauncher.Services;

/// <summary>加载器兼容关系。Quilt Loader 内置 Fabric 兼容层（qsl/qfapi 提供），可以直接加载 Fabric 模组；</summary>
public static class LoaderCompat
{
    /// <summary>查询模组时应当一并匹配的加载器标签（小写）</summary>
    public static IReadOnlyList<string> TagsFor(string? loader)
    {
        var l = (loader ?? "").Trim().ToLowerInvariant();
        return l switch
        {
            "" => Array.Empty<string>(),
            "quilt" => new[] { "quilt", "fabric" },   // Quilt 兼容 Fabric
            _ => new[] { l }
        };
    }

    /// <summary>给界面用的加载器说明，例如 Quilt 要标出它也能跑 Fabric 模组</summary>
    public static string Describe(string? loader)
    {
        var l = (loader ?? "").Trim().ToLowerInvariant();
        var name = ModLoaderInstaller.DisplayName(l);
        return l == "quilt" ? name + "（兼容 Fabric）" : name;
    }
}
