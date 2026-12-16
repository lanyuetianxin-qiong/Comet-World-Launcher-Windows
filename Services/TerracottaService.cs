using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>陶瓦联机房间成员</summary>
public sealed class TerracottaMember
{
    public string Name { get; set; } = "";

    /// <summary>HOST / LOCAL / GUEST</summary>
    public string Kind { get; set; } = "";
}

/// <summary>陶瓦联机状态快照（对应 GET /state）</summary>
public sealed class TerracottaStatus
{
    /// <summary>waiting / host-scanning / host-starting / host-ok / guest-connecting / guest-starting / guest-ok / exception</summary>
    public string State { get; set; } = "waiting";

    public long Index { get; set; }

    public string Room { get; set; } = "";

    public string Url { get; set; } = "";

    public string Difficulty { get; set; } = "";

    /// <summary>exception 状态的类型码：0 连不上房主 / 1 连接中断 / 2 加入方组件崩溃 / 3 房主组件崩溃 / 4 房主服务器失联 / 5 协议错误</summary>
    public int ExceptionType { get; set; } = -1;

    public List<TerracottaMember> Members { get; set; } = new();

    public bool IsHostOk => State == "host-ok";

    public bool IsGuestOk => State == "guest-ok";

    public bool IsBusy => State is "host-scanning" or "host-starting" or "guest-connecting" or "guest-starting";

    public bool IsIdle => State == "waiting";

    /// <summary>异常状态的中文说明</summary>
    public string ExceptionText => ExceptionType switch
    {
        0 => "连不上房主，房间可能已关闭或网络不稳定",
        1 => "与房主的连接中断了",
        2 => "本机联机组件（EasyTier）崩溃",
        3 => "房主的联机组件崩溃",
        4 => "房主退出了存档，房间已自动关闭",
        5 => "组件协议错误，请向陶瓦联机反馈",
        _ => "未知错误"
    };
}

/// <summary>陶瓦联机（Terracotta）集成：拉取组件、启动进程、通过本地 HTTP API 开房 / 加入 / 读状态</summary>
public sealed class TerracottaService : IDisposable
{
    private const string Version = "v0.4.2";
    private const string AssetName = "terracotta-0.4.2-windows-x86_64-pkg.tar.gz";

    /// <summary>组件下载源，按顺序尝试。Gitee 放前面：国内直连 GitHub 基本不通，先试了只会白等</summary>
    private static readonly string[] Mirrors =
    {
        "https://gitee.com/burningtnt/Terracotta/releases/download/" + Version + "/" + AssetName,
        "https://github.com/burningtnt/Terracotta/releases/download/" + Version + "/" + AssetName
    };

    /// <summary>单个源等响应头的上限：到点没反应就换下一个，别把一个不可达的源等成几分钟</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);

    /// <summary>调本地接口用：环回地址，短超时即可</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    /// <summary>下载组件用：8 MB 走公网，给足时间</summary>
    private static readonly HttpClient DownloadHttp = new() { Timeout = TimeSpan.FromMinutes(5) };

    private Process? _process;
    private int _port;
    private bool _disposed;

    /// <summary>组件安装目录：启动器目录下的 terracotta 子目录</summary>
    public static string InstallDir => Path.Combine(AppContext.BaseDirectory, "terracotta");

    /// <summary>组件可执行文件</summary>
    public static string ExePath => Path.Combine(InstallDir, "terracotta.exe");

    public static bool IsInstalled => File.Exists(ExePath);

    /// <summary>当前正在使用的本地 API 端口，0 表示还没连上</summary>
    public int Port => _port;

    public bool IsRunning => _port > 0;

