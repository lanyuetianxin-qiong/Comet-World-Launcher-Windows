using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CometLauncher.Models;
using CometLauncher.Services.Filter;

namespace CometLauncher.Services;

/// <summary>Minecraft 启动核心：解析库、分配 natives、拼参数、拉起进程</summary>
public class MinecraftLauncher
{
    private readonly AppSettings _settings;
    private readonly FileDownloader _downloader = new();
    private readonly IProgress<string> _log;
    private readonly IProgress<double> _progress;
    private readonly CancellationToken _ct;
    private readonly string _gameDir;
    private readonly string _nativesParent;
    private const string OsName = "windows";

    public MinecraftLauncher(AppSettings settings, IProgress<string> log, IProgress<double> progress, CancellationToken ct,
        string? gameDirectory = null, string? nativesDirectory = null)
    {
        _settings = settings;
        _log = log;
        // 包一层，只放行递增的进度值
        _progress = new MonotonicProgress(progress);
        _ct = ct;
        _gameDir = gameDirectory ?? _settings.GameDirectory;
        _nativesParent = nativesDirectory ?? _settings.NativesDir;
    }

    /// <summary>闪退诊断结果（标题, 正文）：写进日志的同时交给界面弹提示框。可能在后台线程触发，订阅方自己封送 UI 线程</summary>
    public event Action<string, string>? CrashTip;

    /// <summary>实例级最大内存（MB）：0 = 用全局设置</summary>
    public int MemoryOverrideMB { get; set; }

    /// <summary>实例要求全屏启动（默认 false，遵循版本 JSON / options.txt）</summary>
    public bool Fullscreen { get; set; }

    /// <summary>快速游玩目标：存档文件夹名或服务器地址，空 = 不启用</summary>
    public string QuickPlayTarget { get; set; } = "";

    /// <summary>自定义游戏运行路径（空 = 用实例 / 全局游戏目录）</summary>
    public string? GameDirOverride { get; set; }

    /// <summary>额外 JVM 参数（空格分隔）</summary>
    public string JvmArgs { get; set; } = "";

    /// <summary>环境变量（每行 KEY=VALUE）</summary>
    public string EnvironmentVariables { get; set; } = "";

    /// <summary>游戏进程优先级：low / below / normal / above / high</summary>
    public string ProcessPriority { get; set; } = "normal";

    /// <summary>options.txt 没有 lang 时是否按系统语言自动写入</summary>
    public bool AutoSwitchLanguage { get; set; } = true;

    /// <summary>启动前是否校验已存在的游戏文件（SHA1）</summary>
    public bool CheckIntegrity { get; set; } = true;

    /// <summary>用 java.exe（带控制台）替代 javaw.exe 启动</summary>
    public bool UseJavaConsole { get; set; }

    /// <summary>实际游戏目录：自定义运行路径优先</summary>
    private string EffectiveGameDir => string.IsNullOrWhiteSpace(GameDirOverride) ? _gameDir : GameDirOverride!;

    /// <summary>确定版本所需的 Java 主版本</summary>
    public static int GetRequiredJava(VersionJson vj) => vj.JavaVersion?.MajorVersion is > 0 and var m ? m : 8;

    /// <summary>完整安装版本：一次性下载主 jar、依赖库、natives 与资源文件（供“下载”页调用）</summary>
    public async Task InstallAsync(string versionId)
    {
        await PrepareAsync(versionId);
        _progress.Report(100);
        _log.Report($"版本 {versionId} 完整安装完成，可直接启动。");
    }

    /// <summary>下载（已存在则跳过）：主 jar、依赖库、natives、资源文件。启动与安装共用。</summary>
    private async Task<Prepared> PrepareAsync(string versionId)
    {
        var vj = LoadVersionChain(versionId);

        // 关闭完整性检查：完全不碰文件，只按版本 JSON 算路径直接启动
        if (!CheckIntegrity)
        {
            _log.Report($"快速启动：跳过文件完整性检查（{versionId}）");
            var fastNativeDir = _nativesParent + "-" + versionId;
            var fastClasspath = BuildClasspathOnly(vj, versionId);
            var fastAssetIndexId = vj.AssetIndex?.Id ?? (vj.Assets ?? "legacy");
            _progress.Report(100);
            return new Prepared(vj, fastNativeDir, fastClasspath, _settings.AssetsDir, fastAssetIndexId);
        }

        _log.Report($"解析版本 {versionId}（主类 {vj.MainClass}）");

        // 下载源在这里确定一次，后续下载复用
        var source = await DownloadMirror.ResolveSourceAsync(_settings.DownloadSource);
        if (_settings.DownloadSource == DownloadMirror.Auto)
            _log.Report($"下载源：自动测速 → {source}");

        _progress.Report(5);

        var versionDir = Path.Combine(_settings.VersionsDir, versionId);
        Directory.CreateDirectory(versionDir);
        var nativeDir = _nativesParent + "-" + versionId;

        // 每次启动重建 native 目录
        try
        {
            // 递归删除旧 native 文件放到后台执行
            if (Directory.Exists(nativeDir)) await Task.Run(() => Directory.Delete(nativeDir, true));
        }
        catch
        {
            // 目录被占用时沿用旧文件
        }

        // 26.3 起原生库分到 java / lwjgl / jna / netty 子目录，需要预先创建
        Directory.CreateDirectory(nativeDir);
        foreach (var sub in new[] { "java", "lwjgl", "jna", "netty" })
            Directory.CreateDirectory(Path.Combine(nativeDir, sub));

        // 1. 客户端主 jar（5% → 20%）
        var clientJar = Path.Combine(versionDir, versionId + ".jar");
        var clientProgress = new MappedProgress(_progress, 5, 20);

        // 加载器版本的 jar 已打过补丁
        var loaderLike = versionId.Contains("forge", StringComparison.OrdinalIgnoreCase)
                         || versionId.Contains("fabric", StringComparison.OrdinalIgnoreCase)
                         || versionId.Contains("quilt", StringComparison.OrdinalIgnoreCase);
        var existingJar = new FileInfo(clientJar);
        if (loaderLike && existingJar.Exists && existingJar.Length > 1024 * 1024)
        {
            _log.Report($"版本 jar 已存在（{existingJar.Length / 1024 / 1024.0:F1} MB），保留加载器打过补丁的那份");
            clientProgress.Report(100);
        }
        else if (vj.Downloads?.Client != null)
        {
            var url = DownloadMirror.MirrorUrl(vj.Downloads.Client.Url, source);
            _log.Report("下载游戏主文件…");
            // 备用地址：BMCLAPI /version/<id>/client，再退回 json 里的官方地址
            await _downloader.DownloadFileAsync(url, clientJar, vj.Downloads.Client.Sha1, clientProgress, _log, _ct,
                fallbackUrls: new[] { DownloadMirror.VersionClientUrl(versionId), vj.Downloads.Client.Url },
                verifyExisting: CheckIntegrity);
        }
        else
            clientProgress.Report(100);

        // 2. 依赖库 + natives（20% → 60%）
        var libs = await ResolveLibrariesAsync(vj, nativeDir, new MappedProgress(_progress, 20, 60), source);
        // 原版主 jar 放在 classpath 最后
        var classpath = new List<string>(libs) { clientJar };

        // 3. 资源文件（60% → 95%）
        var assetIndexId = vj.AssetIndex?.Id ?? (vj.Assets ?? "legacy");
        var assetsRoot = _settings.AssetsDir;
        var assetProgress = new MappedProgress(_progress, 60, 95);
        if (vj.AssetIndex != null)
            await DownloadAssetsAsync(vj.AssetIndex, assetsRoot, assetProgress, source);
        else
            assetProgress.Report(100);

        return new Prepared(vj, nativeDir, classpath, assetsRoot, assetIndexId);
    }

