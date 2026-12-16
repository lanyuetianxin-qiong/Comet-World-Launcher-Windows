using CometLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace CometLauncher.Jigsaw;

/// <summary>Jigsaw 插件宿主：扫描 JigsawAPI 目录、加载插件、把界面 / 主题 / 终端 / 事件能力转给插件</summary>
public sealed class JigsawHost
{
    private static readonly Lazy<JigsawHost> Lazy = new(() => new JigsawHost());

    public static JigsawHost Instance => Lazy.Value;

    private sealed class LoadedPlugin
    {
        public JigsawPluginManifest Manifest = new();
        public string DirectoryPath = "";
        /// <summary>实际加载用的影子目录；为 null 表示直接从原目录加载</summary>
        public string? ShadowPath;
        public PluginLoadContext? LoadContext;
        public IJigsawPlugin? Instance;
        public PluginUi? Ui;
        public PluginTheme? Theme;
        public PluginEvents? Events;
        public PluginShell? Shell;
        public PluginHooks? Hooks;
        public Func<string, bool>? NavHandler;
        public Func<Task<bool>>? LaunchHandler;
        public readonly List<FrameworkElement> Overlays = new();
    }

    private sealed class PageEntry
    {
        public string Tag = "";
        public Func<FrameworkElement> Factory = null!;
        public LoadedPlugin Owner = null!;
        public FrameworkElement? Element;
    }

    /// <summary>设置页「菜单样式」下拉里的一项（插件注册的候选）</summary>
    public sealed record JigsawMenuStyle(string Key, string DisplayName);

    private sealed class MenuStyleEntry
    {
        public string Key = "";          // plugin:<插件id>:<样式id>
        public string Id = "";
        public string DisplayName = "";
        public Func<FrameworkElement> Factory = null!;
        public LoadedPlugin Owner = null!;
    }

    /// <summary>插件对宿主某个控件打的补丁（界面重建后按 LastElement 判断要不要重放）</summary>
    private sealed class PatchEntry
    {
        public string Id = "";
        public string Target = "";
        public Action<FrameworkElement> Action = null!;
        public LoadedPlugin Owner = null!;
        public FrameworkElement? LastElement;
    }

    private readonly List<LoadedPlugin> _plugins = new();
    private readonly List<JigsawPluginState> _states = new();
    private readonly List<PageEntry> _pages = new();
    private Grid? _pageHost;

    private Window? _window;
    private FrameworkElement? _root;
    private Shell? _shell;
    private AppSettings? _settings;
    private Func<string, bool>? _navigate;
    private DispatcherQueue? _dispatcher;
    private string _currentPage = "home";
    private Grid? _stage;
    private Func<string, bool>? _navigationHandler;
    private Func<Task<bool>>? _launchHandler;

    // 菜单接管：一个插件把自己的界面当成启动器菜单用
    private Panel? _menuHost;
    private LoadedPlugin? _menuOwner;
    private Func<FrameworkElement>? _menuFactory;
    private FrameworkElement? _menuElement;
    private bool _menuVisible;

    // 插件注册的「菜单样式」候选（可选式，和抢占式的 ReplaceMenu 并存）
    private readonly List<MenuStyleEntry> _menuStyles = new();

    // 通用 UI 补丁：插件改宿主控件，宿主重建界面后自动重放
    private readonly List<PatchEntry> _patches = new();
    private bool _patchReplayQueued;
    private DateTime _lastPatchReplay = DateTime.MinValue;

    /// <summary>插件注册 / 注销菜单样式后触发，主窗口据此重建设置页下拉</summary>
    public event Action? MenuStylesChanged;

    /// <summary>所有插件注册的菜单样式（设置页下拉用）</summary>
    public IReadOnlyList<JigsawMenuStyle> MenuStyles =>
        _menuStyles.Select(e => new JigsawMenuStyle(e.Key, e.DisplayName)).ToList();

    public bool IsStarted { get; private set; }

    /// <summary>插件根目录：exe 同级的 JigsawAPI</summary>
    public string PluginsRoot => PluginLoader.Root;

    /// <summary>所有发现的插件及其状态（含加载失败与已禁用）</summary>
    public IReadOnlyList<JigsawPluginState> States => _states;

    private Window HostWindow => _window!;

    private FrameworkElement HostRoot => _root!;

    private Shell HostShell => _shell!;

    private string HostPage => _currentPage;

    /// <summary>启动插件系统：加载 JigsawAPI 目录下全部启用的插件</summary>
    public void Start(Window window, FrameworkElement root, Shell shell, AppSettings settings,
        Func<string, bool> navigate, string currentPage)
    {
        if (IsStarted) return;

        _window = window;
        _root = root;
        _shell = shell;
        _settings = settings;
        _navigate = navigate;
        _currentPage = currentPage;
        _dispatcher = window.DispatcherQueue;
        IsStarted = true;

        // 界面每次重排后找机会重放插件补丁（节流处理，见 SchedulePatchReplay）
        root.LayoutUpdated += (_, _) => SchedulePatchReplay();

        WriteLog("插件系统启动，开始扫描 JigsawAPI 目录");

        PluginLoader.CleanShadow();
        CleanPendingDeletes();
        RecoverFromLastBoot();
        WriteBootMarker();
        LoadAll();

        // 启动 8 秒后仍正常，就认为这次启动成功，清掉标记
        _ = Task.Delay(8000).ContinueWith(_ => DeleteBootMarker());
    }

    // ================= 启动自愈标记 =================

    private static string BootMarkerPath => Path.Combine(PluginLoader.Root, ".booting");

    /// <summary>写本次要加载的插件 id，正常启动 8 秒后删除</summary>
    private void WriteBootMarker()
    {
        try
        {
            Directory.CreateDirectory(PluginLoader.Root);
            var ids = PluginLoader.Discover()
                .Where(d => d.Manifest is { Enabled: true })
                .Select(d => d.Manifest!.Id);
            File.WriteAllLines(BootMarkerPath, ids);
        }
        catch
        {
            // 忽略写标记失败
        }
    }

    private void DeleteBootMarker()
    {
        try
        {
            if (File.Exists(BootMarkerPath)) File.Delete(BootMarkerPath);
        }
        catch
        {
            // 忽略删除失败
        }
    }

    /// <summary>上次启动没走完：把当时加载的插件全部禁用，避免反复崩</summary>
    private void RecoverFromLastBoot()
    {
        try
        {
            if (!File.Exists(BootMarkerPath)) return;

            var ids = File.ReadAllLines(BootMarkerPath).Where(l => l.Trim().Length > 0).ToList();
            DeleteBootMarker();
            if (ids.Count == 0 || _settings == null) return;

            foreach (var id in ids)
                if (!_settings.DisabledPlugins.Contains(id, StringComparer.OrdinalIgnoreCase))
                    _settings.DisabledPlugins.Add(id);
            _settings.Save();

            WriteLog("上次启动未正常完成，已自动禁用插件：" + string.Join("、", ids) +
                     "（终端 plugin enable <id> 可重新启用）");
        }
        catch
        {
            // 忽略恢复失败
        }
    }

