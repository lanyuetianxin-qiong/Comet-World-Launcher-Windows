using System.Text.Json;
using CometLauncher.Models;

namespace CometLauncher.Services;

/// <summary>实例（版本隔离）管理：扫描 / 创建 / 删除 instance.json，每个实例拥有独立 mods/config/saves/natives。</summary>
public class InstanceManager
{
    private readonly AppSettings _settings;

    public InstanceManager(AppSettings settings) => _settings = settings;

    public string InstancesDir => _settings.InstancesDir;

    /// <summary>实例自己的目录（instance.json / 隔离时的 mods、saves、config 都在这里）</summary>
    public string GetDir(string name) => Path.Combine(InstancesDir, name);

    /// <summary>这个实例的版本隔离是否生效：实例自己设置过就用自己的，没设置过按全局默认策略。</summary>
    public bool IsIsolated(Instance inst) => inst.Isolation ?? DefaultIsolation(inst);

    /// <summary>按实例名判断隔离（读 instance.json；找不到实例时退回全局策略）</summary>
    public bool IsIsolated(string name)
    {
        var inst = Load(name);
        return inst != null
            ? IsIsolated(inst)
            : _settings.IsolationPolicy != AppSettings.IsolationNone;
    }

    /// <summary>全局默认策略：「隔离模组实例」时，带加载器或 mods 目录里已有 jar 的算模组实例。</summary>
    private bool DefaultIsolation(Instance inst) => _settings.IsolationPolicy switch
    {
        AppSettings.IsolationNone => false,
        AppSettings.IsolationModded => HasMods(inst),
        _ => true
    };

    private bool HasMods(Instance inst)
    {
        if (!string.IsNullOrEmpty(inst.Loader)) return true;

        var mods = Path.Combine(GetDir(inst.Name), "mods");
        return Directory.Exists(mods) &&
               Directory.GetFiles(mods, "*.jar*", SearchOption.TopDirectoryOnly).Length > 0;
    }

    /// <summary>这个实例启动时真正当作「游戏目录」的路径。</summary>
    public string GetGameDir(string name) => IsIsolated(name) ? GetDir(name) : _settings.GameDirectory;

    public string GetModsDir(string name) => Path.Combine(GetGameDir(name), "mods");

    /// <summary>natives 解压目录：隔离时放实例目录，共享时放公共的 versions\.natives</summary>
    public string GetNativesDir(string name) =>
        IsIsolated(name) ? Path.Combine(GetDir(name), "natives") : _settings.NativesDir;

    public List<Instance> Scan()
    {
        var list = new List<Instance>();
        if (!Directory.Exists(InstancesDir)) return list;

        foreach (var d in Directory.GetDirectories(InstancesDir))
        {
            var name = Path.GetFileName(d);
            if (name.StartsWith('.')) continue;      // . 开头的临时目录不算

            var json = Path.Combine(d, "instance.json");
            if (!File.Exists(json))
            {
                // 目录在但缺 instance.json（手动拷进来的 / 写入被打断）：认成实例并补一份
                var repaired = RepairInstance(d, name);
                if (repaired != null) list.Add(repaired);
                continue;
            }

            try { list.Add(JsonSerializer.Deserialize<Instance>(File.ReadAllText(json))!); }
            catch { /* 跳过损坏的实例 */ }
        }

        return list.OrderByDescending(x => x.CreatedAt).ToList();
    }

    /// <summary>目录里没有 instance.json 时按目录内容补一份；不像实例就返回 null</summary>
    private Instance? RepairInstance(string dir, string name)
    {
        try
        {
            // 有一点实例特征才认：mods / saves / config / options.txt / 日志
            var looksLikeInstance =
                Directory.Exists(Path.Combine(dir, "mods"))
                || Directory.Exists(Path.Combine(dir, "saves"))
                || Directory.Exists(Path.Combine(dir, "config"))
                || File.Exists(Path.Combine(dir, "options.txt"))
                || File.Exists(Path.Combine(dir, "logs", "latest.log"));

            if (!looksLikeInstance) return null;

            // 版本猜不出来就留空：游戏目录里只有一个版本时直接用它
            var versions = Directory.Exists(_settings.VersionsDir)
                ? Directory.GetDirectories(_settings.VersionsDir)
                    .Select(Path.GetFileName)
                    .Where(v => !string.IsNullOrEmpty(v) && !v!.StartsWith('.'))
                    .ToList()
                : new List<string?>();

            var versionId = versions.Count == 1 ? versions[0]! : "";

            var inst = new Instance
            {
                Name = name,
                McVersion = versionId,
                VersionId = versionId,
                Loader = "",
                LoaderVersion = "",
                CreatedAt = Directory.GetCreationTime(dir)
            };

            Save(inst);   // 顺手把 instance.json 补回去，下次就不用再修
            return inst;
        }
        catch
        {
            return null;
        }
    }

    public Instance? Load(string name)
    {
        var json = Path.Combine(GetDir(name), "instance.json");
        if (!File.Exists(json)) return null;
        try { return JsonSerializer.Deserialize<Instance>(File.ReadAllText(json)); }
        catch { return null; }
    }

    public void Save(Instance inst)
    {
        var dir = GetDir(inst.Name);
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "mods"));
        Directory.CreateDirectory(Path.Combine(dir, "config"));
        Directory.CreateDirectory(Path.Combine(dir, "saves"));
        Directory.CreateDirectory(Path.Combine(dir, "natives"));
        File.WriteAllText(Path.Combine(dir, "instance.json"),
            JsonSerializer.Serialize(inst, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Delete(string name)
    {
        var dir = GetDir(name);
        if (Directory.Exists(dir))
            try { Directory.Delete(dir, true); } catch { /* 忽略 */ }
    }
}