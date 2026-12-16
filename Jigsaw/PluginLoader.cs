using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace CometLauncher.Jigsaw;

/// <summary>插件程序集加载上下文：插件自己的依赖从插件目录解析，启动器与 WinUI 的依赖交给默认上下文</summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver? _resolver;

    public PluginLoadContext(string entryPath) : base(isCollectible: true)
    {
        try
        {
            _resolver = new AssemblyDependencyResolver(entryPath);
        }
        catch
        {
            _resolver = null;
        }
    }

    protected override Assembly? Load(AssemblyName name)
    {
        // 契约程序集统一用宿主自带的那份：插件目录里就算带了也不加载，
        // 否则 IJigsawPlugin 会被解析成两个不同的类型，强转必然失败
        if (string.Equals(name.Name, "CometWorld.JigsawAPI", StringComparison.OrdinalIgnoreCase))
            return typeof(IJigsawPlugin).Assembly;

        var path = _resolver?.ResolveAssemblyToPath(name);
        return path == null ? null : LoadFromAssemblyPath(path);
    }
}

/// <summary>JigsawAPI 目录扫描与 plugin.json 解析</summary>
internal static class PluginLoader
{
    public const string FolderName = "JigsawAPI";

    private static string? _root;

    /// <summary>
    /// 插件根目录：默认是 exe 同级的 JigsawAPI（绿色版）；
    /// 装进 Program Files 后那里只读，退到 %APPDATA%\CometWorld\JigsawAPI。
    /// </summary>
    public static string Root
    {
        get
        {
            if (_root != null) return _root;

            var beside = Path.Combine(AppContext.BaseDirectory, FolderName);

            try
            {
                if (!Directory.Exists(beside)) Directory.CreateDirectory(beside);

                // 目录在但只读（Program Files）时，这里会抛，走到下面的回退
                var probe = Path.Combine(beside, ".comet-write-test");
                File.WriteAllText(probe, "1");
                File.Delete(probe);

                _root = beside;
                return _root;
            }
            catch
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CometWorld", FolderName);
                Directory.CreateDirectory(dir);
                _root = dir;
                return _root;
            }
        }
    }

    /// <summary>影子目录根：插件 dll 先复制到这里再加载，原目录不会被进程占用</summary>
    public static string ShadowRoot => Path.Combine(Path.GetTempPath(), "CometWorld.Jigsaw", "shadow");

    /// <summary>
    /// 把插件目录里的 dll / deps.json 复制一份到影子目录并返回该目录。
    /// 加载走影子副本，JigsawAPI 下的原始文件不被占用，删插件时才不会被锁。
    /// 复制失败返回 null，调用方回退到直接加载原目录。
    /// </summary>
    public static string? CreateShadow(string pluginDirectory)
    {
        try
        {
            var shadow = Path.Combine(ShadowRoot, Guid.NewGuid().ToString("N"));
            CopyShadowTree(pluginDirectory, shadow);
            return Directory.Exists(shadow) ? shadow : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只复制加载必需的程序集文件，其余资源仍在原目录</summary>
    private static void CopyShadowTree(string source, string target)
    {
        Directory.CreateDirectory(target);

        foreach (var file in Directory.GetFiles(source))
        {
            var name = Path.GetFileName(file);
            if (!name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                && !name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)) continue;

            File.Copy(file, Path.Combine(target, name), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(source))
            CopyShadowTree(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    /// <summary>删掉一个影子目录；删不掉就留着，下次启动统一清</summary>
    public static void DeleteShadow(string? shadowDirectory)
    {
        if (string.IsNullOrWhiteSpace(shadowDirectory)) return;

        try
        {
            if (Directory.Exists(shadowDirectory)) Directory.Delete(shadowDirectory, true);
        }
        catch
        {
            // 程序集还没被回收时删不掉，下次启动清理
        }
    }

    /// <summary>清空影子目录根（启动时调用，清掉上次残留的副本）</summary>
    public static void CleanShadow()
    {
        try
        {
            if (!Directory.Exists(ShadowRoot)) return;

            foreach (var dir in Directory.GetDirectories(ShadowRoot))
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
        catch
        {
            // 忽略清理失败
        }
    }

    /// <summary>读插件程序集里记录的 CometWorld 版本（编译时引用的那份）</summary>
    public static Version? ReferencedLauncherVersion(Assembly assembly)
    {
        try
        {
            return assembly.GetReferencedAssemblies()
                .FirstOrDefault(a => string.Equals(a.Name, "CometWorld", StringComparison.OrdinalIgnoreCase))
                ?.Version;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>扫描每个子目录里的 plugin.json</summary>
    public static List<(string Directory, JigsawPluginManifest? Manifest, string? Error)> Discover()
    {
        var result = new List<(string, JigsawPluginManifest?, string?)>();

        try
        {
            Directory.CreateDirectory(Root);
        }
        catch
        {
            return result;
        }

        foreach (var dir in Directory.GetDirectories(Root))
        {
            // 删了一半改名留着的目录不再当插件扫
            if (Path.GetFileName(dir).Contains(".deleting-", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(Path.Combine(dir, "plugin.json"))) continue;
            result.Add((dir, ReadManifest(dir, out var error), error));
        }

        return result;
    }

    /// <summary>读单个目录里的 plugin.json；失败时 error 给出原因</summary>
    public static JigsawPluginManifest? ReadManifest(string directory, out string? error)
    {
        error = null;
        var manifestPath = Path.Combine(directory, "plugin.json");
        if (!File.Exists(manifestPath))
        {
            error = "缺少 plugin.json";
            return null;
        }

        try
        {
            var manifest = JsonSerializer.Deserialize<JigsawPluginManifest>(
                File.ReadAllText(manifestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            if (manifest == null)
            {
                error = "plugin.json 内容为空";
                return null;
            }

            if (string.IsNullOrWhiteSpace(manifest.Id))
            {
                error = "plugin.json 缺少 id";
                return null;
            }

            if (string.IsNullOrWhiteSpace(manifest.Name)) manifest.Name = manifest.Id;
            return manifest;
        }
        catch (Exception ex)
        {
            error = "plugin.json 解析失败：" + ex.Message;
            return null;
        }
    }
}