    /// <summary>关闭插件系统：调用每个插件的 OnUnload 并卸载程序集</summary>
    public void Stop()
    {
        if (!IsStarted) return;
        IsStarted = false;

        DeleteBootMarker();

        foreach (var plugin in _plugins.ToList()) plugin.Events?.RaiseClosing();
        foreach (var plugin in _plugins.ToList()) UnloadPlugin(plugin, callOnUnload: true);

        if (_stage != null)
        {
            try { (_root as Panel)?.Children.Remove(_stage); } catch { }
            _stage = null;
        }

        if (_pageHost != null)
        {
            try { (_pageHost.Parent as Panel)?.Children.Remove(_pageHost); } catch { }
            _pageHost = null;
        }
        _pages.Clear();

        // 菜单容器是主窗口 XAML 里的，只把插件元素摘掉、清标志，容器留着
        if (_menuElement != null)
        {
            try { _menuHost?.Children.Remove(_menuElement); } catch { }
        }
        if (_menuHost != null) _menuHost.Visibility = Visibility.Collapsed;
        _menuHost = null;
        _menuOwner = null;
        _menuFactory = null;
        _menuElement = null;
        _menuStyles.Clear();
        _patches.Clear();

        _navigationHandler = null;
        _launchHandler = null;
        _plugins.Clear();
        _states.Clear();
        _window = null;
        _root = null;
        _shell = null;
        _settings = null;
        _navigate = null;
        _dispatcher = null;
    }

    // ================= 加载 / 卸载 =================

    private void LoadAll()
    {
        foreach (var (dir, manifest, error) in PluginLoader.Discover())
        {
            if (manifest == null)
            {
                _states.Add(new JigsawPluginState
                {
                    Manifest = new JigsawPluginManifest { Id = Path.GetFileName(dir), Name = Path.GetFileName(dir) },
                    Error = error
                });
                continue;
            }

            _states.Add(new JigsawPluginState { Manifest = manifest });

            if (!manifest.Enabled) continue;
            if (_settings?.DisabledPlugins.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase) == true) continue;

            LoadOne(dir, manifest);
        }

