using System.Text;
using System.Text.Json;

namespace CometLauncher.Services.Filter;

/// <summary>一次注入会话（写进 session.json，启动器崩溃后下次启动靠它还原）</summary>
public sealed class FilterSession
{
    public string CreatedAt { get; set; } = "";
    public string JavaDirectory { get; set; } = "";
    public string GameDirectory { get; set; } = "";
    public string Backend { get; set; } = "";

    /// <summary>被替换 / 新增的文件记录</summary>
    public List<FilterFile> Files { get; set; } = new();
}

/// <summary>单个文件：Target 是注入位置，Backup 是原文件备份（空 = 原本不存在）</summary>
public sealed class FilterFile
{
    public string Target { get; set; } = "";
    public string Backup { get; set; } = "";
}

/// <summary>注入结果：Error 为空表示注入成功；Environment 是给 javaw 子进程用的环境变量</summary>
public sealed class FilterLaunchPlan
{
    public string Error { get; init; } = "";

    /// <summary>这次走的是 Vulkan 代理（vulkan-1.dll + VK_LAYER_feed_vk）</summary>
    public bool IsVulkan { get; init; }

    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static FilterLaunchPlan None { get; } = new();

    public static FilterLaunchPlan Fail(string message) => new() { Error = message };
}

/// <summary>
/// 超分调度核心：启动游戏前注入、退出后还原。
///
/// 注入原理（按需求约定）：ReShade 以 opengl32.dll 代理的形式挂进 javaw.exe，
/// 在 OpenGL 呈现前捕获帧；OptiScaler 用捕获帧 + 估算的深度 / 运动矢量做超分，
/// 再把结果画回去。全程是「后置画面处理」，不修改 Minecraft 自身的渲染管线，
/// 所以 1.18+ 各版本通用；代价是方块边缘可能闪烁、运动物体拖影，这是底层限制。
///
/// 安全边界：
/// 1. 只动白名单里的文件（Java 目录的 opengl32.dll / ReShade.ini / reshade-shaders，游戏目录的 OptiScaler.ini 等）；
/// 2. 动之前先备份，退出（或下次启动发现残留）时按记录还原；
/// 3. 不执行任何下载来的 exe，不碰其它游戏的目录。
/// </summary>
public sealed class FilterService
{
    private static readonly Lazy<FilterService> LazyInstance = new(() => new FilterService());

    public static FilterService Instance => LazyInstance.Value;

    /// <summary>免责声明版本号：改动文案时改这个数字，弹窗里的「已同意」记录就会失效</summary>
    public const string DisclaimerVersion = "2";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly FileDownloader _downloader = new();

    /// <summary>状态变化（UI 线程自己封送）</summary>
    public event Action<string>? StatusChanged;

    /// <summary>最近一次准备结果</summary>
    public IReadOnlyList<ComponentStatus> LastComponentStatus { get; private set; } = Array.Empty<ComponentStatus>();

    /// <summary>当前是否有注入会话（进程内）</summary>
    public bool IsInjected => File.Exists(SessionPath);

    private static string RootDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CometWorld", "upscaling");

    private static string SessionPath => Path.Combine(RootDir, "session.json");

    /// <summary>上次「启用神经渲染」后游戏没能启动的标记；下次注入前据此自动关闭该开关</summary>
    private static string NeuralFailureMarker => Path.Combine(RootDir, "neural-launch-failed.txt");

    private static string BackupRoot => Path.Combine(RootDir, "backup");

    /// <summary>可注入的白名单（相对 Java 目录 / 游戏目录）</summary>
    private static readonly string[] JavaWhitelist =
    {
        "opengl32.dll", "ReShade.ini", "ReShadePreset.ini",
        // Vulkan 走 Vulkan layer（ReShade64.dll + 层清单 json）
        "ReShade64.dll", "ReShade64.json"
    };

    private static readonly string[] GameWhitelist =
    {
        "OptiScaler.ini", "DLSS5Feeder.dll"
    };

    private static readonly string[] JavaWhitelistDirs =
    {
        "reshade-shaders", "reshade-addons"
    };