    /// <param name="authServerApi">外置登录的 Yggdrasil API 根；空 = 不挂 authlib-injector</param>
    /// <param name="authlibJar">authlib-injector.jar 的路径</param>
    /// <param name="prefetched">base64 的 API 元数据，省得游戏启动时再联网</param>
    public async Task LaunchAsync(string versionId, string username, string uuid, string accessToken, JavaInfo java,
        string userType = "legacy", string authServerApi = "", string authlibJar = "", string prefetched = "")
    {
        // 进游戏前先保证语言：只在 options.txt 没有 lang 时按系统语言补一条，玩家自己改过就不再动
        if (AutoSwitchLanguage) ApplyDefaultLanguage();

        // 已完整安装的版本会全部命中“跳过下载”，几乎瞬间完成准备
        var p = await PrepareAsync(versionId);

        // 构建参数并拉起进程
        var args = BuildArguments(p.Vj, versionId, username, uuid, accessToken,
            p.NativeDir, p.AssetsRoot, p.AssetIndexId, p.Classpath, java, userType,
            authServerApi, authlibJar, prefetched);

        // 「不使用 javaw.exe」：改用同目录的 java.exe，会带出控制台窗口
        var javaExe = java.Path;
        if (UseJavaConsole)
        {
            var candidate = Path.Combine(Path.GetDirectoryName(java.Path) ?? "", "java.exe");
            if (File.Exists(candidate)) javaExe = candidate;
        }

        var psi = new ProcessStartInfo
        {
            FileName = javaExe,
            WorkingDirectory = EffectiveGameDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };

        // 自定义 JVM 参数放最前面，确保位于主类之前
        if (!string.IsNullOrWhiteSpace(JvmArgs))
        {
            foreach (var arg in JvmArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                psi.ArgumentList.Add(arg);
        }

        foreach (var a in args) psi.ArgumentList.Add(a);

        // 自定义环境变量：每行 KEY=VALUE
        foreach (var pair in ParseEnvironmentVariables(EnvironmentVariables))
            psi.Environment[pair.Key] = pair.Value;

        _log.Report("======= 启动命令 =======");
        _log.Report(java.Path);
        _log.Report(string.Join(" ", args));

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        // 游戏输出交给 LogHub 批量刷新
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) WriteGameLog(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) WriteGameLog(e.Data); };

        // 画质增强：启动前把 ReShade / OptiScaler 注入到 javaw.exe 所在目录（失败只记日志，不阻断启动）
        if (_settings.Filter.Enabled)
        {
            var plan = await FilterService.Instance.BeginSessionAsync(_settings, java.Path, _gameDir, _log, _ct);
            if (plan.Error.Length > 0) _log.Report("[超分] 未注入：" + plan.Error);

            // Vulkan 模式：layer 通过环境变量只挂到这次 javaw 上（不写系统环境 / 注册表）
            foreach (var pair in plan.Environment) psi.Environment[pair.Key] = pair.Value;
            if (plan.IsVulkan) _log.Report("[超分] Vulkan 模式：已挂载 VK_LAYER_feed_vk。");
        }

        _log.Report("======= 正在启动游戏… =======");
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        ApplyPriority(proc);
        _progress.Report(100);