    /// <summary>下载并解出组件；已存在则直接返回。log 写终端，progress 供界面进度条</summary>
    public async Task InstallAsync(IProgress<string>? log, IProgress<(long Received, long Total)>? progress, CancellationToken ct)
    {
        if (IsInstalled)
        {
            log?.Report("陶瓦联机组件已存在，跳过下载。");
            return;
        }

        Directory.CreateDirectory(InstallDir);

        var archive = Path.Combine(Path.GetTempPath(), $"comet-terracotta-{Guid.NewGuid():N}.tar.gz");
        var lastError = "";

        try
        {
            foreach (var url in Mirrors)
            {
                try
                {
                    var host = new Uri(url).Host;
                    log?.Report($"正在下载陶瓦联机组件：{host}");

                    // 连接阶段单独限时：不可达的源 12 秒就放弃，换下一个，别干等
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(ConnectTimeout);

                    using var resp = await DownloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, connectCts.Token);
                    if (!resp.IsSuccessStatusCode)
                    {
                        lastError = $"HTTP {(int)resp.StatusCode}";
                        log?.Report($"{host} 返回 HTTP {(int)resp.StatusCode}，换下一个源。");
                        continue;
                    }

                    // 响应头已到，解除连接超时，剩下按实际网速慢慢下
                    connectCts.CancelAfter(Timeout.InfiniteTimeSpan);

                    var total = resp.Content.Headers.ContentLength ?? 0;
                    progress?.Report((0, total));

                    await using (var src = await resp.Content.ReadAsStreamAsync(ct))
                    await using (var dst = File.Create(archive))
                    {
                        var buffer = new byte[81920];
                        long received = 0;
                        int read;

                        while ((read = await src.ReadAsync(buffer, ct)) > 0)
                        {
                            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                            received += read;

                            // 约每 256 KB 报一次，别把 UI 线程刷爆
                            if (received % (256 * 1024) < buffer.Length)
                                progress?.Report((received, total));
                        }

                        progress?.Report((received, total));
                    }

                    ExtractExecutable(archive, log);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    lastError = "连接超时";
                    log?.Report("连接超时，换下一个下载源。");
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    log?.Report($"下载失败：{ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"组件下载失败（{lastError}）。可以手动下载 {AssetName}，解压后把 terracotta.exe 放到：\n{InstallDir}");
        }
        finally
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
        }
    }

    /// <summary>从 tar.gz 里取出 terracotta.exe</summary>
    private static void ExtractExecutable(string archive, IProgress<string>? log)
    {
        if (TryExtract(archive, e => Path.GetFileName(e.Name).Equals("terracotta.exe", StringComparison.OrdinalIgnoreCase), log))
            return;

        // 包里没有完全同名的条目时，退一步取任意 exe
        if (TryExtract(archive, e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), log))
            return;

        throw new InvalidOperationException("下载到的压缩包里没有找到 terracotta.exe，请手动下载发行包。");
    }

    /// <summary>按条件从压缩包解出一个文件</summary>
    private static bool TryExtract(string archive, Func<TarEntry, bool> match, IProgress<string>? log)
    {
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);

        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            if (!match(entry)) continue;