        var loaded = _plugins.Count;
        var failed = _states.Count(s => !s.IsLoaded);
        WriteLog($"插件扫描完成：运行中 {loaded} 个" + (failed > 0 ? $"，异常 {failed} 个" : ""));
    }

    private void LoadOne(string dir, JigsawPluginManifest manifest)
    {
        var state = _states.FirstOrDefault(s => s.Manifest.Id == manifest.Id);
        var entry = string.IsNullOrWhiteSpace(manifest.Entry) ? manifest.Id + ".dll" : manifest.Entry;
        var entryPath = Path.Combine(dir, entry);
        PluginLoadContext? alc = null;
        string? shadow = null;

        try
        {
            if (!File.Exists(entryPath)) throw new FileNotFoundException("找不到入口程序集：" + entry);
            if (string.IsNullOrWhiteSpace(manifest.Type)) throw new InvalidOperationException("plugin.json 缺少 type");
            if (!JigsawPlatformId.Matches(manifest.Platform))
                throw new InvalidOperationException(
                    $"插件只支持 {manifest.Platform}，当前平台是 {JigsawPlatformId.Current}");
            if (manifest.ApiLevel > JigsawApi.Level)
                throw new InvalidOperationException($"插件要求的契约等级是 {manifest.ApiLevel}，当前启动器只支持到 {JigsawApi.Level}，请更新启动器");

            // 指纹校验：批准过的插件如果被偷偷换成另一份 dll，就不再加载
            var hash = PluginRiskScan.Hash(entryPath);
            if (IsHashChanged(manifest.Id, hash))
                throw new InvalidOperationException(
                    "入口文件已变更（指纹不符），为安全起见这次不加载。确认这是你要的版本后，在设置 → 插件里点「重新信任」。");

            // 影子复制：程序集从临时副本加载，JigsawAPI 里的 dll 不进入进程，
            // 删除插件时就不会出现「文件正被另一进程使用」
            shadow = PluginLoader.CreateShadow(dir);
            var shadowEntry = shadow == null ? null : Path.Combine(shadow, entry);
            var loadPath = shadowEntry != null && File.Exists(shadowEntry) ? shadowEntry : entryPath;
            if (loadPath == entryPath)
            {
                PluginLoader.DeleteShadow(shadow);
                shadow = null;
            }

            alc = new PluginLoadContext(loadPath);
            var assembly = alc.LoadFromAssemblyPath(loadPath);
            var type = assembly.GetType(manifest.Type, throwOnError: false)
                       ?? throw new InvalidOperationException("找不到类型：" + manifest.Type);

            if (Activator.CreateInstance(type) is not IJigsawPlugin instance)
                throw new InvalidOperationException("类型没有实现 IJigsawPlugin：" + manifest.Type);

            var plugin = new LoadedPlugin
            {
                Manifest = manifest,
                DirectoryPath = dir,
                ShadowPath = shadow,
                LoadContext = alc,
                Instance = instance
            };

            plugin.Events = new PluginEvents(this, plugin);
            plugin.Ui = new PluginUi(this, plugin);
            plugin.Theme = new PluginTheme(this, plugin);
            plugin.Shell = new PluginShell(this);
            plugin.Hooks = new PluginHooks(this, plugin);

            var context = new PluginContext(this, plugin, new JigsawConfig(Path.Combine(dir, "config.json")));
            instance.OnLoad(context);

            _plugins.Add(plugin);
            if (state != null) state.Error = null;
            RememberHash(manifest.Id, hash);
            WriteLog($"已加载插件：{manifest.Name} {manifest.Version}（{manifest.Id}）");

            var expected = PluginLoader.ReferencedLauncherVersion(assembly);
            var current = typeof(JigsawHost).Assembly.GetName().Version;
            if (expected != null && current != null && expected != current)
            {
                WriteLog($"提示：插件 {manifest.Id} 是针对 CometWorld {expected} 编译的，当前是 {current}；" +
                         "若插件报 MissingMethodException / TypeLoadException，重新编译插件即可");
            }
        }
        catch (Exception ex)
        {
            if (state != null) state.Error = ex.Message;
            WriteLog($"插件加载失败：{manifest.Id} - {ex.Message}");
            try { alc?.Unload(); } catch { }
            ForceCollect();
            PluginLoader.DeleteShadow(shadow);
        }
    }

    private void UnloadPlugin(LoadedPlugin plugin, bool callOnUnload)
    {
        if (callOnUnload)
        {
            try { plugin.Instance?.OnUnload(); }
            catch (Exception ex) { WriteLog($"插件卸载出错：{plugin.Manifest.Id} - {ex.Message}"); }
        }

        try { plugin.Theme?.ResetAll(); } catch { }

        // 接管了菜单就还原成内置的
        if (ReferenceEquals(_menuOwner, plugin)) RestoreMenu(plugin);

        // 插件打的界面补丁一并撤掉
        if (_patches.RemoveAll(e => ReferenceEquals(e.Owner, plugin)) > 0)
            WriteLog($"插件 {plugin.Manifest.Id} 的界面补丁已清理");

        // 注销它注册的菜单样式；如果用户当前选的正是它，回落到内置 SAO 菜单
        if (_menuStyles.RemoveAll(e => ReferenceEquals(e.Owner, plugin)) > 0)
        {
            MenuStylesChanged?.Invoke();

            var prefix = $"jigsaw:plugin:{plugin.Manifest.Id}:";
            if (_settings != null &&
                _settings.EffectiveMenuStyle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _settings.MenuStyle = "sao";
                _settings.UseSaoMenu = true;
                _settings.Save();
                WriteLog($"插件 {plugin.Manifest.Id} 已卸载，菜单样式回落到内置 SAO 菜单");
            }
        }

        foreach (var overlay in plugin.Overlays.ToList())
        {
            try { (_root as Panel)?.Children.Remove(overlay); } catch { }
        }
        plugin.Overlays.Clear();

        if (plugin.NavHandler != null && ReferenceEquals(_navigationHandler, plugin.NavHandler)) _navigationHandler = null;
        if (plugin.LaunchHandler != null && ReferenceEquals(_launchHandler, plugin.LaunchHandler)) _launchHandler = null;
        plugin.NavHandler = null;
        plugin.LaunchHandler = null;

        foreach (var page in _pages.Where(p => ReferenceEquals(p.Owner, plugin)).ToList())
        {
            if (page.Element != null)
            {
                try { (_pageHost as Panel)?.Children.Remove(page.Element); } catch { }
            }
            _pages.Remove(page);
        }

        plugin.Events?.Clear();
        plugin.Hooks = null;
        plugin.Instance = null;
        plugin.Ui = null;
        plugin.Theme = null;
        plugin.Events = null;
        plugin.Shell = null;

        try { plugin.LoadContext?.Unload(); } catch { }
        plugin.LoadContext = null;

        // Unload 只是打标记，要等 GC 真正回收，插件持有的文件句柄才会放开
        ForceCollect();
        PluginLoader.DeleteShadow(plugin.ShadowPath);
        plugin.ShadowPath = null;

        _plugins.Remove(plugin);
    }

    /// <summary>重载一个插件（先卸载再重新加载）</summary>
    public bool Reload(string pluginId)
    {
        var state = _states.FirstOrDefault(s => string.Equals(s.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (state == null) return false;

        var running = _plugins.FirstOrDefault(p => p.Manifest.Id == state.Manifest.Id);
        if (running != null) UnloadPlugin(running, callOnUnload: true);

        var dir = Directory.Exists(Path.Combine(PluginLoader.Root, state.Manifest.Id))
            ? Path.Combine(PluginLoader.Root, state.Manifest.Id)
            : DirectoryOf(state.Manifest.Id);

        state.Error = null;
        LoadOne(dir, state.Manifest);
        return state.Error == null;    // 真正加载成功才算成功（指纹不符之类会失败）
    }

    /// <summary>重载全部插件</summary>
    public void ReloadAll()
    {
        foreach (var plugin in _plugins.ToList()) UnloadPlugin(plugin, callOnUnload: true);
        _states.Clear();
        LoadAll();
    }

    /// <summary>启用 / 禁用插件（写进配置，本次运行立即生效）</summary>
    public bool SetEnabled(string pluginId, bool enabled)
    {
        if (_settings == null) return false;

        var state = _states.FirstOrDefault(s => string.Equals(s.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (state == null) return false;

        _settings.DisabledPlugins.RemoveAll(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (!enabled) _settings.DisabledPlugins.Add(pluginId);
        _settings.Save();

        if (enabled) return Reload(pluginId);

        var running = _plugins.FirstOrDefault(p => p.Manifest.Id == state.Manifest.Id);
        if (running != null) UnloadPlugin(running, callOnUnload: true);
        return true;
    }

    private static string DirectoryOf(string pluginId) =>
        PluginLoader.Discover().FirstOrDefault(d => d.Manifest?.Id == pluginId).Directory
        ?? Path.Combine(PluginLoader.Root, pluginId);

    // ================= 设置页「插件」用的管理接口 =================

    /// <summary>某个插件当前是否真的在跑</summary>
    public bool IsRunning(string pluginId) =>
        _plugins.Any(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>入口 dll 的完整路径；插件还没登记也能按磁盘上的 plugin.json 推出来</summary>
    public string EntryPath(string pluginId)
    {
        var directory = DirectoryOf(pluginId);
        var manifest = PluginLoader.ReadManifest(directory, out _);
        var entry = string.IsNullOrWhiteSpace(manifest?.Entry) ? pluginId + ".dll" : manifest!.Entry;
        return Path.Combine(directory, entry);
    }

    /// <summary>入口 dll 的 SHA256（读不到返回空串）；直接按磁盘算，不依赖插件是否已加载</summary>
    public string EntryHash(string pluginId)
    {
        var path = EntryPath(pluginId);
        return File.Exists(path) ? PluginRiskScan.Hash(path) : "";
    }

    /// <summary>配置里批准过的指纹（从没批准过返回空串）</summary>
    public string ApprovedHash(string pluginId) =>
        _settings != null && _settings.PluginHashes.TryGetValue(pluginId, out var hash) ? hash : "";

    /// <summary>入口文件和上次批准的指纹不一样（被替换过）</summary>
    public bool HasHashMismatch(string pluginId) => IsHashChanged(pluginId, EntryHash(pluginId));

    /// <summary>把当前文件记为已批准（重新信任时用）</summary>
    public void ApproveCurrentHash(string pluginId)
    {
        var hash = EntryHash(pluginId);
        if (hash.Length > 0) RememberHash(pluginId, hash);
    }

    /// <summary>按目录加载 / 重载一个插件（设置页添加插件、重新信任都走这里）</summary>
    public bool LoadFromDirectory(string directory)
    {
        var manifest = PluginLoader.ReadManifest(directory, out var error);
        if (manifest == null)
        {
            WriteLog("插件目录无效：" + (error ?? directory));
            return false;
        }

        var running = _plugins.FirstOrDefault(p => SameId(p.Manifest.Id, manifest.Id));
        if (running != null) UnloadPlugin(running, callOnUnload: true);

        var state = _states.FirstOrDefault(s => SameId(s.Manifest.Id, manifest.Id));
        if (state == null)
        {
            state = new JigsawPluginState { Manifest = manifest };
            _states.Add(state);
        }
        else
        {
            state.Manifest.Name = manifest.Name;
            state.Manifest.Version = manifest.Version;
            state.Manifest.Author = manifest.Author;
            state.Manifest.Description = manifest.Description;
            state.Manifest.Entry = manifest.Entry;
            state.Manifest.Type = manifest.Type;
            state.Manifest.ApiLevel = manifest.ApiLevel;
            state.Manifest.Enabled = manifest.Enabled;
            state.Manifest.Icon = manifest.Icon;
            state.Manifest.Platform = manifest.Platform;
            state.Error = null;
        }

        if (!manifest.Enabled)
        {
            state.Error = "plugin.json 里 enabled = false";
            return false;
        }

        if (_settings?.DisabledPlugins.Contains(manifest.Id, StringComparer.OrdinalIgnoreCase) == true)
        {
            state.Error = "在禁用列表里";
            return false;
        }

        LoadOne(directory, state.Manifest);
        return state.Error == null;
    }

    /// <summary>重新信任：把当前文件指纹记为已批准，然后重新加载</summary>
    public bool TrustAndReload(string pluginId)
    {
        ApproveCurrentHash(pluginId);
        WriteLog($"已重新信任插件 {pluginId} 的当前文件版本。");
        return LoadFromDirectory(DirectoryOf(pluginId));
    }

    /// <summary>
    /// 删除插件：先卸载并等程序集真正被回收，再删掉 JigsawAPI 下属于它的目录。
    /// 万一还有文件被占用，就把整个目录改名留给下次启动清理，这次照样算删除成功。
    /// </summary>
    public bool DeletePlugin(string pluginId, out string message)
    {
        message = "";

        var directory = Path.GetFullPath(DirectoryOf(pluginId));
        var root = Path.GetFullPath(PluginLoader.Root).TrimEnd(Path.DirectorySeparatorChar);
        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            message = "拒绝删除 JigsawAPI 目录之外的路径：" + directory;
            return false;
        }

        var running = _plugins.FirstOrDefault(p => SameId(p.Manifest.Id, pluginId));
        if (running != null) UnloadPlugin(running, callOnUnload: true);
        else ForceCollect();

        // 卸载只是打标记，文件句柄要等 GC 回收后才放开；重试几次基本都能删干净
        var removed = false;
        for (var attempt = 0; attempt < 5 && !removed; attempt++)
        {
            if (!Directory.Exists(directory))
            {
                removed = true;
                break;
            }

            try
            {
                Directory.Delete(directory, true);
                removed = true;
            }
            catch
            {
                ForceCollect();
                Thread.Sleep(100);
            }
        }

        // 还被占用：整个目录改名挪开，JigsawAPI 里不再有它，下次启动统一清
        string? leftover = null;
        if (!removed)
        {
            var moved = Path.Combine(root, Path.GetFileName(directory) + ".deleting-" + DateTime.Now.Ticks);
            try
            {
                Directory.Move(directory, moved);
                leftover = moved;
            }
            catch
            {
                leftover = directory;
            }

            RegisterPendingDelete(leftover);
        }

        _states.RemoveAll(s => SameId(s.Manifest.Id, pluginId));
        if (_settings != null)
        {
            _settings.DisabledPlugins.RemoveAll(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));

            // 目录都没挪走的话插件下次还会被扫到，先写进禁用列表
            if (leftover != null && string.Equals(leftover, directory, StringComparison.OrdinalIgnoreCase))
                _settings.DisabledPlugins.Add(pluginId);

            _settings.PluginHashes.Remove(pluginId);
            _settings.Save();
        }

        if (leftover == null)
        {
            WriteLog($"插件已删除：{pluginId}");
        }
        else
        {
            WriteLog($"插件已卸载，仍有文件被占用，已安排下次启动清理：{leftover}");
            message = "插件已卸载，但有文件正被占用，已安排在下次启动时自动删干净。";
        }

        return true;
    }

    private static bool SameId(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>多次强制回收：可卸载上下文要等对象真的被回收，程序集文件才会放开</summary>
    private static void ForceCollect()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>删不掉的插件目录记在这里，下次启动先清一遍</summary>
    private static string PendingDeleteFile => Path.Combine(PluginLoader.Root, ".pending-delete.txt");

    /// <summary>把没删掉的路径排进下次启动的清理队列</summary>
    private static void RegisterPendingDelete(string path)
    {
        try
        {
            var lines = File.Exists(PendingDeleteFile)
                ? File.ReadAllLines(PendingDeleteFile).Where(l => l.Trim().Length > 0).ToList()
                : new List<string>();

            if (!lines.Contains(path, StringComparer.OrdinalIgnoreCase)) lines.Add(path);
            File.WriteAllLines(PendingDeleteFile, lines);
        }
        catch
        {
            // 记不下来就留着，不影响这次删除的结果
        }
    }

    /// <summary>启动时清掉上次留下的删除队列</summary>
    private static void CleanPendingDeletes()
    {
        try
        {
            if (!File.Exists(PendingDeleteFile)) return;

            var left = new List<string>();
            foreach (var path in File.ReadAllLines(PendingDeleteFile).Where(l => l.Trim().Length > 0))
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    else if (File.Exists(path)) File.Delete(path);
                }
                catch
                {
                    left.Add(path);
                }
            }

            if (left.Count == 0) File.Delete(PendingDeleteFile);
            else File.WriteAllLines(PendingDeleteFile, left);
        }
        catch
        {
            // 忽略清理失败
        }
    }

    /// <summary>配置里批准过的指纹和当前文件不一致（没批准过不算不一致）</summary>
    private bool IsHashChanged(string pluginId, string hash)
    {
        if (hash.Length == 0 || _settings == null) return false;
        return _settings.PluginHashes.TryGetValue(pluginId, out var approved)
               && approved.Length > 0
               && !string.Equals(approved, hash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>第一次加载时记住指纹；文件没变就不再写盘</summary>
    private void RememberHash(string pluginId, string hash)
    {
        if (hash.Length == 0 || _settings == null) return;
        if (_settings.PluginHashes.TryGetValue(pluginId, out var approved)
            && string.Equals(approved, hash, StringComparison.OrdinalIgnoreCase)) return;

        _settings.PluginHashes[pluginId] = hash;
        _settings.Save();
    }

    // ================= 事件转发 =================

    /// <summary>页面切换后调用，参数是页面 tag</summary>
    public void SetCurrentPage(string tag)
    {
        _currentPage = tag ?? "";
        foreach (var plugin in _plugins.ToList()) plugin.Events?.RaisePageShown(_currentPage);
    }

    /// <summary>每秒调用一次</summary>
    public void NotifyTick()
    {
        foreach (var plugin in _plugins.ToList()) plugin.Events?.RaiseTick();
    }

    /// <summary>启动器写日志时调用</summary>
    public void NotifyLog(string line)
    {
        foreach (var plugin in _plugins.ToList()) plugin.Events?.RaiseLogWritten(line);
    }

    /// <summary>宿主重建界面后调用，参数是区域名</summary>
    public void NotifyHostRefreshed(string area)
    {
        foreach (var plugin in _plugins.ToList()) plugin.Events?.RaiseHostRefreshed(area);
    }

    // ================= 内部工具 =================

    /// <summary>插件清单文本（终端 plugin 命令用）</summary>
    public string Describe()
    {
        if (_states.Count == 0) return "JigsawAPI 目录里没有插件。目录：" + PluginLoader.Root;

        var lines = new List<string>();
        foreach (var state in _states)
        {
            var id = state.Manifest.Id;
            string status;

            if (!state.Manifest.Enabled) status = "已禁用（plugin.json）";
            else if (state.Error != null) status = "加载失败：" + state.Error;
            else if (_plugins.Any(p => p.Manifest.Id == id)) status = "运行中";
            else if (_settings?.DisabledPlugins.Contains(id, StringComparer.OrdinalIgnoreCase) == true) status = "已禁用";
            else status = "未加载";

            lines.Add($"  {id,-20} {state.Manifest.Name,-16} {state.Manifest.Version,-10} {status}");
        }

        lines.Add("");
        lines.Add("目录：" + PluginLoader.Root);
        return string.Join(Environment.NewLine, lines);
    }

    private void Navigate(string pageTag)
    {
        var dispatcher = _dispatcher;
        if (dispatcher == null) return;
        dispatcher.TryEnqueue(() => _navigate?.Invoke(pageTag));
    }

    private void LogFromPlugin(string pluginId, string message) =>
        WriteLog($"[{pluginId}] {message}");

    private void AddOverlay(LoadedPlugin plugin, FrameworkElement element)
    {
        if (_root is not Panel panel) return;
        if (!plugin.Overlays.Contains(element)) plugin.Overlays.Add(element);
        if (!panel.Children.Contains(element)) panel.Children.Add(element);
    }

    private void RemoveOverlay(LoadedPlugin plugin, FrameworkElement element)
    {
        plugin.Overlays.Remove(element);
        try { (_root as Panel)?.Children.Remove(element); } catch { }
    }

    /// <summary>插件舞台：根元素上的全屏 Grid，z 序最上，默认隐藏</summary>
    private Grid EnsureStage()
    {
        if (_stage != null) return _stage;

        var grid = new Grid { Name = "JigsawStage", Visibility = Visibility.Collapsed };
        Canvas.SetZIndex(grid, 100);
        if (_root is Panel panel) panel.Children.Add(grid);
        _stage = grid;
        return grid;
    }

    /// <summary>把元素从当前父容器上摘下来</summary>
    private static bool DetachElement(FrameworkElement element)
    {
        switch (element.Parent)
        {
            case Panel panel:
                panel.Children.Remove(element);
                return true;
            case ContentControl content when ReferenceEquals(content.Content, element):
                content.Content = null;
                return true;
            case Border border when ReferenceEquals(border.Child, element):
                border.Child = null;
                return true;
            case Viewbox viewbox when ReferenceEquals(viewbox.Child, element):
                viewbox.Child = null;
                return true;
            default:
                return false;
        }
    }

    // ================= 菜单接管 =================

    /// <summary>当前是否有插件接管了菜单</summary>
    public bool HasCustomMenu => _menuOwner != null && _menuElement != null;

    /// <summary>
    /// 菜单容器：优先用主窗口 XAML 里的 PluginMenuHost；
    /// 找不到（或 UI 被整体重建过）就自己造一个铺满根元素的 Grid。
    /// </summary>
    private Panel? EnsureMenuHost()
    {
        if (_menuHost is { } existing && _root is Panel rootPanel && rootPanel.Children.Contains(existing))
            return existing;

        try
        {
            if (_root?.FindName("PluginMenuHost") is Panel found)
            {
                _menuHost = found;
                return found;
            }
        }
        catch
        {
            // FindName 找不到时继续自己造
        }

        if (_root is Panel panel)
        {
            var grid = new Grid { Name = "PluginMenuHost", Visibility = Visibility.Collapsed };
            Canvas.SetZIndex(grid, 120);
            panel.Children.Add(grid);
            _menuHost = grid;
            return grid;
        }

        return null;
    }

    /// <summary>插件接管菜单：创建它的界面并挂进容器（此时还不可见，等打开菜单时再显示）</summary>
    private bool ReplaceMenu(LoadedPlugin owner, Func<FrameworkElement>? factory)
    {
        if (factory == null) return RestoreMenu(owner);

        // 先到先得：已经被别的插件占用就不让抢
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner)) return false;

        var host = EnsureMenuHost();
        if (host == null) return false;

        try
        {
            var element = factory();
            if (element == null) return false;

            if (_menuElement != null) host.Children.Remove(_menuElement);
            if (!host.Children.Contains(element)) host.Children.Add(element);
            host.Visibility = Visibility.Collapsed;

            _menuOwner = owner;
            _menuFactory = factory;
            _menuElement = element;
            WriteLog($"插件接管菜单：{owner.Manifest.Id}");
            return true;
        }
        catch (Exception ex)
        {
            WriteLog($"插件菜单创建失败：{owner.Manifest.Id} - {ex.Message}");
            return false;
        }
    }

    /// <summary>恢复内置菜单（只允许占用者自己恢复）</summary>
    private bool RestoreMenu(LoadedPlugin owner)
    {
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner)) return false;
        if (_menuOwner == null) return false;

        try
        {
            if (_menuElement != null) _menuHost?.Children.Remove(_menuElement);
            if (_menuHost != null) _menuHost.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 容器已经不在了，忽略
        }

        WriteLog($"插件已恢复内置菜单：{_menuOwner.Manifest.Id}");
        _menuOwner = null;
        _menuFactory = null;
        _menuElement = null;
        return true;
    }

    /// <summary>
    /// 主窗口开 / 关菜单时调用：有插件接管就切换它的显隐并通知插件。
    /// 返回 false 表示没人接管，主窗口走内置菜单。
    /// </summary>
    public bool ShowCustomMenu(bool open)
    {
        if (!HasCustomMenu) return false;

        try
        {
            var host = EnsureMenuHost();
            if (host == null) return false;

            host.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            _menuVisible = open;

            // 主窗口的「菜单开着」标志跟着走，ESC / 手势状态才不会错乱
            if (_window is MainWindow main) main.SyncMenuFlag(open);

            _menuOwner?.Ui?.RaiseMenuToggled(open);
            return true;
        }
        catch (Exception ex)
        {
            WriteLog("插件菜单显示失败：" + ex.Message);
            return false;
        }
    }

    // ================= 菜单样式（设置页下拉里的可选菜单） =================

    /// <summary>插件注册一个可选的菜单样式；用户选中它时由宿主接管</summary>
    private bool RegisterMenuStyle(LoadedPlugin owner, string id, string displayName, Func<FrameworkElement> factory)
    {
        if (string.IsNullOrWhiteSpace(id) || factory == null) return false;

        // 同一个插件重复注册同一个 id：覆盖旧的
        _menuStyles.RemoveAll(e => ReferenceEquals(e.Owner, owner)
            && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

        var key = $"plugin:{owner.Manifest.Id}:{id}";
        _menuStyles.Add(new MenuStyleEntry
        {
            Key = key,
            Id = id,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? id : displayName,
            Factory = factory,
            Owner = owner
        });

        WriteLog($"插件注册菜单样式：{key}");
        MenuStylesChanged?.Invoke();

        // 用户上次选的正是它：注册完直接接管，不用再点一次
        if (string.Equals(_settings?.EffectiveMenuStyle, key, StringComparison.OrdinalIgnoreCase))
            ReplaceMenu(owner, factory);

        return true;
    }

    private bool UnregisterMenuStyle(LoadedPlugin owner, string id)
    {
        var removed = _menuStyles.RemoveAll(e => ReferenceEquals(e.Owner, owner)
            && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

        if (removed == 0) return false;

        MenuStylesChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// 设置页选中某一项时调用：内置项（sao / legacy）让插件退让，插件项让对应插件接管。
    /// 返回 false 表示这一项找不到（插件已被禁用）。
    /// </summary>
    public bool SelectMenuStyle(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        if (key is "sao" or "legacy")
        {
            if (_menuOwner != null) RestoreMenu(_menuOwner);
            return true;
        }

        var entry = _menuStyles.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return false;

        // 先让当前占用者退让，否则会被 ReplaceMenu 的「先到先得」挡下来
        if (_menuOwner != null) RestoreMenu(_menuOwner);

        return ReplaceMenu(entry.Owner, entry.Factory);
    }

    // ================= 通用 UI 补丁（插件改宿主任意控件，重建后自动重放） =================

    /// <summary>插件给宿主控件打补丁</summary>
    private bool Patch(LoadedPlugin owner, string elementName, Action<FrameworkElement> action, string? id)
    {
        if (string.IsNullOrWhiteSpace(elementName) || action == null) return false;

        var key = string.IsNullOrWhiteSpace(id) ? "patch:" + elementName : "patch:" + id;
        _patches.RemoveAll(e => ReferenceEquals(e.Owner, owner)
            && string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase));

        _patches.Add(new PatchEntry
        {
            Id = key,
            Target = elementName,
            Action = action,
            Owner = owner
        });

        WriteLog($"插件注册界面补丁：{owner.Manifest.Id} → {elementName}");
        ReplayPatchesFor(owner, force: true);
        return true;
    }

    /// <summary>撤掉补丁；id 为空表示撤掉这个插件的全部补丁</summary>
    private bool Unpatch(LoadedPlugin owner, string id)
    {
        var removed = string.IsNullOrWhiteSpace(id)
            ? _patches.RemoveAll(e => ReferenceEquals(e.Owner, owner))
            : _patches.RemoveAll(e => ReferenceEquals(e.Owner, owner)
                && string.Equals(e.Id, "patch:" + id, StringComparison.OrdinalIgnoreCase));

        return removed > 0;
    }

    /// <summary>重放全部补丁（界面重建后由节流器触发，插件一般不用手动调）</summary>
    public void ReplayPatches() => ReplayPatchesFor(null, force: false);

    /// <summary>重放补丁：owner 非空只重放该插件的，force = 即使同一个元素也再执行一次</summary>
    private void ReplayPatchesFor(LoadedPlugin? owner, bool force)
    {
        if (_patches.Count == 0 || _root == null) return;

        foreach (var entry in _patches.ToList())
        {
            if (owner != null && !ReferenceEquals(entry.Owner, owner)) continue;

            try
            {
                if (_root.FindName(entry.Target) is not FrameworkElement target) continue;

                // 同一个元素不重复打补丁；界面重建后得到了新对象才会再执行
                if (!force && ReferenceEquals(target, entry.LastElement)) continue;

                entry.LastElement = target;
                entry.Action(target);
            }
            catch (Exception ex)
            {
                WriteLog($"界面补丁执行失败：{entry.Owner.Manifest.Id} → {entry.Target} - {ex.Message}");
            }
        }
    }

    /// <summary>LayoutUpdated 每帧都来，节流成 250ms 最多重放一次</summary>
    private void SchedulePatchReplay()
    {
        if (_patches.Count == 0 || _patchReplayQueued) return;
        if ((DateTime.UtcNow - _lastPatchReplay).TotalMilliseconds < 250) return;

        var queue = _root?.DispatcherQueue;
        if (queue == null) return;

        _patchReplayQueued = true;
        queue.TryEnqueue(() =>
        {
            _patchReplayQueued = false;
            _lastPatchReplay = DateTime.UtcNow;
            ReplayPatches();
        });
    }

    /// <summary>插件自己开 / 关菜单（没接管时返回 false）</summary>
    public bool SetMenuVisible(bool visible) => HasCustomMenu && ShowCustomMenu(visible);

    /// <summary>插件接管时菜单是否开着</summary>
    public bool IsMenuVisible => _menuVisible;

    /// <summary>把元素挂到指定容器（先摘下来，避免重复父级）</summary>
    private static bool AttachElement(FrameworkElement element, Panel parent)
    {
        if (element == null || parent == null) return false;
        if (ReferenceEquals(element.Parent, parent) && parent.Children.Contains(element)) return true;

        DetachElement(element);
        parent.Children.Add(element);
        return true;
    }

    /// <summary>移除宿主的全部直接子元素（保留插件舞台与菜单容器）</summary>
    private void ClearHostUi()
    {
        if (_root is not Panel panel) return;

        // 插件菜单元素先摘下来，等容器清完再挂回去，不然会跟着容器一起被丢掉
        var menuElement = _menuElement;
        if (menuElement != null && _menuHost != null) _menuHost.Children.Remove(menuElement);

        foreach (var child in panel.Children.OfType<FrameworkElement>().ToList())
        {
            if (ReferenceEquals(child, _stage)) continue;
            if (ReferenceEquals(child, _menuHost)) continue;
            panel.Children.Remove(child);
        }

        if (menuElement != null && _menuHost != null && !_menuHost.Children.Contains(menuElement))
            _menuHost.Children.Add(menuElement);
    }

    /// <summary>插件页面容器：内容区里的一块 Grid，盖住六个内置页面</summary>
    private Grid EnsurePageHost()
    {
        if (_pageHost != null) return _pageHost;

        var content = (HostRoot.FindName("ContentArea") as Panel) ?? (HostRoot as Panel);
        var grid = new Grid { Name = "JigsawPageHost", Visibility = Visibility.Collapsed };

        if (content is Panel panel) panel.Children.Add(grid);
        _pageHost = grid;
        return grid;
    }

    /// <summary>注册页面：内置 tag 不允许占用</summary>
    private bool RegisterPage(LoadedPlugin owner, string tag, Func<FrameworkElement> factory)
    {
        if (string.IsNullOrWhiteSpace(tag) || factory == null) return false;
        if (JigsawPages.Builtin.Contains(tag, StringComparer.OrdinalIgnoreCase)) return false;

        _pages.RemoveAll(p => p.Tag == tag && ReferenceEquals(p.Owner, owner));
        _pages.Add(new PageEntry { Tag = tag, Factory = factory, Owner = owner });
        EnsurePageHost();
        return true;
    }

    private bool UnregisterPage(LoadedPlugin owner, string tag)
    {
        var page = _pages.FirstOrDefault(p => p.Tag == tag && ReferenceEquals(p.Owner, owner));
        if (page == null) return false;

        if (page.Element != null)
        {
            try { (_pageHost as Panel)?.Children.Remove(page.Element); } catch { }
        }
        _pages.Remove(page);
        return true;
    }

    /// <summary>是否有插件注册了这个 tag</summary>
    public bool HasPage(string tag) => _pages.Any(p => string.Equals(p.Tag, tag, StringComparison.OrdinalIgnoreCase));

    /// <summary>已注册的插件页面</summary>
    public IEnumerable<string> PageTags => _pages.Select(p => p.Tag);

    /// <summary>显示插件页面：首次显示时调用 factory 建内容</summary>
    public bool TryShowPage(string tag)
    {
        var page = _pages.FirstOrDefault(p => string.Equals(p.Tag, tag, StringComparison.OrdinalIgnoreCase));
        if (page == null) return false;

        var host = EnsurePageHost();

        page.Element ??= page.Factory();
        foreach (var other in _pages)
            if (!ReferenceEquals(other, page) && other.Element != null) other.Element.Visibility = Visibility.Collapsed;

        if (!host.Children.Contains(page.Element)) host.Children.Add(page.Element);
        page.Element.Visibility = Visibility.Visible;
        host.Visibility = Visibility.Visible;
        return true;
    }

    /// <summary>隐藏插件页面（切回内置页时用）</summary>
    public void HidePluginPages()
    {
        if (_pageHost != null) _pageHost.Visibility = Visibility.Collapsed;
    }

    /// <summary>导航接管：有插件处理返回 true，宿主跳过内置切页</summary>
    public bool TryInterceptNavigation(string tag)
    {
        var handler = _navigationHandler;
        if (handler == null) return false;

        try
        {
            return handler(tag);
        }
        catch (Exception ex)
        {
            WriteLog($"导航拦截出错：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>启动游戏接管：有插件处理返回 true，宿主跳过内置启动流程</summary>
    public async Task<bool> TryInterceptLaunchAsync()
    {
        var handler = _launchHandler;
        if (handler == null) return false;

        try
        {
            return await handler();
        }
        catch (Exception ex)
        {
            WriteLog($"启动拦截出错：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private void WriteLog(string message)
    {
        try
        {
            LogHub.Write($"[{DateTime.Now:HH:mm:ss}] [Jigsaw] {message}");
        }
        catch
        {
            // 忽略写日志失败
        }
    }

    // ================= UI 线程 =================

    /// <summary>把 UI 操作排到 UI 线程；本来就在 UI 线程时直接执行</summary>
    private void RunOnUiThread(Action action)
    {
        var dispatcher = _dispatcher;
        if (dispatcher == null) return;

        if (dispatcher.HasThreadAccess)
        {
            Execute(action);
            return;
        }

        dispatcher.TryEnqueue(() => Execute(action));
    }

    /// <summary>在 UI 线程取值：本来就在 UI 线程直接执行，否则封送并等待，超时返回 fallback</summary>
    private T InvokeOnUiThread<T>(Func<T> func, T fallback, int timeoutMs = 2000)
    {
        var dispatcher = _dispatcher;
        if (dispatcher == null) return fallback;
        if (dispatcher.HasThreadAccess)
        {
            try { return func(); } catch { return fallback; }
        }

        using var done = new ManualResetEventSlim(false);
        var result = fallback;
        var queued = dispatcher.TryEnqueue(() =>
        {
            try { result = func(); }
            catch { }
            finally { done.Set(); }
        });

        if (!queued) return fallback;
        done.Wait(timeoutMs);
        return result;
    }

    private void Execute(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            WriteLog($"插件界面操作出错：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // ================= 异常兜底 =================

    /// <summary>
    /// 判断异常是否来自某个已加载插件：是则记日志、把该插件写进禁用列表并卸载，返回 true。
    /// 调用方（App 的全局异常处理）据此把异常标记为已处理，避免整个启动器退出。
    /// </summary>
    public bool TryHandlePluginCrash(Exception? ex)
    {
        if (ex == null) return false;

        var text = ex.ToString();

        var hit = _plugins.FirstOrDefault(p => CrashLooksLike(text, p.Manifest, p.DirectoryPath));
        if (hit == null)
        {
            // 插件可能已经被卸载，但它的定时器 / 后台线程还在跑（旧版插件的常见问题）。
            // 这时运行列表里已经没有它，只能按已发现清单再兜一次，避免整个启动器被拖崩。
            var stale = _states.FirstOrDefault(s =>
                CrashLooksLike(text, s.Manifest, DirectoryOf(s.Manifest.Id)));
            if (stale == null) return false;

            WriteLog($"插件抛出未处理异常（已不在运行列表），已禁用：{stale.Manifest.Id} - {ex.GetType().Name}: {ex.Message}");
            try
            {
                if (_settings != null
                    && !_settings.DisabledPlugins.Contains(stale.Manifest.Id, StringComparer.OrdinalIgnoreCase))
                {
                    _settings.DisabledPlugins.Add(stale.Manifest.Id);
                    _settings.Save();
                }
            }
            catch
            {
                // 忽略写配置失败
            }

            stale.Error = "运行期抛出未处理异常，已自动禁用：" + ex.Message;
            return true;
        }

        WriteLog($"插件抛出未处理异常，已自动禁用：{hit.Manifest.Id} - {ex.GetType().Name}: {ex.Message}");

        try
        {
            if (_settings != null)
            {
                if (!_settings.DisabledPlugins.Contains(hit.Manifest.Id, StringComparer.OrdinalIgnoreCase))
                    _settings.DisabledPlugins.Add(hit.Manifest.Id);
                _settings.Save();
            }
        }
        catch
        {
            // 忽略写配置失败
        }

        var state = _states.FirstOrDefault(s => s.Manifest.Id == hit.Manifest.Id);
        if (state != null) state.Error = "运行期抛出未处理异常，已自动禁用：" + ex.Message;

        try { UnloadPlugin(hit, callOnUnload: false); } catch { }
        return true;
    }

    /// <summary>异常堆栈里是否出现这个插件的入口名或目录</summary>
    private static bool CrashLooksLike(string text, JigsawPluginManifest manifest, string? directory)
    {
        var entry = string.IsNullOrWhiteSpace(manifest.Entry) ? manifest.Id + ".dll" : manifest.Entry;
        var name = Path.GetFileNameWithoutExtension(entry);

        return (name.Length > 1 && text.Contains(name, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrWhiteSpace(directory)
                   && text.Contains(directory, StringComparison.OrdinalIgnoreCase));
    }

    // ================= 插件侧的实现 =================

    private sealed class PluginContext : IJigsawContext
    {
        private readonly JigsawHost _host;
        private readonly LoadedPlugin _plugin;

        public PluginContext(JigsawHost host, LoadedPlugin plugin, JigsawConfig config)
        {
            _host = host;
            _plugin = plugin;
            Config = config;
        }

        public string Id => _plugin.Manifest.Id;

        public string Directory => _plugin.DirectoryPath;

        public string Version => _plugin.Manifest.Version;

        public JigsawConfig Config { get; }

        public IJigsawUi Ui => _plugin.Ui!;

        public IJigsawTheme Theme => _plugin.Theme!;

        public IJigsawShellHost Shell => _plugin.Shell!;

        public IJigsawHooks Hooks => _plugin.Hooks!;

        public IJigsawEvents Events => _plugin.Events!;

        public object Launcher => _host.HostWindow;

        public void Log(string message) => _host.LogFromPlugin(Id, message);
    }

    private sealed class PluginShell : IJigsawShellHost
    {
        private readonly JigsawHost _host;

        public PluginShell(JigsawHost host) => _host = host;

        public void AddCommand(string name, string usage, string description,
            Func<JigsawCommandContext, Task<string?>> handler, params string[] aliases) =>
            _host.HostShell.Add(name, usage, description, "插件",
                ctx => handler(Convert(ctx)), aliases);

        private static JigsawCommandContext Convert(ShellContext ctx) => new()
        {
            Raw = ctx.Raw,
            Name = ctx.Name,
            Args = ctx.Args,
            ArgsText = ctx.ArgsText
        };
    }

    private sealed class PluginUi : IJigsawUi
    {
        private readonly JigsawHost _host;
        private readonly LoadedPlugin _plugin;

        public PluginUi(JigsawHost host, LoadedPlugin plugin)
        {
            _host = host;
            _plugin = plugin;
        }

        public Window Window => _host.HostWindow;

        public FrameworkElement Root => _host.HostRoot;

        public string CurrentPage => _host.HostPage;

        public bool Navigate(string pageTag)
        {
            if (string.IsNullOrWhiteSpace(pageTag)) return false;
            _host.Navigate(pageTag);
            return true;
        }

        public FrameworkElement? Find(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            return _host.InvokeOnUiThread(() =>
            {
                try
                {
                    if (Root.FindName(name) is FrameworkElement named) return named;
                }
                catch
                {
                    // FindName 对部分元素会抛异常，继续走树遍历
                }

                return Snapshot().FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
            }, null);
        }

        public T? FindFirst<T>() where T : FrameworkElement => All().OfType<T>().FirstOrDefault();

        public IEnumerable<FrameworkElement> All() =>
            _host.InvokeOnUiThread(Snapshot, new List<FrameworkElement>());

        public void AddOverlay(FrameworkElement element) => _host.RunOnUiThread(() => _host.AddOverlay(_plugin, element));

        public void RemoveOverlay(FrameworkElement element) => _host.RunOnUiThread(() => _host.RemoveOverlay(_plugin, element));

        public FrameworkElement Stage =>
            _host.InvokeOnUiThread<FrameworkElement>(() => _host.EnsureStage(), _host.HostRoot);

        public IEnumerable<FrameworkElement> HostChildren() =>
            _host.InvokeOnUiThread(
                () => ((_host.HostRoot as Panel)?.Children.OfType<FrameworkElement>() ?? Enumerable.Empty<FrameworkElement>()).ToList(),
                new List<FrameworkElement>());

        public bool Detach(FrameworkElement element) =>
            element != null && _host.InvokeOnUiThread(() => DetachElement(element), false);

        public bool Attach(FrameworkElement element, Panel parent) =>
            element != null && parent != null && _host.InvokeOnUiThread(() => AttachElement(element, parent), false);

        public void ClearHostUi() => _host.RunOnUiThread(_host.ClearHostUi);

        public bool RegisterPage(string tag, Func<FrameworkElement> factory) =>
            _host.InvokeOnUiThread(() => _host.RegisterPage(_plugin, tag, factory), false);

        public bool UnregisterPage(string tag) =>
            _host.InvokeOnUiThread(() => _host.UnregisterPage(_plugin, tag), false);

        public IEnumerable<string> Pages => _host.PageTags;

        public bool ReplaceMenu(Func<FrameworkElement>? factory) =>
            _host.InvokeOnUiThread(() => _host.ReplaceMenu(_plugin, factory), false);

        public bool RestoreMenu() =>
            _host.InvokeOnUiThread(() => _host.RestoreMenu(_plugin), false);

        public bool IsMenuReplaced =>
            _host.HasCustomMenu && ReferenceEquals(_host._menuOwner, _plugin);

        public bool IsMenuVisible => _host.IsMenuVisible;

        public bool SetMenuVisible(bool visible) =>
            _host.InvokeOnUiThread(() => _host.SetMenuVisible(visible), false);

        public bool RegisterMenuStyle(string id, string displayName, Func<FrameworkElement> factory) =>
            _host.InvokeOnUiThread(() => _host.RegisterMenuStyle(_plugin, id, displayName, factory), false);

        public bool UnregisterMenuStyle(string id) =>
            _host.InvokeOnUiThread(() => _host.UnregisterMenuStyle(_plugin, id), false);

        public bool Patch(string elementName, Action<FrameworkElement> action, string? id = null) =>
            _host.InvokeOnUiThread(() => _host.Patch(_plugin, elementName, action, id), false);

        public bool Unpatch(string id) =>
            _host.InvokeOnUiThread(() => _host.Unpatch(_plugin, id), false);

        public void ReplayPatches() =>
            _host.InvokeOnUiThread(() =>
            {
                _host.ReplayPatchesFor(_plugin, true);
                return true;
            }, false);

        public event Action<bool>? MenuToggled;

        /// <summary>宿主在菜单开 / 关时调这里，把事件转给插件</summary>
        public void RaiseMenuToggled(bool open)
        {
            try { MenuToggled?.Invoke(open); }
            catch (Exception ex) { _host.WriteLog($"插件菜单事件出错：{_plugin.Manifest.Id} - {ex.Message}"); }
        }

        public void OnUiThread(Action action) => _host.RunOnUiThread(action);

        public T Invoke<T>(Func<T> func, T fallback, int timeoutMs = 2000) =>
            _host.InvokeOnUiThread(func, fallback, timeoutMs);

        /// <summary>整棵可视化树的快照（必须在 UI 线程调用）</summary>
        private List<FrameworkElement> Snapshot()
        {
            var list = new List<FrameworkElement>();
            var stack = new Stack<DependencyObject>();
            stack.Push(Root);

            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is FrameworkElement element) list.Add(element);

                var count = VisualTreeHelper.GetChildrenCount(current);
                for (var i = count - 1; i >= 0; i--)
                    stack.Push(VisualTreeHelper.GetChild(current, i));
            }

            return list;
        }
    }

    private sealed class PluginHooks : IJigsawHooks
    {
        private readonly JigsawHost _host;
        private readonly LoadedPlugin _plugin;

        public PluginHooks(JigsawHost host, LoadedPlugin plugin)
        {
            _host = host;
            _plugin = plugin;
        }

        public void InterceptNavigation(Func<string, bool>? handler)
        {
            _plugin.NavHandler = handler;
            _host._navigationHandler = handler;
        }

        public void InterceptLaunch(Func<Task<bool>>? handler)
        {
            _plugin.LaunchHandler = handler;
            _host._launchHandler = handler;
        }
    }

    private sealed class PluginTheme : IJigsawTheme
    {
        private readonly JigsawHost _host;
        private readonly Dictionary<string, object?> _original = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Color> _originalColors = new(StringComparer.Ordinal);

        public PluginTheme(JigsawHost host, LoadedPlugin plugin) => _host = host;

        public bool IsDark =>
            _host.InvokeOnUiThread(() => _host.HostRoot.ActualTheme == ElementTheme.Dark, false);

        public object? Get(string resourceKey) =>
            _host.InvokeOnUiThread<object?>(() => Lookup(resourceKey), null);

        public void SetResource(string resourceKey, object value)
        {
            if (string.IsNullOrWhiteSpace(resourceKey)) return;
            _host.RunOnUiThread(() =>
            {
                if (!_original.ContainsKey(resourceKey)) _original[resourceKey] = Lookup(resourceKey);
                _host.HostRoot.Resources[resourceKey] = value;
            });
        }

        public void SetColor(string resourceKey, Color color) => _host.RunOnUiThread(() =>
        {
            if (Lookup(resourceKey) is SolidColorBrush brush)
            {
                if (!_originalColors.ContainsKey(resourceKey)) _originalColors[resourceKey] = brush.Color;
                brush.Color = color;
                return;
            }

            if (!_original.ContainsKey(resourceKey)) _original[resourceKey] = Lookup(resourceKey);
            _host.HostRoot.Resources[resourceKey] = new SolidColorBrush(color);
        });

        public void SetBrush(string resourceKey, Brush brush) => SetResource(resourceKey, brush);

        public void Reset(string resourceKey) => _host.RunOnUiThread(() =>
        {
            if (_originalColors.TryGetValue(resourceKey, out var color))
            {
                if (Lookup(resourceKey) is SolidColorBrush brush) brush.Color = color;
                _originalColors.Remove(resourceKey);
            }

            if (!_original.TryGetValue(resourceKey, out var original)) return;
            _original.Remove(resourceKey);

            if (original == null) _host.HostRoot.Resources.Remove(resourceKey);
            else _host.HostRoot.Resources[resourceKey] = original;
        });

        public void ResetAll() => _host.RunOnUiThread(() =>
        {
            foreach (var key in _originalColors.Keys.ToList()) ApplyReset(key);
            foreach (var key in _original.Keys.ToList()) ApplyReset(key);
            _original.Clear();
            _originalColors.Clear();
        });

        /// <summary>资源查找（必须在 UI 线程调用）</summary>
        private object? Lookup(string resourceKey)
        {
            try
            {
                if (_host.HostRoot.Resources.TryGetValue(resourceKey, out var local)) return local;
                if (Application.Current.Resources.TryGetValue(resourceKey, out var global)) return global;
            }
            catch
            {
                // 忽略资源查找失败
            }

            return null;
        }

        /// <summary>恢复单个资源（必须在 UI 线程调用）</summary>
        private void ApplyReset(string resourceKey)
        {
            if (_originalColors.TryGetValue(resourceKey, out var color))
            {
                if (Lookup(resourceKey) is SolidColorBrush brush) brush.Color = color;
                _originalColors.Remove(resourceKey);
            }

            if (!_original.TryGetValue(resourceKey, out var original)) return;
            _original.Remove(resourceKey);

            if (original == null) _host.HostRoot.Resources.Remove(resourceKey);
            else _host.HostRoot.Resources[resourceKey] = original;
        }
    }

    private sealed class PluginEvents : IJigsawEvents
    {
        private readonly JigsawHost _host;
        private readonly LoadedPlugin _plugin;

        public PluginEvents(JigsawHost host, LoadedPlugin plugin)
        {
            _host = host;
            _plugin = plugin;
        }

        public event Action<string>? PageShown;
        public event Action? Tick;
        public event Action<string>? LogWritten;
        public event Action<string>? HostRefreshed;
        public event Action? LauncherClosing;

        public void Clear()
        {
            PageShown = null;
            Tick = null;
            LogWritten = null;
            HostRefreshed = null;
            LauncherClosing = null;
        }

        public void RaisePageShown(string tag) => Guard(() => PageShown?.Invoke(tag), nameof(PageShown));

        public void RaiseTick() => Guard(() => Tick?.Invoke(), nameof(Tick));

        public void RaiseLogWritten(string line) => Guard(() => LogWritten?.Invoke(line), nameof(LogWritten));

        public void RaiseHostRefreshed(string area) => Guard(() => HostRefreshed?.Invoke(area), nameof(HostRefreshed));

        public void RaiseClosing() => Guard(() => LauncherClosing?.Invoke(), nameof(LauncherClosing));

        private void Guard(Action action, string name)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _host.LogFromPlugin(_plugin.Manifest.Id, $"事件 {name} 处理出错：{ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