        // 日志标注关联进程
        _ = Task.Run(async () =>
        {
            try
            {
                await proc.WaitForExitAsync(_ct);
            }
            catch (OperationCanceledException)
            {
                // 用户点了「停止游戏」：取消只是不再等，进程可能还在收尾，
                // 必须等它真的退出再还原，否则文件还被占用，删不掉会留残留。
                try { proc.WaitForExit(); } catch { }
            }
            finally
            {
                // 不管正常退出 / 崩溃 / 被强杀 / 用户点停止，都要把注入还原
                if (_settings.Filter.Enabled)
                {
                    await FilterService.Instance.EndSessionAsync(_log);
                    FilterService.Instance.NoteGameExit(_settings, proc.ExitCode);
                }
            }

            if (proc.ExitCode != 0 && !_ct.IsCancellationRequested)
            {
                _log.Report($"游戏进程已退出，退出码 {proc.ExitCode}");

                // 诊断结果同时交给界面弹提示框，不能只躺在 F3 日志里
                var tip = DiagnoseCrash(proc.ExitCode);
                if (tip is { } t) CrashTip?.Invoke(t.Title, t.Body);
            }
            else
            {
                _log.Report("游戏进程正常结束。");
            }
        });
    }

    /// <summary>按配置设置游戏进程优先级</summary>
    private void ApplyPriority(Process proc)
    {
        try
        {
            proc.PriorityClass = ProcessPriority switch
            {
                "low" => ProcessPriorityClass.Idle,
                "below" => ProcessPriorityClass.BelowNormal,
                "above" => ProcessPriorityClass.AboveNormal,
                "high" => ProcessPriorityClass.High,
                _ => ProcessPriorityClass.Normal
            };
        }
        catch (Exception ex)
        {
            _log.Report("设置进程优先级失败：" + ex.Message);
        }
    }

    /// <summary>把「每行 KEY=VALUE」解析成环境变量</summary>
    private static IEnumerable<KeyValuePair<string, string>> ParseEnvironmentVariables(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (key.Length > 0) yield return new KeyValuePair<string, string>(key, value);
        }
    }

    /// <summary>首次进游戏（options.txt 里没有 lang）时按系统语言写入，之后尊重玩家在游戏里选的语言</summary>
    private void ApplyDefaultLanguage()
    {
        try
        {
            var locale = GameLanguage.SystemLocale;
            if (locale == null) return;     // 系统语言游戏里没有，交给游戏自己决定

            var path = Path.Combine(EffectiveGameDir, "options.txt");
            if (File.Exists(path))
            {
                var lines = File.ReadAllLines(path);
                if (lines.Any(l => l.TrimStart().StartsWith("lang:", StringComparison.OrdinalIgnoreCase)))
                    return;                 // 玩家自己选过语言，不覆盖

                Array.Resize(ref lines, lines.Length + 1);
                lines[^1] = "lang:" + locale;
                File.WriteAllLines(path, lines, new UTF8Encoding(false));
            }
            else
            {
                Directory.CreateDirectory(EffectiveGameDir);
                File.WriteAllText(path, "lang:" + locale + "\n", new UTF8Encoding(false));
            }

            _log.Report($"游戏语言未设置，已按系统语言写入 lang:{locale}");
        }
        catch (Exception ex)
        {
            _log.Report("写入默认游戏语言失败：" + ex.Message);
        }
    }

    /// <summary>闪退后读取最新 crash report，翻译成可读提示并写日志；返回内容交给界面弹框</summary>
    private (string Title, string Body)? DiagnoseCrash(int exitCode)
    {
        try
        {
            // 只看最近几分钟内的报告
            var dir = Path.Combine(_gameDir, "crash-reports");
            var latest = Directory.Exists(dir)
                ? new DirectoryInfo(dir).GetFiles("crash-*.txt")
                    .Where(f => DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromMinutes(5))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault()
                : null;

            if (latest == null)
            {
                // ① 先看有没有 JVM 原生崩溃日志：注入 / 显卡驱动 / dll 冲突都会留下 hs_err，
                //    这种情况跟内存毫无关系，不能一律甩给「内存太大」。
                var hs = FindRecentHsErr();
                if (hs is { } h)
                {
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：JVM 原生崩溃，模块 {h.Module}（日志：{h.Path}）");

                    var body = "游戏在 JVM 原生层崩溃了（不是 Java 代码抛异常）。\n\n"
                               + "崩溃模块：\n  " + h.Module + "\n\n";

                    if (h.LooksInjection)
                    {
                        body += "这个模块属于画面注入 / 显卡驱动（ReShade、画质增强、nvngx、OpenGL 驱动等），\n"
                                + "大概率是画质增强注入导致启动失败。\n\n"
                                + "处理：设置 → 百宝箱 → 关掉「启用画质增强」，再启动游戏。\n\n";
                    }

                    body += "完整日志：\n" + h.Path + "\n\n按 F3 可看完整运行日志。";
                    return ("游戏启动时原生崩溃", body);
                }

                // ①.5 Fabric / NeoForge 的模组不兼容：Loader 阶段直接退出、不生成 crash-report，
                //      但 logs/latest.log 里会写「Some of your mods are incompatible」，优先于内存 / 注入判断
                var incompat = ReadModIncompatFromLog();
                if (incompat.Length > 0)
                {
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：启动日志显示模组不兼容（Incompatible mods）。");
                    return ("模组不兼容，游戏没能启动",
                        "游戏在加载模组阶段就退出了，日志里明确写着「Some of your mods are incompatible」。\n\n"
                        + "相关日志：\n" + incompat + "\n\n"
                        + "处理：这些模组要求的游戏版本 / 加载器版本和当前实例不一致。\n"
                        + "到「实例管理 → 模组管理」把不兼容的模组换成对应版本，或先禁用它们再启动。\n"
                        + "按 F3 可看完整运行日志。");
                }

                // ② 没有 hs_err：再判断内存是不是真的设太高（超过物理内存 75% 才这么提示）
                var mem = _settings.EffectiveMemoryMB();
                var totalMb = SafeTotalMemoryGb() * 1024;
                var memHigh = totalMb > 0 && mem > totalMb * 0.75;

                if (memHigh)
                {
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：没有崩溃报告；最大内存 {mem} MB 超过物理内存 "
                                 + $"{SafeTotalMemoryGb():F0} GB 的 75%，优先怀疑内存分配。");
                    return ("游戏没能启动起来",
                        "游戏进程刚启动就退出了，没有生成崩溃报告，JVM 还没真正跑起来。\n\n"
                        + $"· 最大内存：{mem} MB（本机物理内存 {SafeTotalMemoryGb():F0} GB）\n"
                        + $"· 退出码：{exitCode}\n\n"
                        + "最大内存超过了物理内存的 75%，先把它调小（或改成自动分配）再试。\n"
                        + "如果调小后仍是这样，按 F3 看完整运行日志。");
                }

                // ③ 内存不高，但这次开了超分：把「注入」列为首要怀疑对象
                if (_settings.Filter.Enabled)
                {
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：没有崩溃报告，内存 {mem} MB 正常；本次启用了画质增强注入，"
                                 + "优先怀疑注入导致启动失败。");
                    return ("游戏没能启动起来（可能是画质增强注入导致）",
                        "游戏进程刚启动就退出，没有生成崩溃报告，JVM 还没真正跑起来。\n\n"
                        + $"· 退出码：{exitCode}\n"
                        + $"· 最大内存：{mem} MB（物理内存 {SafeTotalMemoryGb():F0} GB，未超限）\n"
                        + "· 本次启用了画质增强注入\n\n"
                        + "建议先关掉「设置 → 百宝箱 → 启用画质增强」再启动一次：\n"
                        + "如果能进，说明是画质增强注入的问题；\n"
                        + "如果还进不去，再按 F3 看完整日志。");
                }

                // ④ 无任何线索：只列通用原因，不再一口咬定内存
                LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：没有崩溃报告，内存与超分都不是明显原因，按通用启动失败处理。");
                return ("游戏没能启动起来",
                    "游戏进程刚启动就退出了，没有生成崩溃报告，JVM 还没真正跑起来。\n\n"
                    + $"· 退出码：{exitCode}\n"
                    + $"· 最大内存：{_settings.EffectiveMemoryMB()} MB（物理内存 {SafeTotalMemoryGb():F0} GB）\n\n"
                    + "常见原因：Java 版本与游戏不匹配、自定义 JVM 参数写错、或游戏文件缺失。\n"
                    + "按 F3 看完整运行日志，里面会有启动命令和具体报错。");
            }

            var head = "";
            using (var fs = latest.OpenRead())
            using (var reader = new StreamReader(fs))
            {
                var buffer = new char[64 * 1024];
                var read = reader.ReadBlock(buffer, 0, buffer.Length);
                head = new string(buffer, 0, Math.Max(0, read));
            }

            // OptiFine 放进 Forge 的 mods 会因缺少 IForgeVertexFormat 崩档
            if (head.Contains("IForgeVertexFormat", StringComparison.OrdinalIgnoreCase)
                || (head.Contains("OptiFine", StringComparison.OrdinalIgnoreCase)
                    && head.Contains("NoClassDefFoundError", StringComparison.OrdinalIgnoreCase)))
            {
                var modsDir = Path.Combine(_gameDir, "mods");
                var ofJars = new List<string>();
                try
                {
                    if (Directory.Exists(modsDir))
                        ofJars = Directory.GetFiles(modsDir, "*.jar")
                            // 预览版文件名是 preview_OptiFine_*，匹配需兼容
                            .Where(f => Path.GetFileName(f).Contains("optifine", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                }
                catch
                {
                    // 目录读不到时用通用提示
                }

                LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：OptiFine 和当前 Forge 版本不兼容 —— OptiFine 引用了 "
                             + "net/minecraftforge/client/extensions/IForgeVertexFormat，这个接口在当前 Forge 里不存在。");

                // 自动改名为 .jar.disabled，不删除文件
                var disabled = new List<string>();
                foreach (var jar in ofJars)
                {
                    try
                    {
                        File.Move(jar, jar + ".disabled", true);
                        disabled.Add(Path.GetFileName(jar));
                    }
                    catch (Exception ex)
                    {
                        LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 自动禁用失败（{Path.GetFileName(jar)}）：{ex.Message}，请手动移出 mods 目录。");
                    }
                }

                if (disabled.Count > 0)
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 处理：已自动禁用 {string.Join("、", disabled)}（改名为 .jar.disabled）。"
                                 + "再点一次启动就能进游戏；想恢复去实例页的模组列表点「启用」。");
                else if (ofJars.Count == 0)
                    LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 处理：{modsDir} 里没找到 OptiFine 的 jar，检查一下 mods 目录（可能被改过名）。");

                LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 要高清 + 光影：Fabric 上换 Iris + Sodium；Forge 侧得等 OptiFine 出适配当前版本的构建。");

                // 自动禁用的细节只写日志，弹窗里不再展示「已自动禁用：…」这一行
                var action = disabled.Count > 0
                    ? ""
                    : ofJars.Count == 0
                        ? $"{modsDir} 里没找到 OptiFine 的 jar，可能被改过名，检查一下 mods 目录。"
                        : "自动禁用失败，请手动把 OptiFine 从 mods 目录移出去。";

                var detail = "OptiFine 引用了 net/minecraftforge/client/extensions/IForgeVertexFormat，"
                    + "这个接口在当前 Forge 版本里已经不存在。";
                if (action.Length > 0) detail += "\n\n" + action;

                return ("OptiFine 和 Forge 不兼容，游戏崩溃", detail);
            }

            if (head.Contains("Unsupported class file major version", StringComparison.OrdinalIgnoreCase)
                || head.Contains("has been compiled by a more recent version", StringComparison.OrdinalIgnoreCase))
            {
                LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：Java 版本太旧，跑不动这个模组 / 游戏版本，"
                             + "去「设置」页换一个更新的 Java。");
                return ("Java 版本太旧，游戏跑不起来",
                    "游戏或模组是用更新的 Java 编译的，当前 Java 跑不动。\n\n" +
                    "去「设置」页换一个更新的 Java。");
            }

            if (head.Contains("java.lang.OutOfMemoryError", StringComparison.OrdinalIgnoreCase))
            {
                LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：内存不够（OutOfMemoryError）。"
                             + "去「设置」页把最大内存调大，或减少同时加载的模组。");
                return ("内存不够，游戏崩溃",
                    "游戏运行时内存耗尽（OutOfMemoryError）。\n\n" +
                    "去「设置」页把最大内存调大，或减少同时加载的模组。");
            }

            // 有崩溃报告但没命中已知特征：给出报告位置，别让用户以为被无视了
            LogHub.Write($"[{DateTime.Now:HH:mm:ss}] 诊断：没匹配到已知的常见原因，崩溃报告在 {latest.FullName}");
            return ("游戏崩溃了",
                $"游戏进程异常退出（退出码 {exitCode}），崩溃报告：\n{latest.FullName}\n\n" +
                "没有匹配到已知的常见原因。按 F3 打开运行日志看详细堆栈，" +
                "或把崩溃报告里的报错内容发出来。");
        }
        catch
        {
            // 读取失败时忽略
            return null;
        }
    }

    /// <summary>
    /// Fabric / NeoForge 在加载阶段发现模组不兼容时会直接退出、不生成 crash-report，
    /// 但 logs/latest.log 里会写「Some of your mods are incompatible」。读最近日志尾部找这个特征。
    /// </summary>
    private string ReadModIncompatFromLog()
    {
        try
        {
            var path = Path.Combine(_gameDir, "logs", "latest.log");
            if (!File.Exists(path)) return "";

            var info = new FileInfo(path);
            if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromMinutes(10)) return "";

            var lines = File.ReadAllLines(path);
            var tail = lines.Length > 400 ? lines[^400..] : lines;
            var text = string.Join("\n", tail);

            var markers = new[]
            {
                "Incompatible mods found",
                "Some of your mods are incompatible",
                "mods are incompatible with the game"
            };
            if (!markers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase))) return "";

            var picked = tail.Where(l =>
                    l.Contains("incompatible", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("requires", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("需要", StringComparison.OrdinalIgnoreCase)
                    || l.Contains("but the installed", StringComparison.OrdinalIgnoreCase))
                .Take(12)
                .ToList();

            return picked.Count > 0 ? string.Join("\n", picked) : "（日志里没有可摘录的细节）";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>物理内存总量（GB），读不到就返回 0</summary>
    /// <summary>
    /// 找最近 10 分钟内的 hs_err 原生崩溃日志（游戏目录 / Java 目录都可能生成），
    /// 并解析出崩溃模块，供 DiagnoseCrash 判断是不是注入/驱动导致。
    /// </summary>
    private (string Path, string Module, bool LooksInjection)? FindRecentHsErr()
    {
        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(_gameDir)) dirs.Add(_gameDir);

        try
        {
            var javaDir = Path.GetDirectoryName(_settings.JavaPath ?? "");
            if (!string.IsNullOrWhiteSpace(javaDir) && Directory.Exists(javaDir)) dirs.Add(javaDir);
        }
        catch
        {
            // 取不到 Java 目录就只查游戏目录
        }

        foreach (var dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;

                var file = new DirectoryInfo(dir).GetFiles("hs_err_pid*.log")
                    .Where(f => DateTime.UtcNow - f.LastWriteTimeUtc < TimeSpan.FromMinutes(10))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .FirstOrDefault();
                if (file == null) continue;

                var lines = File.ReadLines(file.FullName).Take(60).ToList();
                var module = lines.FirstOrDefault(l => l.TrimStart().StartsWith("C  [", StringComparison.Ordinal) && l.Contains(".dll"))
                                 ?.Trim()
                             ?? lines.FirstOrDefault(l => l.Contains("Problematic frame", StringComparison.OrdinalIgnoreCase))?.Trim()
                             ?? "未知模块";

                var lower = module.ToLowerInvariant();
                var injection = lower.Contains("reshade") || lower.Contains("renodx") || lower.Contains("nvngx")
                                || lower.Contains("nvoglv") || lower.Contains("opengl32") || lower.Contains("vulkan-1")
                                || lower.Contains("vklayer") || lower.Contains("dlss");

                return (file.FullName, module, injection);
            }
            catch
            {
                // 单个目录读失败就继续找下一个
            }
        }

        return null;
    }

    private static double SafeTotalMemoryGb()
    {
        try { return HardwareMonitor.GetMemory().TotalGB; }
        catch { return 0; }
    }

    /// <summary>游戏进程的一行输出：直接进日志中枢（可在任意线程调用）</summary>
    private static void WriteGameLog(string text) =>
        LogHub.Write($"[{DateTime.Now:HH:mm:ss}] {text}");

    private VersionJson LoadVersionChain(string id)
    {
        var vj = ReadVersionJson(id) ?? throw new InvalidOperationException($"本地不存在版本 {id}，请先在“下载”页安装。");

        // seen 集合防止 inheritsFrom 成环
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
        while (vj.InheritsFrom is { } parent)
        {
            if (!seen.Add(parent)) break;
            var parentVj = ReadVersionJson(parent);
            if (parentVj == null) break;
            vj = MergeVersion(parentVj, vj);
            id = parent;
        }
        return vj;
    }

    private static VersionJson MergeVersion(VersionJson parent, VersionJson child)
    {
        return new VersionJson
        {
            Id = child.Id,
            InheritsFrom = parent.InheritsFrom,
            Type = child.Type,
            MainClass = string.IsNullOrEmpty(child.MainClass) ? parent.MainClass : child.MainClass,
            MinecraftArguments = child.MinecraftArguments ?? parent.MinecraftArguments,
            // 加载器与父版本参数合并（含 -cp 等）
            Arguments = MergeArguments(parent.Arguments, child.Arguments),
            AssetIndex = child.AssetIndex ?? parent.AssetIndex,
            Assets = child.Assets ?? parent.Assets,
            JavaVersion = child.JavaVersion ?? parent.JavaVersion,
            Downloads = child.Downloads ?? parent.Downloads,
            Libraries = parent.Libraries.Concat(child.Libraries).ToList()
        };
    }

    /// <summary>父版本（原版）与子版本（加载器）的参数合并。两边都要保留。</summary>
    private static ArgumentGroups? MergeArguments(ArgumentGroups? parent, ArgumentGroups? child)
    {
        if (parent == null) return child;
        if (child == null) return parent;

        return new ArgumentGroups
        {
            Game = parent.Game.Concat(child.Game).ToList(),
            Jvm = parent.Jvm.Concat(child.Jvm).ToList()
        };
    }

    private VersionJson? ReadVersionJson(string id)
    {
        var path = Path.Combine(_settings.VersionsDir, id, id + ".json");
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<VersionJson>(File.ReadAllText(path));
    }

    /// <summary>库下载地址：downloads.url → 自带 maven 仓库 → Mojang 官方</summary>
    private string LibraryUrl(LibraryEntry lib, string relPath, FileDownload? artifact, string source)
    {
        if (!string.IsNullOrWhiteSpace(artifact?.Url))
            return DownloadMirror.MirrorUrl(artifact.Url, source);

        var baseUrl = lib.Url;
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            // 加载器自带的 maven 仓库（Forge / NeoForge 的 json 常只写 url）同样要走镜像
            var full = baseUrl.EndsWith('/') ? baseUrl + relPath : baseUrl + "/" + relPath;
            return DownloadMirror.MirrorUrl(full, source);
        }

        return DownloadMirror.LibraryBase(source) + relPath;
    }

    /// <summary>库的相对路径：取 downloads.artifact.path，否则按 name 拼</summary>
    private static string? LibRelativePath(LibraryEntry lib)
    {
        var declared = lib.Downloads?.Artifact?.Path;
        if (!string.IsNullOrWhiteSpace(declared))
            return declared.Replace('\\', '/').TrimStart('/');

        return lib.Classifier is { Length: > 0 }
            ? lib.GetClassifierPathFromName()
            : lib.GetArtifactPath();
    }

    /// <summary>只按版本 JSON 算 classpath，不检查文件 / 不下载 / 不解压（快速启动用）</summary>
    private List<string> BuildClasspathOnly(VersionJson vj, string versionId)
    {
        var jars = new List<string>();

        foreach (var lib in vj.Libraries)
        {
            if (!AllowLibrary(lib)) continue;

            var classifier = lib.Classifier;
            if (classifier != null && classifier.StartsWith("natives-", StringComparison.Ordinal)) continue;
            if (GetLegacyNativeClassifier(lib) != null && lib.Natives != null) continue;

            var rel = LibRelativePath(lib);
            if (rel == null) continue;
            jars.Add(Path.Combine(_settings.LibrariesDir, rel));
        }

        jars.Add(Path.Combine(_settings.VersionsDir, versionId, versionId + ".jar"));
        return jars;
    }

    private async Task<List<string>> ResolveLibrariesAsync(VersionJson vj, string nativeDir, IProgress<double> stage, string source)
    {
        var jars = new List<string>();
        var tasks = new List<LibTask>();

        // 原生库目录以 java.library.path 的实际写法为准
        var jvmArgs = FlattenJvmStrings(vj).ToList();
        var libPathDir = ResolveLibraryPathDir(jvmArgs, nativeDir);
        var splitNatives = jvmArgs.Any(s => s.Contains("${natives_directory}/", StringComparison.Ordinal));

        foreach (var lib in vj.Libraries)
        {
            if (!AllowLibrary(lib)) continue;

            var classifier = lib.Classifier;
            // 1.20.5+ 新版：native 库以 name 第4段 classifier 标识，如 natives-windows
            if (classifier != null && classifier.StartsWith("natives-", StringComparison.Ordinal))
            {
                if (!MatchNativeClassifier(classifier)) continue; // 平台/架构不符
                var relPath = lib.GetClassifierPathFromName()!;
                var artifact = lib.Downloads?.Artifact;
                var url = LibraryUrl(lib, relPath, artifact, source);
                var dest = Path.Combine(_settings.LibrariesDir, relPath);
                // 平铺进 java.library.path 目录，26.3+ 额外放一份到分组子目录
                var dirs = splitNatives
                    ? new[] { libPathDir, Path.Combine(nativeDir, GetNativeSubdir(lib.Group)) }
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    : new[] { libPathDir };
                tasks.Add(new LibTask(url, dest, artifact?.Sha1, dirs));
                continue;
            }

            // 旧版格式：natives 字段 + downloads.classifiers
            var oldClassifier = GetLegacyNativeClassifier(lib);
            if (oldClassifier != null && lib.Natives != null)
            {
                var relPath = lib.GetClassifierPath(oldClassifier, false)!;
                var fd = lib.Downloads?.Classifiers?.TryGetValue(oldClassifier, out var f) == true ? f : null;
                var url = LibraryUrl(lib, relPath, fd, source);
                var dest = Path.Combine(_settings.LibrariesDir, relPath);
                tasks.Add(new LibTask(url, dest, fd?.Sha1, new[] { libPathDir }));
                continue;
            }

            // 普通依赖 jar（含 Forge 的 :universal / :client 这类第4段 classifier 条目）
            var jarRelPath = LibRelativePath(lib);
            if (jarRelPath == null) continue;
            var jarArtifact = lib.Downloads?.Artifact;
            var jarDest = Path.Combine(_settings.LibrariesDir, jarRelPath);

            // url 为空的库是安装器本地产物，直接用本地文件
            var localOnly = string.IsNullOrWhiteSpace(jarArtifact?.Url) && string.IsNullOrWhiteSpace(lib.Url);
            var jarUrl = localOnly ? "" : LibraryUrl(lib, jarRelPath, jarArtifact, source);
            tasks.Add(new LibTask(jarUrl, jarDest, jarArtifact?.Sha1, null));
        }

        int total = tasks.Count;
        if (total == 0)
        {
            stage.Report(100);
            return jars;
        }

        // 6 路并发下载依赖库
        var results = new string?[total];

        // 每个文件各自 0~100，整体进度取所有文件进度的平均值。
        // 直接按「第 i 个文件占 1/total」上报会让并发回调互相覆盖，进度条来回跳。
        var percents = new double[total];
        var progressGate = new object();
        var lastPct = -1;

        IProgress<double> Slot(int index) => new CallbackProgress(p =>
        {
            int pct;
            lock (progressGate)
            {
                if (p > percents[index]) percents[index] = p;

                var sum = 0.0;
                foreach (var v in percents) sum += v;
                pct = (int)(sum / total);
                if (pct <= lastPct) return;
                lastPct = pct;
            }
            stage.Report(pct);
        });

        await Parallel.ForEachAsync(Enumerable.Range(0, total),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = _ct },
            async (i, token) =>
            {
                var t = tasks[i];
                var fileProgress = Slot(i);
                if (t.Url.Length == 0)
                {
                    // 安装器本地生成、网络上不存在的库文件
                    if (!File.Exists(t.Dest))
                        throw new InvalidOperationException(
                            $"缺少加载器本地生成的库文件：{t.Dest}（请用官方安装器重新安装该加载器）");
                    fileProgress.Report(100);
                }
                else
                {
                    // 库文件有 sha1，且候选源本来就少，省掉探测那一跳
                    await _downloader.DownloadFileAsync(t.Url, t.Dest, t.Sha1, fileProgress, _log, token,
                        probeSources: false, verifyExisting: CheckIntegrity);
                }

                if (t.ExtractDirs != null)
                {
                    foreach (var dir in t.ExtractDirs)
                        ExtractNative(t.Dest, dir);
                }
                else
                    results[i] = t.Dest;
            });

        // classpath 顺序必须和 tasks 一致（父版本库 → 子版本库），不能按完成顺序排
        jars.AddRange(results.Where(r => r != null)!);

        return jars;
    }

    /// <summary>把 arguments.jvm 展开成纯字符串（含带 rules 的对象里的 value）</summary>
    private static IEnumerable<string> FlattenJvmStrings(VersionJson vj)
    {
        if (vj.Arguments?.Jvm == null) yield break;
        foreach (var el in vj.Arguments.Jvm)
        {
            if (el.ValueKind == JsonValueKind.String)
                yield return el.GetString() ?? "";
            else if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("value", out var v))
            {
                if (v.ValueKind == JsonValueKind.String)
                    yield return v.GetString() ?? "";
                else if (v.ValueKind == JsonValueKind.Array)
                    foreach (var s in v.EnumerateArray())
                        if (s.ValueKind == JsonValueKind.String) yield return s.GetString() ?? "";
            }
        }
    }

    /// <summary>从 -Djava.library.path 解出原生库目录</summary>
    private static string ResolveLibraryPathDir(IEnumerable<string> jvmArgs, string nativeDir)
    {
        const string prefix = "-Djava.library.path=";
        foreach (var raw in jvmArgs)
        {
            if (!raw.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var value = raw.Substring(prefix.Length)
                           .Replace("${natives_directory}", nativeDir, StringComparison.Ordinal)
                           .Trim('"');
            var first = value.Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)) return first.Trim();
        }
        return nativeDir;
    }

    /// <summary>原生库按组归类到 java / lwjgl / jna / netty 子目录</summary>
    private static string GetNativeSubdir(string group)
    {
        if (group.StartsWith("org.lwjgl", StringComparison.OrdinalIgnoreCase)) return "lwjgl";
        if (group.StartsWith("io.netty", StringComparison.OrdinalIgnoreCase)) return "netty";
        if (group.StartsWith("net.java.dev.jna", StringComparison.OrdinalIgnoreCase)) return "jna";
        return "java";
    }

    /// <summary>判断 natives jar 里的条目是不是原生库本体（.dll / .so / .dylib）</summary>
    private static bool IsNativeLibrary(string fileName) =>
        fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
        fileName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
        fileName.Contains(".so.", StringComparison.OrdinalIgnoreCase); // libfoo.so.1 这种带版本号的

    /// <summary>判断 natives classifier 是否匹配当前平台与架构</summary>
    private static bool MatchNativeClassifier(string classifier)
    {
        if (!classifier.Contains("windows", StringComparison.OrdinalIgnoreCase)) return false;

        var isArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        if (classifier.Contains("arm64", StringComparison.OrdinalIgnoreCase)) return isArm;

        // 32 位原生库在 64 位 JVM 上用不到，跳过
        if (classifier.Contains("-x86", StringComparison.OrdinalIgnoreCase))
            return false;

        // natives-windows-x86_64 / 不带架构的 natives-windows
        return !isArm;
    }

    private static bool AllowLibrary(LibraryEntry lib)
    {
        if (lib.Rules == null || lib.Rules.Count == 0) return true;
        bool allowed = false;
        foreach (var rule in lib.Rules)
        {
            bool osMatch = rule.Os == null || rule.Os.Name.Equals(OsName, StringComparison.OrdinalIgnoreCase);
            if (rule.Action == "allow" && osMatch) allowed = true;
            else if (rule.Action == "disallow" && osMatch) allowed = false;
        }
        return allowed;
    }

    private static string? GetLegacyNativeClassifier(LibraryEntry lib)
    {
        if (lib.Natives == null) return null;
        foreach (var key in new[] { "windows", "windows-x86_64", "windows-arm64" })
        {
            if (lib.Natives.TryGetValue(key, out var classifier))
                return classifier.Replace("${arch}", RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "64")
                                 .Replace("${os}", OsName);
        }
        return null;
    }

    /// <summary>统计该版本 json 里本机应存在但缺失的库</summary>
    public static int CountMissingLibraries(AppSettings settings, VersionJson vj)
    {
        var missing = 0;

        foreach (var lib in vj.Libraries)
        {
            if (!AllowLibrary(lib)) continue;

            string? relPath;
            var classifier = lib.Classifier;

            if (classifier != null && classifier.StartsWith("natives-", StringComparison.Ordinal))
            {
                if (!MatchNativeClassifier(classifier)) continue;
                relPath = lib.GetClassifierPathFromName();
            }
            else if (lib.Natives != null)
            {
                var oldClassifier = GetLegacyNativeClassifier(lib);
                if (oldClassifier == null) continue;
                relPath = lib.GetClassifierPath(oldClassifier, false);
            }
            else
            {
                relPath = lib.GetArtifactPath();
            }

            if (string.IsNullOrWhiteSpace(relPath)) continue;
            if (!File.Exists(Path.Combine(settings.LibrariesDir, relPath))) missing++;
        }

        return missing;
    }

    private void ExtractNative(string jarPath, string destDir)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                // natives jar 内部带层级路径，解压时需要平铺
                if (!IsNativeLibrary(entry.Name)) continue;
                var dest = Path.Combine(destDir, entry.Name);
                if (File.Exists(dest)) continue;
                Directory.CreateDirectory(destDir);
                entry.ExtractToFile(dest, true);
            }
        }
        catch { _log.Report("natives 解压失败：" + Path.GetFileName(jarPath)); }
    }

    private async Task DownloadAssetsAsync(AssetIndexInfo assetIndex, string assetsRoot, IProgress<double> stage,
        string source)
    {
        var indexDir = Path.Combine(assetsRoot, "indexes");
        var indexPath = Path.Combine(indexDir, assetIndex.Id + ".json");
        Directory.CreateDirectory(indexDir);

        var url = DownloadMirror.MirrorUrl(assetIndex.Url, source);
        await _downloader.DownloadFileAsync(url, indexPath, assetIndex.Sha1, new MappedProgress(stage, 0, 5), _log, _ct,
            verifyExisting: CheckIntegrity);

        var index = JsonSerializer.Deserialize<AssetIndex>(File.ReadAllText(indexPath));
        if (index?.Objects == null)
        {
            stage.Report(100);
            return;
        }

        var entries = index.Objects.ToList();
        var total = entries.Count;
        var objectsDir = Path.Combine(assetsRoot, "objects");
        var baseUrl = DownloadMirror.AssetsBase(source);
        var objectsProgress = new MappedProgress(stage, 5, 100);

        _log.Report($"下载 {total} 个资源文件（并发 16）…");
        int done = 0;
        int lastReported = -1;
        await Parallel.ForEachAsync(entries,
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = _ct },
            async (kv, ct) =>
            {
                var obj = kv.Value;
                var first2 = obj.Hash.Substring(0, 2);
                var rel = $"{first2}/{obj.Hash}";
                var dest = Path.Combine(objectsDir, first2, obj.Hash);
                // 资源文件按顺序下载，失败再换源
                await _downloader.DownloadFileAsync(baseUrl + rel, dest, obj.Hash, null, _log, ct,
                    probeSources: false, verifyExisting: CheckIntegrity);

                // 只在整数百分比增加时上报
                var pct = (int)(Interlocked.Increment(ref done) * 100.0 / total);
                var prev = Volatile.Read(ref lastReported);
                while (pct > prev && Interlocked.CompareExchange(ref lastReported, pct, prev) != prev)
                    prev = Volatile.Read(ref lastReported);
                if (pct > prev) objectsProgress.Report(pct);
            });
        objectsProgress.Report(100);
        _log.Report("资源下载完成。");
    }

    private List<string> BuildArguments(VersionJson vj, string versionId, string username, string uuid,
        string accessToken, string nativeDir, string assetsRoot, string assetIndexId,
        List<string> classpath, JavaInfo java, string userType,
        string authServerApi = "", string authlibJar = "", string prefetched = "")
    {
        var placeholders = new Dictionary<string, string>
        {
            ["auth_player_name"] = username,
            ["auth_uuid"] = uuid,
            ["auth_access_token"] = accessToken,
            ["auth_session"] = accessToken,
            ["auth_xuid"] = "0",
            ["clientid"] = "0",
            ["version_name"] = versionId,
            ["version_type"] = vj.Type ?? "release",
            ["game_directory"] = _gameDir,
            ["assets_root"] = assetsRoot,
            ["assets_index_name"] = assetIndexId,
            ["natives_directory"] = nativeDir,
            ["classpath"] = string.Join(";", classpath),
            ["launcher_name"] = "彗星启动器",
            ["launcher_version"] = AppInfo.Version,
            ["user_type"] = string.IsNullOrEmpty(userType) ? "legacy" : userType,
            ["user_properties"] = "{}",
            ["library_directory"] = _settings.LibrariesDir,
        };

        // 内存取值：实例设置优先，没设才用 AppSettings.EffectiveMemoryMB
        var memSource = MemoryOverrideMB > 0 ? MemoryOverrideMB : _settings.EffectiveMemoryMB();
        var mem = Math.Clamp(memSource, 512, 65536);

        // 再按物理内存 75% 封顶
        try
        {
            var (_, totalGb, _) = HardwareMonitor.GetMemory();
            if (totalGb > 0)
            {
                var cap = (int)Math.Max(512, Math.Min(65536, totalGb * 1024 * 0.75));
                if (mem > cap)
                {
                    _log.Report($"最大内存 {mem} MB 超过物理内存 {totalGb:F0} GB 的安全上限，本次按 {cap} MB 启动。");
                    mem = cap;
                }
            }
        }
        catch
        {
            // 读取失败时按用户设置
        }

        var jvmArgs = new List<string> { $"-Xmx{mem}m" };

        // 外置登录：authlib-injector 要在主类之前挂上，游戏才会去皮肤站做鉴权、拉皮肤
        if (!string.IsNullOrEmpty(authServerApi) && !string.IsNullOrEmpty(authlibJar) && File.Exists(authlibJar))
        {
            jvmArgs.Add($"-javaagent:{authlibJar}={authServerApi}");
            if (!string.IsNullOrEmpty(prefetched))
                jvmArgs.Add("-Dauthlibinjector.yggdrasil.prefetched=" + prefetched);
        }

        // 用户自定义 JVM 参数（支持双引号分组，如 -Dfoo="a b"）
        if (!string.IsNullOrWhiteSpace(_settings.JvmArgs))
            jvmArgs.AddRange(SplitLegacyArguments(_settings.JvmArgs));

        // 新版 arguments.jvm（1.13+）
        if (vj.Arguments?.Jvm is { Count: > 0 })
        {
            jvmArgs.AddRange(FlattenArguments(vj.Arguments.Jvm, placeholders));
        }
        else
        {
            // 旧版：手动拼 JVM 参数
            jvmArgs.Add($"-Djava.library.path={nativeDir}");
            jvmArgs.Add("-cp");
            jvmArgs.Add(placeholders["classpath"]);
        }

        var gameArgs = new List<string>();
        if (vj.Arguments?.Game is { Count: > 0 })
            gameArgs.AddRange(FlattenArguments(vj.Arguments.Game, placeholders));
        else if (!string.IsNullOrEmpty(vj.MinecraftArguments))
        {
            // 旧版参数：空格分隔、双引号分组
            gameArgs.AddRange(SplitLegacyArguments(vj.MinecraftArguments)
                .Select(a => Substitute(a, placeholders)));
        }

        // 这里原来无条件补 --fullscreen，导致 MC 每次都被强制全屏。
        // 全屏切换会让 ReShade 的 wgl hook 在 glfwCreateWindow 阶段崩（hs_err 崩栈：
        // glfwCreateWindow → gdi32full → opengl32.dll），而且用户本来就想窗口运行。
        // 现在不再强加：只有实例设置里明确选了全屏才加，否则交给 options.txt。
        if (Fullscreen) gameArgs.Add("--fullscreen");

        // 快速游玩（1.20+）：直接进入指定单人存档或服务器
        if (!string.IsNullOrWhiteSpace(QuickPlayTarget))
        {
            if (QuickPlayTarget.Contains(':'))
            {
                gameArgs.Add("--quickPlayMultiplayer");
                gameArgs.Add(QuickPlayTarget.Trim());
            }
            else
            {
                gameArgs.Add("--quickPlaySingleplayer");
                gameArgs.Add(QuickPlayTarget.Trim());
            }
        }

        var result = new List<string>();
        result.AddRange(jvmArgs);
        result.Add(vj.MainClass);
        result.AddRange(gameArgs);
        return result;
    }

    /// <summary>把 arguments 数组（字符串或带 rules 的 {value:[...]} 元素）展开为最终参数列表</summary>
    private static List<string> FlattenArguments(List<JsonElement> elements, Dictionary<string, string> placeholders)
    {
        var output = new List<string>();
        foreach (var el in elements)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                output.Add(Substitute(el.GetString() ?? "", placeholders));
                continue;
            }
            if (el.ValueKind == JsonValueKind.Object)
            {
                // 规则不匹配则跳过（rules 里 os/features/arch 任一不满足）
                if (!ArgumentRulesMatch(el)) continue;

                if (el.TryGetProperty("value", out var value))
                {
                    if (value.ValueKind == JsonValueKind.String)
                        output.Add(Substitute(value.GetString() ?? "", placeholders));
                    else if (value.ValueKind == JsonValueKind.Array)
                        foreach (var v in value.EnumerateArray())
                            output.Add(Substitute(v.GetString() ?? "", placeholders));
                }
            }
        }
        return output;
    }

    /// <summary>评估参数对象的 rules，判断是否应在当前环境启用</summary>
    private static bool ArgumentRulesMatch(JsonElement el)
    {
        if (!el.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            return true; // 无 rules 默认启用

        bool included = false;
        foreach (var rule in rules.EnumerateArray())
        {
            if (rule.ValueKind != JsonValueKind.Object) continue;
            if (!RuleOsMatches(rule) || !RuleFeaturesMatch(rule)) continue;

            var action = rule.TryGetProperty("action", out var a) ? a.GetString() : "allow";
            if (action == "allow") included = true;
            else if (action == "disallow") included = false;
        }
        return included;
    }

    private static bool RuleOsMatches(JsonElement rule)
    {
        if (!rule.TryGetProperty("os", out var os)) return true;
        var name = os.TryGetProperty("name", out var n) ? n.GetString() : "";
        return string.Equals(name, OsName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RuleFeaturesMatch(JsonElement rule)
    {
        // 启动器不启用任何 feature，带 features 的规则一律跳过
        return !rule.TryGetProperty("features", out _);
    }

    /// <summary>把旧版 minecraftArguments 拆成参数列表（空格分隔，双引号保留整体）</summary>
    private static List<string> SplitLegacyArguments(string arguments)
    {
        var tokens = new List<string>();
        var sb = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var ch in arguments)
        {
            if (ch == '"') { inQuotes = !inQuotes; }
            else if (ch == ' ' && !inQuotes)
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
            }
            else { sb.Append(ch); }
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    private static string Substitute(string template, Dictionary<string, string> map)
    {
        foreach (var (k, v) in map)
            template = template.Replace("${" + k + "}", v);
        return template;
    }

    /// <summary>只放行递增的进度值，回调乱序时不会把进度条往回拽</summary>
    private sealed class MonotonicProgress : IProgress<double>
    {
        private readonly IProgress<double> _inner;
        private double _max = -1;

        public MonotonicProgress(IProgress<double> inner) => _inner = inner;

        public void Report(double value)
        {
            double prev;
            do
            {
                prev = Volatile.Read(ref _max);
                if (value <= prev) return;
            }
            while (Interlocked.CompareExchange(ref _max, value, prev) != prev);

            _inner.Report(value);
        }
    }

    /// <summary>把回调包成 IProgress</summary>
    private sealed class CallbackProgress : IProgress<double>
    {
        private readonly Action<double> _callback;

        public CallbackProgress(Action<double> callback) => _callback = callback;

        public void Report(double value) => _callback(value);
    }

    /// <summary>把某个阶段的局部进度（0~100）映射到整体进度区间 [start, end]</summary>
    private sealed class MappedProgress : IProgress<double>
    {
        private readonly IProgress<double> _inner;
        private readonly double _start;
        private readonly double _span;

        public MappedProgress(IProgress<double> inner, double start, double end)
        {
            _inner = inner;
            _start = start;
            _span = end - start;
        }

        public void Report(double value) => _inner.Report(_start + _span * Math.Clamp(value, 0, 100) / 100.0);
    }

    /// <summary>单个库文件下载任务（ExtractDir 非空表示需解压的 native 库）</summary>
    private sealed record LibTask(string Url, string Dest, string? Sha1, string[]? ExtractDirs);

    /// <summary>启动前任一阶段解析后的产物</summary>
    private sealed record Prepared(VersionJson Vj, string NativeDir, List<string> Classpath, string AssetsRoot, string AssetIndexId);
}