            entry.ExtractToFile(ExePath, overwrite: true);
            log?.Report($"组件已解出：{ExePath}");
            return true;
        }

        return false;
    }

    /// <summary>确保组件进程在跑，并拿到本地 API 端口；失败返回 false</summary>
    public async Task<bool> EnsureRunningAsync(IProgress<string>? log, CancellationToken ct)
    {
        if (_port > 0 && await PingAsync(ct)) return true;

        _port = 0;

        // 已有实例在跑（比如上次没退干净）：锁文件里存着 2 字节大端端口
        if (TryReadLockPort(out var lockPort))
        {
            _port = lockPort;
            if (await PingAsync(ct))
            {
                log?.Report($"陶瓦联机已在运行，复用端口 {_port}。");
                return true;
            }
            _port = 0;
        }

        if (!IsInstalled)
        {
            log?.Report("陶瓦联机组件还没下载。");
            return false;
        }

        var portFile = Path.Combine(Path.GetTempPath(), $"comet-terracotta-{Environment.ProcessId}.json");
        try { if (File.Exists(portFile)) File.Delete(portFile); } catch { }

        try
        {
            _process = Process.Start(new ProcessStartInfo
            {
                FileName = ExePath,
                Arguments = $"--hmcl \"{portFile}\"",
                WorkingDirectory = InstallDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
        }
        catch (Exception ex)
        {
            log?.Report($"启动陶瓦联机失败：{ex.Message}");
            return false;
        }

        if (_process == null)
        {
            log?.Report("启动陶瓦联机失败：进程没有起来。");
            return false;
        }

        // 端口以 JSON 落到临时文件，先写 .tmp 再改名，所以看到文件就一定是完整内容
        for (var i = 0; i < 120; i++)
        {
            await Task.Delay(100, ct);
            if (!File.Exists(portFile)) continue;

            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(portFile, ct));
                if (doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var port) && port > 0)
                {
                    _port = port;
                    log?.Report($"陶瓦联机已启动，本地接口端口 {port}。");
                    return true;
                }
            }
            catch
            {
                // 文件可能正在改名，下一轮再读
            }
        }

        log?.Report("陶瓦联机启动超时（12 秒内没拿到端口）。");
        return false;
    }

    /// <summary>锁文件里的端口（2 字节大端）</summary>
    private static bool TryReadLockPort(out int port)
    {
        port = 0;
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "terracotta", "terracotta.lock");
            if (!File.Exists(path)) return false;

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 2) return false;

            port = (bytes[0] << 8) | bytes[1];
            return port > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>探测本地接口是否还活着</summary>
    public async Task<bool> PingAsync(CancellationToken ct)
    {
        if (_port <= 0) return false;

        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{_port}/meta", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读一次房间状态；接口不通返回 null</summary>
    public async Task<TerracottaStatus?> PollAsync(CancellationToken ct)
    {
        var text = await GetAsync("/state", ct);
        if (text == null) return null;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var status = new TerracottaStatus
            {
                State = root.TryGetProperty("state", out var s) ? s.GetString() ?? "waiting" : "waiting",
                Index = root.TryGetProperty("index", out var i) && i.TryGetInt64(out var idx) ? idx : 0,
                Room = root.TryGetProperty("room", out var r) ? r.GetString() ?? "" : "",
                Url = root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                Difficulty = root.TryGetProperty("difficulty", out var d) ? d.GetString() ?? "" : "",
                ExceptionType = root.TryGetProperty("type", out var t) && t.TryGetInt32(out var ty) ? ty : -1
            };

            if (root.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in profiles.EnumerateArray())
                {
                    status.Members.Add(new TerracottaMember
                    {
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        Kind = item.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : ""
                    });
                }
            }

            return status;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>以房主身份开房；room 为空时由组件自动生成新房间码</summary>
    public Task<bool> CreateRoomAsync(string player, CancellationToken ct)
    {
        var url = "/state/scanning?player=" + Uri.EscapeDataString(player ?? "");
        return RequestAsync(url, ct);
    }

    /// <summary>以加入方身份进房</summary>
    public Task<bool> JoinRoomAsync(string room, string player, CancellationToken ct)
    {
        var url = "/state/guesting?room=" + Uri.EscapeDataString(room ?? "")
                  + "&player=" + Uri.EscapeDataString(player ?? "");
        return RequestAsync(url, ct);
    }

    /// <summary>回到待机状态</summary>
    public Task<bool> ResetAsync(CancellationToken ct) => RequestAsync("/state/ide", ct);

    /// <summary>让组件优雅退出</summary>
    public async Task ShutdownAsync()
    {
        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{_port}/panic?peaceful=true");
        }
        catch
        {
            // 组件已经退出
        }

        _port = 0;
    }

    private async Task<bool> RequestAsync(string path, CancellationToken ct)
    {
        if (_port <= 0) return false;

        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{_port}{path}", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> GetAsync(string path, CancellationToken ct)
    {
        if (_port <= 0) return null;

        try
        {
            using var resp = await Http.GetAsync($"http://127.0.0.1:{_port}{path}", ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 组件进程按需保留：下次进来直接复用，不主动杀
        _process?.Dispose();
        _process = null;
    }
}