    /// <summary>
    /// 启动游戏前调用：检测显卡 + 渲染 API → 选后端 → 补依赖 → 备份并注入。
    /// Error 非空表示没有注入（调用方只记日志，不阻断启动）；
    /// Environment 里是 Vulkan 用的 layer 挂载变量，调用方要写进 javaw 的环境。
    /// </summary>
    public async Task<FilterLaunchPlan> BeginSessionAsync(
        AppSettings settings, string javaExePath, string gameDirectory,
        IProgress<string>? log, CancellationToken ct)
    {
        // 超分关着也要把上次可能残留的注入清掉：开关关了不代表文件已经还原
        if (!settings.Filter.Enabled)
        {
            await _gate.WaitAsync(ct);
            try { RestoreInternal(log); }
            finally { _gate.Release(); }

            return FilterLaunchPlan.None;
        }

        await _gate.WaitAsync(ct);
        try
        {
            // 上次异常退出（崩溃 / 强杀）留下的注入先还原，避免越积越多
            RestoreInternal(log);

            // 上次开了神经渲染导致游戏起不来：自动关掉，避免每次都被同一个坑绊住
            if (File.Exists(NeuralFailureMarker))
            {
                try { File.Delete(NeuralFailureMarker); } catch { }

                if (settings.Filter.EnableNeuralRendering)
                {
                    settings.Filter.EnableNeuralRendering = false;
                    settings.Save();
                    Report("上次启用神经渲染导致游戏未能启动，已自动关闭该开关（可在面板里重新打开）。");
                }
            }

            var gpu = GpuDetector.Detect();
            var requested = GpuDetector.Parse(settings.Filter.Backend);
            var backend = GpuDetector.Apply(gpu, requested);
            var useVulkan = WantsVulkan(settings.Filter, gameDirectory);
            var apiName = useVulkan ? "Vulkan" : "OpenGL";

            Report($"准备注入（{apiName}）：{gpu.Summary} → {GpuDetector.Describe(backend)}");

            // 依赖：缺失时按配置决定下载还是只提示
            LastComponentStatus = await FilterComponents.EnsureAllAsync(settings.Filter, log, ct);
            var missingRequired = LastComponentStatus
                .Where(s => s.Component.Required && !s.IsReady)
                .ToList();

            if (missingRequired.Count > 0)
            {
                var text = "缺少必要组件：" + string.Join("、", missingRequired.Select(s => s.Component.Name));
                Report(text);
                return FilterLaunchPlan.Fail(text);
            }

            var javaDir = Path.GetDirectoryName(javaExePath) ?? "";
            if (javaDir.Length == 0) return FilterLaunchPlan.Fail("找不到 Java 所在目录，跳过注入。");

            // OpenGL 走 opengl32.dll 代理；Vulkan 走 Vulkan layer（ReShade64.dll + ReShade64.json）
            // ReShade Setup 对 Vulkan 是「全局安装」到 C:\ProgramData\ReShade，本机已经装了就直接复用。
            var globalVulkanLayer = useVulkan && File.Exists(@"C:\ProgramData\ReShade\ReShade64.json");
            var proxyName = useVulkan ? "ReShade64.dll" : "opengl32.dll";
            var existingProxy = Path.Combine(javaDir, proxyName);

            // 代理 dll、ReShade.ini、shader、Feeder addon 全都要写进 Java 目录，
            // 写不进去就等于功能不完整（会出现「开了但没效果」），所以这里直接拒绝并说清原因。
            var javaWritable = CanWriteDirectory(javaDir);
            if (!javaWritable)
            {
                var text = $"Java 目录不可写（{javaDir}）：ReShade 代理、shader 与 Feeder addon 都需要写进这个目录。"
                           + "请以管理员身份运行启动器，或改用便携版 JDK。";
                Report(text);
                return FilterLaunchPlan.Fail(text);
            }

            var session = new FilterSession
            {
                CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                JavaDirectory = javaDir,
                GameDirectory = gameDirectory,
                Backend = GpuDetector.ToKey(backend)
            };

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backupDir = Path.Combine(BackupRoot, stamp);
            Directory.CreateDirectory(backupDir);

            // 1) ReShade 注入层
            var reshadeDir = FilterComponents.ComponentDir(FilterComponents.ReShadeId);

            if (globalVulkanLayer)
            {
                // ReShade 的 Vulkan 层已经全局注册（Setup 装 Vulkan 就是这个形态），任何 Vulkan 程序都会加载它
                Report("检测到全局 Vulkan 层（C:\\ProgramData\\ReShade），直接复用。");
            }
            else
            {
                // ReShade64.dll 与 opengl32.dll 是同一份二进制（官方 Setup 就是把同一个 dll 按用途改名），
                // 安装包里只留 opengl32.dll，Vulkan 这条路复制时改回 ReShade64.dll 这个名字
                var proxyDll = useVulkan
                    ? FirstExisting(reshadeDir, "ReShade64.dll", "opengl32.dll")
                    : FirstExisting(reshadeDir, "opengl32.dll", "ReShade64.dll", "ReShade32.dll");

                if (proxyDll != null)
                {
                    InjectFile(proxyDll, existingProxy, backupDir, session);

                    // Vulkan layer 必须配套 json 清单，否则 loader 不认识这个层
                    if (useVulkan)
                    {
                        var layerJson = Path.Combine(reshadeDir, "ReShade64.json");
                        if (File.Exists(layerJson))
                            InjectFile(layerJson, Path.Combine(javaDir, "ReShade64.json"), backupDir, session);
                    }
                }
                else if (File.Exists(existingProxy))
                {
                    // 用户自己用官方 Setup 给这个 Java 装过 ReShade：直接复用，不复制、还原时也不删
                    Report($"检测到 Java 目录里已有 {proxyName}，直接复用。");
                }
                else
                {
                    return FilterLaunchPlan.Fail(useVulkan
                        ? "缺少 ReShade 的 Vulkan 层：把 ReShade64.dll（opengl32.dll 是同一份文件，改个名即可）"
                          + " + ReShade64.json 放进 " + reshadeDir
                        : "缺少 ReShade：把带 Addon 支持的 opengl32.dll 放进 " + reshadeDir
                          + "，或运行 upscaling\\_installers 里的 ReShade Setup 给这个 Java 装一次。");
                }
            }

            // 2) ReShade 配置：shader 搜索路径指向我们复制过去的目录
            var reshadeIni = Path.Combine(javaDir, "ReShade.ini");
            InjectText(BuildReShadeIni(settings.Filter), reshadeIni, backupDir, session);

            // 2.1) 预设：ReShade 只有 technique 被显式启用才渲染，否则「开了跟没开一样」
            InjectText(BuildReShadePreset(), Path.Combine(javaDir, "ReShadePreset.ini"), backupDir, session);

            // 3) shader / addon 目录（有就整目录复制，记录还原用）
            CopyDirectoryRecorded(Path.Combine(reshadeDir, "reshade-shaders"),
                Path.Combine(javaDir, "reshade-shaders"), backupDir, session);
            CopyDirectoryRecorded(Path.Combine(reshadeDir, "reshade-addons"),
                Path.Combine(javaDir, "reshade-addons"), backupDir, session);

            // 4) Feeder 自带的 shader（DLSS5_Feed.fx）也并进 ReShade 的 shader 目录，否则 ReShade 看不到
            CopyDirectoryRecorded(
                Path.Combine(FilterComponents.ComponentDir(FilterComponents.FeederId), "reshade-shaders"),
                Path.Combine(javaDir, "reshade-shaders"), backupDir, session);

            // 4.1) Feeder 的 addon 本体放进 reshade-addons，ReShade 才会加载它（ini 里 AddonPath 指这里）
            var feederAddon = Path.Combine(
                FilterComponents.ComponentDir(FilterComponents.FeederId), "dlss5-feed.addon64");
            if (File.Exists(feederAddon))
            {
                InjectFile(feederAddon,
                    Path.Combine(javaDir, "reshade-addons", "dlss5-feed.addon64"), backupDir, session);
            }

            // 4.2) 神经渲染链路（用户自备，版权原因不随包分发）：
            //      消费端 addon 放 Java 目录 + reshade-addons，NGX 运行时 dll 放 Java 目录
            // 来源依次是：缓存 → 内置 upscaling\<id>\ → 本机外部（如 DLSS 5 Swapper 的 payload）
            // 神经渲染默认不加载：非 Blackwell 显卡加载它会让 NGX 报 unsupported hw 并带崩游戏进程
            var neuralEnabled = settings.Filter.EnableNeuralRendering;
            var neuralComponent = FilterComponents.Find(FilterComponents.NeuralId);
            var neuralDir = !neuralEnabled || neuralComponent == null
                ? null
                : FilterComponents.ResolveSourceDir(neuralComponent, settings.Filter);

            if (!neuralEnabled)
                Report("神经渲染未启用（开关关闭）：只加载 ReShade 滤镜与 Feeder，不碰 NGX。");

            if (neuralDir != null && Directory.Exists(neuralDir))
            {
                Report("神经渲染消费端：" + neuralDir);
                foreach (var file in Directory.GetFiles(neuralDir))
                {
                    var name = Path.GetFileName(file);

                    if (name.EndsWith(".addon64", StringComparison.OrdinalIgnoreCase))
                    {
                        InjectFile(file, Path.Combine(javaDir, name), backupDir, session);
                        InjectFile(file, Path.Combine(javaDir, "reshade-addons", name), backupDir, session);
                    }
                    else if (name.Contains("nvngx", StringComparison.OrdinalIgnoreCase)
                             && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        // deep-fried-chicken-nvngx.dll 这类 nvngx 代理也要放在 exe 同目录
                        InjectFile(file, Path.Combine(javaDir, name), backupDir, session);
                    }
                }
            }

            var ngxComponent = FilterComponents.Find(FilterComponents.NgxId);
            var ngxDir = !neuralEnabled || ngxComponent == null
                ? null
                : FilterComponents.ResolveSourceDir(ngxComponent, settings.Filter);

            if (ngxDir != null)
            {
                Report("NGX 运行时：" + ngxDir);
                // nvngx.dll 是 NGX core，nvngx_dlssnr/dlss/dlssd/dlssg 是各特性，全部要放 exe 同目录
                foreach (var ngx in Directory.GetFiles(ngxDir, "nvngx*.dll"))
                    InjectFile(ngx, Path.Combine(javaDir, Path.GetFileName(ngx)), backupDir, session);
            }

            // 5) Vulkan：Feeder 的隐式层 + 环境变量（只对这次 javaw 进程生效，不写注册表）
            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (useVulkan)
            {
                var layers = Environment.GetEnvironmentVariable("VK_INSTANCE_LAYERS");

                // ReShade 层：全局没装、用的是复制到 Java 目录的副本时才需要显式挂
                if (!globalVulkanLayer && File.Exists(Path.Combine(javaDir, "ReShade64.json")))
                    layers = AppendLayer(layers, "VK_LAYER_reshade");

                var layerDir = Path.Combine(
                    FilterComponents.ComponentDir(FilterComponents.FeederId), "layer-x64");
                var feedDll = Path.Combine(layerDir, "VkLayer_feed_vk.dll");
                var feedJson = Path.Combine(layerDir, "VkLayer_feed_vk.json");

                if (File.Exists(feedDll) && File.Exists(feedJson))
                {
                    InjectFile(feedDll, Path.Combine(javaDir, "VkLayer_feed_vk.dll"), backupDir, session);
                    InjectFile(feedJson, Path.Combine(javaDir, "VkLayer_feed_vk.json"), backupDir, session);
                    layers = AppendLayer(layers, "VK_LAYER_feed_vk");
                }
                else
                {
                    Report("Feeder 里没有 Vulkan layer（layer-x64），Vulkan 模式可能抓不到帧。");
                }

                if (!string.IsNullOrEmpty(layers))
                {
                    // loader 按 VK_LAYER_PATH 找 json，VK_INSTANCE_LAYERS 指定启用哪几层。
                    // 新版 loader 更认 VK_ADD_LAYER_PATH（追加语义），两个都设，
                    // 否则首次 vkCreateDevice 会报「Layer was not found but was requested」。
                    env["VK_LAYER_PATH"] = javaDir;
                    env["VK_ADD_LAYER_PATH"] = javaDir;
                    env["VK_INSTANCE_LAYERS"] = layers;
                }
            }

            // 6) OptiScaler / Feeder：配置与喂给器放游戏目录
            Directory.CreateDirectory(gameDirectory);
            InjectText(BuildOptiScalerIni(gpu, backend, settings.Filter),
                Path.Combine(gameDirectory, "OptiScaler.ini"), backupDir, session);

            // DLSS 的 nvngx.dll 是 NVIDIA 闭源库，不能随启动器分发：
            // 装了 NVIDIA 驱动的机器上系统目录本来就有一份，这里只做本地取用，不联网。
            if (gpu.IsNvidia && backend is FilterBackend.Dlss or FilterBackend.Dlss5)
            {
                var nvngx = Path.Combine(Environment.SystemDirectory, "nvngx.dll");
                if (File.Exists(nvngx))
                {
                    InjectFile(nvngx, Path.Combine(gameDirectory, "nvngx.dll"), backupDir, session);
                }
                else
                {
                    Report("本机系统目录没有 nvngx.dll（未装 NVIDIA 驱动？），DLSS 可能回落到 FSR。");
                }
            }

            var feederDll = FirstExisting(FilterComponents.ComponentDir(FilterComponents.FeederId),
                "DLSS5Feeder.dll");
            if (feederDll != null)
                InjectFile(feederDll, Path.Combine(gameDirectory, "DLSS5Feeder.dll"), backupDir, session);

            Directory.CreateDirectory(RootDir);
            File.WriteAllText(SessionPath,
                JsonSerializer.Serialize(session, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            Report($"已注入 {GpuDetector.Describe(backend)}（{apiName}），游戏退出后会自动还原。");
            return new FilterLaunchPlan { IsVulkan = useVulkan, Environment = env };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Report("注入失败：" + ex.Message);
            return FilterLaunchPlan.Fail("注入失败：" + ex.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>游戏退出后调用：删除注入文件并还原备份</summary>
    public async Task EndSessionAsync(IProgress<string>? log)
    {
        await _gate.WaitAsync();
        try
        {
            RestoreInternal(log);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 游戏退出时调用：本次启用了神经渲染且异常退出，就留个标记，
    /// 下次注入前自动关闭「启用神经渲染」，避免反复被同一个坑绊住。
    /// </summary>
    public void NoteGameExit(AppSettings settings, int exitCode)
    {
        if (!settings.Filter.Enabled || !settings.Filter.EnableNeuralRendering) return;
        if (exitCode == 0) return;

        try
        {
            Directory.CreateDirectory(RootDir);
            File.WriteAllText(NeuralFailureMarker, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }
        catch
        {
            // 记不下来不影响这次启动
        }
    }

    /// <summary>界面上的「立即还原」</summary>
    public async Task<bool> RestoreNowAsync(IProgress<string>? log)
    {
        await _gate.WaitAsync();
        try
        {
            return RestoreInternal(log);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>检查依赖（不注入），供设置页的「检查依赖」按钮用</summary>
    public async Task<IReadOnlyList<ComponentStatus>> CheckComponentsAsync(
        FilterSettings settings, IProgress<string>? log, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            LastComponentStatus = await FilterComponents.EnsureAllAsync(settings, log, ct);
            return LastComponentStatus;
        }
        finally
        {
            _gate.Release();
        }
    }

    // ================= 还原 =================

    /// <summary>按 session.json 还原；返回是否有东西被还原</summary>
    private bool RestoreInternal(IProgress<string>? log)
    {
        try
        {
            if (!File.Exists(SessionPath))
            {
                // 没有记录但备份目录还在：清掉过期备份
                CleanupBackups();
                return false;
            }

            var session = JsonSerializer.Deserialize<FilterSession>(File.ReadAllText(SessionPath));
            if (session == null) return false;

            var failed = 0;
            foreach (var file in session.Files.AsEnumerable().Reverse())
            {
                try
                {
                    if (File.Exists(file.Target)) File.Delete(file.Target);

                    if (file.Backup.Length > 0 && File.Exists(file.Backup))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file.Target)!);
                        File.Copy(file.Backup, file.Target, overwrite: true);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    log?.Report("[超分] 还原 " + Path.GetFileName(file.Target) + " 失败：" + ex.Message);
                }
            }

            // 有文件没还原（多半是游戏还在跑、dll 被占用）：保留 session，下次启动游戏前重试
            if (failed > 0)
            {
                log?.Report($"[超分] 仍有 {failed} 个文件未能还原，已保留记录，下次启动游戏前会重试。");
                return true;
            }

            File.Delete(SessionPath);
            CleanupBackups();
            log?.Report("[超分] 已还原原文件，注入文件已清理。");
            Report("已还原");
            return true;
        }
        catch (Exception ex)
        {
            log?.Report("[超分] 还原失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>备份目录只保留最近几份，避免长期占用空间</summary>
    private static void CleanupBackups()
    {
        try
        {
            if (!Directory.Exists(BackupRoot)) return;

            foreach (var dir in Directory.GetDirectories(BackupRoot)
                         .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase)
                         .Skip(3))
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch
        {
            // 清理失败不影响还原结果
        }
    }

    // ================= 文件注入 =================

    /// <summary>备份（如果原本存在）后复制过去，并记进会话</summary>
    private static void InjectFile(string source, string target, string backupDir, FilterSession session)
    {
        var backup = Backup(target, backupDir);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
        session.Files.Add(new FilterFile { Target = target, Backup = backup });
    }

    /// <summary>生成文本文件（ini）并按同样规则备份</summary>
    private static void InjectText(string content, string target, string backupDir, FilterSession session)
    {
        var backup = Backup(target, backupDir);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllText(target, content, new UTF8Encoding(false));
        session.Files.Add(new FilterFile { Target = target, Backup = backup });
    }

    /// <summary>整目录复制：只处理白名单目录，目录里原有同名文件先备份</summary>
    private static void CopyDirectoryRecorded(string sourceDir, string targetDir, string backupDir, FilterSession session)
    {
        if (!Directory.Exists(sourceDir)) return;

        foreach (var path in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, path);
            var target = Path.Combine(targetDir, relative);
            InjectFile(path, target, backupDir, session);
        }
    }

    /// <summary>备份单个文件，返回备份路径（原本不存在返回空串）</summary>
    private static string Backup(string target, string backupDir)
    {
        if (!File.Exists(target)) return "";

        Directory.CreateDirectory(backupDir);
        var backup = Path.Combine(backupDir, Path.GetFileName(target) + "." + Guid.NewGuid().ToString("N")[..6]);
        File.Copy(target, backup, overwrite: true);
        return backup;
    }

    /// <summary>目录可写探测（Program Files 下的 JDK 通常不可写）</summary>
    private static bool CanWriteDirectory(string dir)
    {
        try
        {
            var probe = Path.Combine(dir, ".comet-filter-test");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断这次启动走 OpenGL 还是 Vulkan：RenderApi 手动指定优先；
    /// auto 时检测实例 mods\ 里有没有 VulkanMod（文件名含 ulkan 的 jar）。
    /// 26.2 起 MC 原生支持 Vulkan，若原生走 Vulkan 且没有 VulkanMod，需把 RenderApi 手动设为 vulkan。
    /// </summary>
    private static bool WantsVulkan(FilterSettings settings, string gameDirectory) =>
        settings.RenderApi switch
        {
            "vulkan" => true,
            "opengl" => false,
            _ => HasVulkanMod(gameDirectory)
        };

    private static bool HasVulkanMod(string gameDirectory)
    {
        try
        {
            var modsDir = Path.Combine(gameDirectory, "mods");
            return Directory.Exists(modsDir)
                && Directory.GetFiles(modsDir, "*ulkan*.jar", SearchOption.TopDirectoryOnly).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把某个 Vulkan 层追加进 VK_INSTANCE_LAYERS（已有值保留，避免覆盖别人的层）</summary>
    private static string AppendLayer(string? existing, string layer)
    {
        if (string.IsNullOrWhiteSpace(existing)) return layer;

        var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Contains(layer, StringComparer.OrdinalIgnoreCase)
            ? existing
            : existing.TrimEnd(';') + ";" + layer;
    }

    private static string? FirstExisting(string dir, params string[] names)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var name in names)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path)) return path;
        }

        return null;
    }

    // ================= 配置模板 =================

    /// <summary>ReShade 的 ini：只开 Addon 与性能模式，shader 路径指向注入目录</summary>
    private static string BuildReShadeIni(FilterSettings settings) => $"""
        [GENERAL]
        EffectSearchPaths=.\reshade-shaders\Shaders,.\reshade-shaders\Shaders\SweetFX
        TextureSearchPaths=.\reshade-shaders\Textures
        PerformanceMode=0
        PresetPath=.\ReShadePreset.ini
        NoDebugInfo=1

        [ADDON]
        AddonPath=.\reshade-addons

        [OVERLAY]
        TutorialProgress=4
        """ + "\n";

    /// <summary>
    /// ReShade 预设：technique 必须显式写进 Techniques 才会被渲染，否则会出现「开了跟没开一样」。
    /// 超分喂给器（DLSS5_Feed）+ 调色（Lightroom）+ 泛光（Bloom）+ AO（MXAO）+ 锐化（DELC_Sharpen）。
    /// </summary>
    private static string BuildReShadePreset() =>
        // 默认只勾 DLSS5_Feed（超分喂给器，画面不可见、超分必需）；调色/泛光/AO/锐化全部默认关，由用户按 Home 自选
        "Techniques=DLSS5_Feed@DLSS5_Feed.fx\n"
        + "TechniqueSorting=DLSS5_Feed@DLSS5_Feed.fx,Lightroom@qUINT_lightroom.fx,Bloom@qUINT_bloom.fx,MXAO@qUINT_mxao.fx,DELC_Sharpen@qUINT_sharp.fx\n"
        // Feeder 自带运动矢量估计器（provider 5）；不设的话默认 0 = texMotionVectors，
        // 没装那个 shader 时运动矢量恒为 0，动态画面等于失效（日志会提示 still images only）
        + "\n[DLSS5_Feed.fx]\nDLSS5_MV_PROVIDER=5\n";

    /// <summary>
    /// OptiScaler 的 ini 模板：后端按键名映射，画质预设换算成渲染比例。
    /// 键名以 OptiScaler 0.7.x 为准，组件升级后如果键名变了，只需改这里。
    /// </summary>
    private static string BuildOptiScalerIni(GpuInfo gpu, FilterBackend backend, FilterSettings settings)
    {
        var upscaler = backend switch
        {
            FilterBackend.Dlss5 => "dlss",
            FilterBackend.Dlss => "dlss",
            FilterBackend.Fsr4 => "fsr4",
            FilterBackend.Fsr3 or FilterBackend.Fallback => "fsr31",
            FilterBackend.XeSS => "xess",
            _ => "fsr31"
        };

        var ratio = settings.PresetRatio.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        var sharpness = settings.Sharpening ? (settings.Sharpness / 100.0).ToString("F2",
            System.Globalization.CultureInfo.InvariantCulture) : "0";

        return $"""
            ; 由 Comet World Launcher 生成（{DateTime.Now:yyyy-MM-dd HH:mm}），游戏退出后会被还原 / 删除
            ; 显卡：{gpu.Name}
            ; 后端：{GpuDetector.Describe(backend)}

            [Upscalers]
            Dx11Upscaler={upscaler}
            Dx12Upscaler={upscaler}
            Dx12UpscalerIndex=0
            RenderScale={ratio}

            [FrameGeneration]
            Enabled={(settings.FrameGeneration ? "true" : "false")}

            [Sharpness]
            Enabled={(settings.Sharpening ? "true" : "false")}
            Sharpness={sharpness}

            [Log]
            LogLevel=1
            """ + "\n";
    }

    private void Report(string message)
    {
        try { StatusChanged?.Invoke(message); } catch { }
    }
}
