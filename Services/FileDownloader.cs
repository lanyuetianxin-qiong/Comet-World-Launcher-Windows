using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CometLauncher.Services;

/// <summary>文件下载服务：多源选速 + 分段并发 + 断点续传 + 卡死检测 + SHA1 校验</summary>
public class FileDownloader
{
    /// <summary>单源探测超时：这么久还没有响应头就认为这个源不可用（探不出来的源直接跳过，别让一个慢源拖住整次下载）</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>下载中途连续这么久收不到字节，判定该源卡死（设置页可调）</summary>
    public static TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>所有源都失败时最多再来几轮（设置页可调）</summary>
    public static int MaxRounds { get; set; } = 3;

    /// <summary>读缓冲：256 KB</summary>
    private const int BufferSize = 256 * 1024;

    /// <summary>超过这个大小才分段下载。模组/资源包大多在 16 MB 以下，
    /// 对它们分段只会多出「Range 探测 + 每段一次 TLS 握手」，反而更慢（PCL2 / HMCL 对小文件都是单流）</summary>
    private const long SegmentedThreshold = 16 * 1024 * 1024;

    /// <summary>每段目标大小 2.5 MB</summary>
    private const long TargetSegmentSize = 2560 * 1024;

    /// <summary>最多同时开几段（设置页可调，默认 32）</summary>
    public static int MaxSegments { get; set; } = 32;

    /// <summary>分段下载总开关</summary>
    public static bool EnableSegmentedDownload { get; set; } = true;

    /// <summary>每写满这么多字节就 flush 一次并记下「确认落盘」的位置（续传只认这个位置）</summary>
    private const long CommitInterval = 4 * 1024 * 1024;

    /// <summary>残留的临时文件 / 元数据超过这个天数就当垃圾清掉</summary>
    private static readonly TimeSpan ResumeStateTtl = TimeSpan.FromDays(7);

    // client 非 readonly（代理可改）
    private static HttpClient _http = CreateHttp(null);
    private static HttpClient Http => _http;

    private static HttpClient CreateHttp(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(6),
            MaxConnectionsPerServer = 32,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };

        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = new WebProxy(proxy.Trim());
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"CometLauncher/{AppInfo.Version}");
        return client;
    }

    /// <summary>设置下载用的 HTTP 代理，传空则跟随系统代理</summary>
    public static void ConfigureProxy(string? proxyUrl)
    {
        // 旧 client 延迟释放
        Interlocked.Exchange(ref _http, CreateHttp(string.IsNullOrWhiteSpace(proxyUrl) ? null : proxyUrl));
    }

    public Task DownloadFileAsync(
        string url, string destPath, string? sha1 = null,
        IProgress<double>? progress = null, IProgress<string>? log = null,
        CancellationToken ct = default,
        IEnumerable<string>? fallbackUrls = null,
        bool probeSources = true,
        bool verifyExisting = true)
    {
        // 整段下载丢到线程池跑：分段下载一个文件会有一两千次 await 续体，
        // 如果都回到 UI 线程就绪队列，界面会直接「未响应」（地图这种大文件最明显）。
        return Task.Run(() => RunAsync(url, destPath, sha1, progress, log, ct, fallbackUrls, probeSources, verifyExisting), ct);
    }

    private async Task RunAsync(
        string url, string destPath, string? sha1,
        IProgress<double>? progress, IProgress<string>? log,
        CancellationToken ct, IEnumerable<string>? fallbackUrls, bool probeSources, bool verifyExisting)
    {
        var started = Environment.TickCount64;
        var dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var name = Path.GetFileName(destPath);

        // 大文件校验耗时较长，先记一行日志
        if (File.Exists(destPath) && sha1 != null && new FileInfo(destPath).Length > 8L * 1024 * 1024)
            log?.Report($"校验已存在的大文件 {name}（{new FileInfo(destPath).Length / 1024 / 1024.0:F1} MB）…");

        // 已存在且校验通过则跳过（0 字节视为损坏，需重新下载）
        if (File.Exists(destPath) && (sha1 == null || !verifyExisting || await VerifySha1Async(destPath, sha1, ct)))
        {
            if (new FileInfo(destPath).Length == 0)
            {
                log?.Report($"目标文件为 0 字节，重新下载：{name}");
                File.Delete(destPath);
            }
            else
            {
                log?.Report($"文件已存在且校验通过，跳过下载：{name}");
                progress?.Report(100);
                return;
            }
        }

        var tmp = destPath + ".part";

        // 存在 .part / .segN 时续传
        if (File.Exists(tmp) && sha1 != null && await VerifySha1Async(tmp, sha1, ct))
        {
            File.Move(tmp, destPath, true);
            DeleteResumeState(tmp);
            progress?.Report(100);
            return;
        }

        // 续传标识：有 SHA1 用 SHA1，否则用 URL
        var key = string.IsNullOrWhiteSpace(sha1) ? url : sha1!.Trim().ToLowerInvariant();
        var meta = LoadMeta(tmp);
        if (meta != null && !string.Equals(meta.Key, key, StringComparison.OrdinalIgnoreCase))
        {
            log?.Report($"发现属于其它文件的临时残留，清理后重下：{name}");
            meta = null;
        }
        if (meta == null)
        {
            DeleteResumeState(tmp);   // 没有元数据的 .part 来源不明，不能盲目追加
            meta = new PartMeta { Key = key };
            SaveMeta(tmp, meta);
        }

        var candidates = BuildCandidates(url, fallbackUrls);

        // 多源并行探测，按响应速度排序；只有一个源时跳过
        if (probeSources && candidates.Count > 1)
            candidates = await RankSourcesAsync(candidates, log, ct);

        Exception? lastEx = null;
        for (var round = 0; round < MaxRounds; round++)
        {
            var permanent = false;

            foreach (var u in candidates)
            {
                try
                {
                    await DownloadFromSourceAsync(u, tmp, sha1, meta, progress, log, ct);

                    if (sha1 != null && !await VerifySha1Async(tmp, sha1, ct))
                    {
                        DeleteResumeState(tmp);   // 内容不对：临时文件和元数据一起作废
                        throw new IOException("SHA1 校验失败：" + name);
                    }

                    File.Move(tmp, destPath, true);
                    DeleteResumeState(tmp);   // 成功收尾：别把 .segN / .meta 留在磁盘上
                    MarkHost(u, true);        // 这个域名能用，后续文件优先用它
                    progress?.Report(100);
                    LogSpeed(log, destPath, started, name);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;   // 用户主动取消：不重试
                }
                catch (Exception ex)
                {
                    // .part 保留着，下一个源（下一轮）接着续传
                    lastEx = ex;

                    // 404 / 403 / 429 不计入域名健康分
                    if (IsPermanent(ex)) permanent = true;
                    else if (!IsRateLimited(ex)) MarkHost(u, false);

                    log?.Report($"下载失败（{name} ← {Short(u)}）：{ex.Message}");
                }
            }

            // 404 直接失败，不再重试
            if (permanent) break;

            if (round < MaxRounds - 1)
            {
                // 429：退避时间加倍
                var rateLimited = lastEx is { } ex && IsRateLimited(ex);
                var wait = (rateLimited ? 2000 : 400) * (round + 1);
                log?.Report(rateLimited
                    ? $"下载源被限速（429），{wait} ms 后重试…"
                    : $"{wait} ms 后重试剩余下载源…");
                await Task.Delay(wait, ct);
            }
        }

        // 带出最后一次的真实错误信息
        throw new IOException($"下载失败：{name}（{lastEx?.Message ?? "没有可用的下载源"}）", lastEx);
    }

    /// <summary>下载完成后在日志里报一句实际速度，方便判断是源慢还是本机问题</summary>
    private static void LogSpeed(IProgress<string>? log, string path, long startedMs, string name)
    {
        if (log == null) return;

        try
        {
            var mb = new FileInfo(path).Length / 1024.0 / 1024.0;
            var seconds = Math.Max(0.001, (Environment.TickCount64 - startedMs) / 1000.0);
            log.Report($"{name} 下载完成：{mb:F1} MB，平均 {mb / seconds:F2} MB/s");
        }
        catch
        {
            // 日志不影响下载结果
        }
    }

    /// <summary>候选下载源：主地址 → 镜像/官方互为兜底 → 调用方追加的直链（去重）</summary>
    private static List<string> BuildCandidates(string url, IEnumerable<string>? fallbackUrls)
    {
        var list = new List<string> { url };
        foreach (var f in DownloadMirror.OfficialFallbacks(url))
            if (!string.IsNullOrEmpty(f) && !list.Contains(f)) list.Add(f);
        if (fallbackUrls != null)
            foreach (var f in fallbackUrls)
                if (!string.IsNullOrEmpty(f) && !list.Contains(f)) list.Add(f);

        // 按域名健康分重排候选源，成功过的排前面
        return list
            .Select((u, i) => (Url: u, Index: i))
            .OrderByDescending(x => HostScoreOf(x.Url))
            .ThenBy(x => x.Index)
            .Select(x => x.Url)
            .ToList();
    }

    /// <summary>域名 → 健康分（成功 +1，失败 -3，上下限 ±20）。进程内共享，跨文件生效</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> HostScore =
        new(StringComparer.OrdinalIgnoreCase);

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    private static int HostScoreOf(string url) =>
        HostScore.TryGetValue(HostOf(url), out var score) ? score : 0;

    private static void MarkHost(string url, bool ok)
    {
        var host = HostOf(url);
        HostScore.AddOrUpdate(host,
            ok ? 1 : -3,
            (_, old) => Math.Clamp(old + (ok ? 1 : -3), -20, 20));
    }

    /// <summary>并行探测所有候选源，按响应速度排序</summary>
    private static async Task<List<string>> RankSourcesAsync(List<string> candidates, IProgress<string>? log, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ranked = new List<string>();
        var gate = new object();

        var probes = candidates.Select(async u =>
        {
            try
            {
                var ms = await ProbeCoreAsync(u, cts.Token);
                if (ms >= 0)
                {
                    lock (gate) ranked.Add(u);
                    log?.Report($"下载源可用：{Short(u)}（{ms} ms）");
                }
            }
            catch
            {
                // 探测失败不算错误
            }
        }).ToList();

        // 只要有一个源可用了就立刻开跑，不用等所有探测都结束
        while (ranked.Count == 0 && probes.Any(t => !t.IsCompleted))
            await Task.WhenAny(probes);

        cts.Cancel();   // 剩下的探测没意义了，掐掉省流量

        if (ranked.Count == 0) return candidates;

        var ordered = new List<string>(ranked);
        foreach (var u in candidates)
            if (!ordered.Contains(u)) ordered.Add(u);

        return ordered;
    }

    /// <summary>探测地址的首字节耗时（毫秒），-1 表示不可用</summary>
    public static async Task<long> ProbeAsync(string url, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? ProbeTimeout);
        try { return await ProbeCoreAsync(url, cts.Token); }
        catch { return -1; }
    }

    /// <summary>用 1 字节 Range 探一下这个源通不通，返回首字节耗时（毫秒），失败返回 -1</summary>
    private static async Task<long> ProbeCoreAsync(string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new RangeHeaderValue(0, 0);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!resp.IsSuccessStatusCode && resp.StatusCode != HttpStatusCode.PartialContent)
            return -1;

        return sw.ElapsedMilliseconds;
    }

    /// <summary>从单个源下载：大文件先试分段并发，失败再单连接</summary>
    private async Task DownloadFromSourceAsync(string url, string tmp, string? sha1, PartMeta meta,
        IProgress<double>? progress, IProgress<string>? log, CancellationToken ct)
    {
        long existing;

        if (meta.Segments > 0)
        {
            // 上次是分段模式：以 .segN 为准，合并前 .part 不该存在（有就是上次合并中断的残渣）
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            existing = 0;
        }
        else
        {
            // 只认「已经 flush 到磁盘」的长度，超出部分（强杀时写坏的尾巴）直接截掉
            existing = TrimToCommitted(tmp, meta.Committed);
            if (existing > 0)
                log?.Report($"续传 {Path.GetFileName(tmp)}：已复用 {existing / 1024 / 1024.0:F1} MB");
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (existing > 0)
        {
            if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // 本地 .part 已经不比远端短了，交给调用方校验决定收尾
                return;
            }
            if (resp.StatusCode == HttpStatusCode.OK)
            {
                existing = 0;   // 该源不支持断点续传：老老实实从头下
                meta.Committed = 0;
                SaveMeta(tmp, meta);
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }

        resp.EnsureSuccessStatusCode();

        var length = resp.Content.Headers.ContentLength ?? -1;
        var total = length > 0 ? length + existing : -1;

        // 大文件切成多段并发拉；已经下了一半的 .part 继续走单连接续传
        var rangeHint = resp.Headers.AcceptRanges.Any(v => v.Equals("bytes", StringComparison.OrdinalIgnoreCase));
        if (existing == 0 && EnableSegmentedDownload && total >= SegmentedThreshold && rangeHint)
        {
            if (await TrySegmentedDownloadAsync(url, tmp, total, meta, progress, log, ct))
            {
                if (total > 0) progress?.Report(99);
                return;
            }

            // 声称支持 Range 实际不认：段文件已经没用，清掉退化到单连接（body 还没读过）
            CleanupSegments(tmp);
            meta.Segments = 0;
            meta.SegCommitted = Array.Empty<long>();
            SaveMeta(tmp, meta);
        }

        await ReadBodyAsync(resp, tmp, existing, total, meta, progress, log, ct);
    }

    /// <summary>把当前响应的 body 读进本地文件（existing &gt; 0 时按追加处理）</summary>
    private static async Task ReadBodyAsync(HttpResponseMessage resp, string tmp, long existing, long total,
        PartMeta meta, IProgress<double>? progress, IProgress<string>? log, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(tmp, existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.Read, BufferSize, useAsync: true);

        var buffer = new byte[BufferSize];
        long received = existing;
        long lastCommit = existing;
        double lastReported = -1;

        // 看门狗：复用一个可重置的 CTS，而不是每读一块就 new 一个 Task.Delay。
        // 并发下载时，后者会每秒堆出成百上千个迟迟不结束的定时器，白占 CPU / GC。
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        try
        {
            while (true)
            {
                int read;
                try
                {
                    stall.CancelAfter(StallTimeout);   // 每收到一次数据就把倒计时重置
                    read = await stream.ReadAsync(buffer.AsMemory(), stall.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"{StallTimeout.TotalSeconds:F0} 秒内没有收到任何数据");
                }

                if (read <= 0) break;

                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                received += read;

                // 每 4 MB 落盘并记录确认位置
                if (received - lastCommit >= CommitInterval)
                {
                    await FlushAndCommitAsync(fs, tmp, meta, received, ct);
                    lastCommit = received;
                }

                if (total > 0)
                {
                    // 同一百分比不重复上报进度
                    var pct = Math.Min(99.0, received * 100.0 / total);
                    if (pct - lastReported >= 0.5 || pct >= 99.0)
                    {
                        lastReported = pct;
                        progress?.Report(pct);
                    }
                }
            }
        }
        finally
        {
            // 取消或异常时记录已写入的长度，便于续传
            try { await fs.FlushAsync(CancellationToken.None); } catch { /* 尽力而为 */ }
            meta.Committed = received;
            meta.Segments = 0;
            SaveMeta(tmp, meta);
        }

        // 长度不足判失败（.part 留作续传）
        if (total > 0 && received < total)
            throw new IOException($"数据不完整：{received} / {total} 字节");

        if (total <= 0) progress?.Report(99);
        if (existing > 0)
            log?.Report($"续传完成：{Path.GetFileName(tmp)}（复用 {existing / 1024 / 1024.0:F1} MB）");
    }

    /// <summary>flush + 记录「确认落盘」位置（续传只认这个位置）</summary>
    private static async Task FlushAndCommitAsync(FileStream fs, string tmp, PartMeta meta, long value,
        CancellationToken ct)
    {
        await fs.FlushAsync(ct);
        meta.Committed = value;
        meta.Segments = 0;
        SaveMeta(tmp, meta);
    }

    // ===================== 分段并发（多线程）下载 =====================

    /// <summary>探测源是否支持 Range 请求</summary>
    private static async Task<bool> SupportsRangeAsync(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProbeTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, 1);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return resp.StatusCode == HttpStatusCode.PartialContent;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>分段并发下载：切成 N 段，每段一条连接同时拉，完成后按顺序拼成 .part。</summary>
    private async Task<bool> TrySegmentedDownloadAsync(string url, string tmp, long total, PartMeta meta,
        IProgress<double>? progress, IProgress<string>? log, CancellationToken ct)
    {
        if (!await SupportsRangeAsync(url, ct)) return false;

        var maxSegments = Math.Max(1, MaxSegments);
        var segments = maxSegments <= 1
            ? 1
            : (int)Math.Clamp(total / TargetSegmentSize, 2, maxSegments);
        var chunk = (total + segments - 1) / segments;

        // 段布局变化时作废旧段文件
        if (meta.Segments != segments || meta.Total != total || meta.SegCommitted.Length != segments)
        {
            if (meta.Segments > 0 || meta.SegCommitted.Length > 0) CleanupSegments(tmp);
            meta.Segments = segments;
            meta.Total = total;
            meta.SegCommitted = new long[segments];
            SaveMeta(tmp, meta);
        }

        var segPaths = new string[segments];
        long receivedTotal = 0;
        double lastReported = -1;
        var gate = new object();
        long lastMetaSave = Environment.TickCount64;

        void Report(long delta)
        {
            if (delta <= 0) return;
            var now = Interlocked.Add(ref receivedTotal, delta);
            var pct = Math.Min(99.0, now * 100.0 / total);
            lock (gate)
            {
                if (pct - lastReported < 0.5 && pct < 99.0) return;
                lastReported = pct;
            }
            progress?.Report(pct);
        }

        // 每段每落盘一次就更新自己的「确认位置」；元数据整体最多每秒写一次，别让 8 个线程抢文件
        void Commit(int index, long value)
        {
            meta.SegCommitted[index] = value;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastMetaSave) < 1000) return;
            Interlocked.Exchange(ref lastMetaSave, now);
            lock (gate) SaveMeta(tmp, meta);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = new List<Task>(segments);
        Exception? firstError = null;

        for (var i = 0; i < segments; i++)
        {
            var index = i;
            var from = (long)i * chunk;
            var to = Math.Min(total, from + chunk) - 1;
            var path = $"{tmp}.seg{index}";
            segPaths[index] = path;

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    await DownloadSegmentAsync(url, path, from, to,
                        () => meta.SegCommitted[index], Report,
                        value => Commit(index, value), linked.Token);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref firstError, ex, null);
                    linked.Cancel();   // 一段挂了就别让其它段白跑
                    throw;
                }
            }, linked.Token));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 段文件留着，下次（含换源）继续按 Range 续传
            lock (gate) SaveMeta(tmp, meta);
            throw firstError ?? new IOException("分段下载失败");
        }

        // 按顺序拼成一个文件
        try
        {
            await using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                             BufferSize, useAsync: true))
            {
                foreach (var path in segPaths)
                {
                    await using var inFs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        BufferSize, useAsync: true);
                    await inFs.CopyToAsync(outFs, BufferSize, ct);
                }
            }
        }
        catch
        {
            // 合并中途失败：.part 可能只有一半，删掉它，段文件还在，下次重新合并
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }

        CleanupSegments(tmp);
        meta.Segments = 0;
        meta.SegCommitted = Array.Empty<long>();
        meta.Committed = total;
        SaveMeta(tmp, meta);
        log?.Report($"{Path.GetFileName(tmp)} 已用 {segments} 段并发下载完成");
        return true;
    }

    /// <summary>下一段 [from, to]（闭区间）；段文件已有内容就按 Range 从断点继续。</summary>
    private static async Task DownloadSegmentAsync(string url, string path, long from, long to,
        Func<long> committedOf, Action<long> report, Action<long> commit, CancellationToken ct)
    {
        var segLength = to - from + 1;
        long reported = 0;

        for (var attempt = 0; ; attempt++)
        {
            // 只认已确认落盘的长度，超出部分（半截写入）截掉
            var existing = TrimToCommitted(path, Math.Min(committedOf(), segLength));
            if (existing > reported)
            {
                report(existing - reported);   // 续传的已有部分只计一次
                reported = existing;
            }
            if (existing >= segLength) return;

            try
            {
                await DownloadSegmentBodyAsync(url, path, from, to, segLength, existing, report, commit, ct);
                return;
            }
            catch (Exception ex) when (attempt < 2 && IsTransient(ex) && !ct.IsCancellationRequested)
            {
                await Task.Delay(RetryDelay(ex, attempt), ct);
            }
        }
    }

    private static async Task DownloadSegmentBodyAsync(string url, string path, long from, long to, long segLength,
        long existing, Action<long> report, Action<long> commit, CancellationToken ct)
    {
        // 分段请求强制 HTTP/1.1：走 HTTP/2 时所有段会复用同一条 TCP 连接，
        // 服务端限流（MAX_CONCURRENT_STREAMS / 单连接带宽）一上来速度就掉成单线程。
        using var req = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        req.Headers.Range = new RangeHeaderValue(from + existing, to);

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
            throw new NotSupportedException("该下载源不支持分段下载");
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(path, existing > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.Read, BufferSize, useAsync: true);

        var buffer = new byte[BufferSize];
        long got = existing;
        long lastCommit = existing;

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);

        try
        {
            while (true)
            {
                int read;
                try
                {
                    stall.CancelAfter(StallTimeout);
                    read = await stream.ReadAsync(buffer.AsMemory(), stall.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"分段 {from}-{to} 连续 {StallTimeout.TotalSeconds:F0} 秒没有数据");
                }

                if (read <= 0) break;

                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                got += read;
                report(read);

                if (got - lastCommit >= CommitInterval)
                {
                    await fs.FlushAsync(ct);
                    lastCommit = got;
                    commit(got);
                }
            }
        }
        finally
        {
            // 取消 / 异常时记录已写入的段进度
            try { await fs.FlushAsync(CancellationToken.None); } catch { /* 尽力而为 */ }
            commit(got);
        }

        if (got < segLength)
            throw new IOException($"分段数据不完整：{got} / {segLength} 字节");
    }

    /// <summary>删掉某个文件的所有 .segN 临时段</summary>
    private static void CleanupSegments(string tmp)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(tmp) ?? ".",
                         Path.GetFileName(tmp) + ".seg*"))
            {
                try { File.Delete(path); } catch { /* 被占用就算了 */ }
            }
        }
        catch
        {
            // 目录不存在 / 没权限：不影响下载结果
        }
    }

    // ===================== 断点续传状态 =====================
    // .part 长度不可靠，另存元数据记录已 flush 的长度

    private sealed class PartMeta
    {
        /// <summary>文件标识：有 SHA1 用 SHA1，否则用 URL</summary>
        public string Key { get; set; } = "";

        /// <summary>远端总长度（-1 = 未知）</summary>
        public long Total { get; set; } = -1;

        /// <summary>单连接模式：已确认落盘的字节数</summary>
        public long Committed { get; set; }

        /// <summary>0 = 单连接；&gt;0 = 分段模式（段数）</summary>
        public int Segments { get; set; }

        /// <summary>分段模式：每一段已确认落盘的字节数</summary>
        public long[] SegCommitted { get; set; } = Array.Empty<long>();

        public DateTime SavedAt { get; set; } = DateTime.UtcNow;
    }

    private static string MetaPath(string tmp) => tmp + ".meta";

    private static PartMeta? LoadMeta(string tmp)
    {
        try
        {
            var path = MetaPath(tmp);
            if (!File.Exists(path)) return null;

            var meta = JsonSerializer.Deserialize<PartMeta>(File.ReadAllText(path));
            if (meta == null) return null;
            if (DateTime.UtcNow - meta.SavedAt > ResumeStateTtl)
            {
                return null;   // 一周前的残留：别再往上面接了
            }
            return meta;
        }
        catch
        {
            return null;       // 元数据坏了就当没有，最差也只是重下
        }
    }

    private static void SaveMeta(string tmp, PartMeta meta)
    {
        try
        {
            meta.SavedAt = DateTime.UtcNow;
            File.WriteAllText(MetaPath(tmp), JsonSerializer.Serialize(meta));
        }
        catch
        {
            // 元数据写不进去（磁盘满 / 被占用）不影响本次下载，只是下次不能续传
        }
    }

    /// <summary>清掉某个目标的全部续传状态（.part / .segN / .meta）</summary>
    private static void DeleteResumeState(string tmp)
    {
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        CleanupSegments(tmp);
        try { if (File.Exists(MetaPath(tmp))) File.Delete(MetaPath(tmp)); } catch { }
    }

    /// <summary>把文件截断到「已确认落盘」的长度，丢掉可能写坏的尾巴</summary>
    private static long TrimToCommitted(string path, long committed)
    {
        if (!File.Exists(path)) return 0;

        var length = new FileInfo(path).Length;
        var keep = Math.Min(length, committed);
        if (length > keep)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                fs.SetLength(keep);
            }
            catch
            {
                return 0;   // 截断失败就当这个文件不可用，从头下
            }
        }
        return keep;
    }

    /// <summary>4xx（408 / 429 除外）判为永久失败</summary>
    private static bool IsPermanent(Exception ex)
    {
        if (ex is not HttpRequestException { StatusCode: { } status }) return false;
        return (int)status is >= 400 and < 500
               && status != HttpStatusCode.RequestTimeout
               && status != HttpStatusCode.TooManyRequests;
    }

    /// <summary>限速类响应：不是域名挂了，别把它沉底，退避重试就行</summary>
    private static bool IsRateLimited(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable };

    /// <summary>值得原地重试的临时错误（限速 / 5xx / 超时 / 数据没下够）</summary>
    private static bool IsTransient(Exception ex) =>
        ex is TimeoutException
        || ex is IOException
        || (ex is HttpRequestException http
            && (http.StatusCode is null
                || http.StatusCode is HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout));

    private static TimeSpan RetryDelay(Exception ex, int attempt) =>
        IsRateLimited(ex)
            ? TimeSpan.FromSeconds(2 * (attempt + 1))   // 限速：退避久一点
            : TimeSpan.FromSeconds(1.0 * (attempt + 1));

    /// <summary>日志里只显示「域名/文件名」</summary>
    private static string Short(string url)
    {
        try
        {
            var u = new Uri(url);
            var file = Path.GetFileName(u.LocalPath);
            return string.IsNullOrEmpty(file) ? u.Host : $"{u.Host}/{file}";
        }
        catch
        {
            return url;
        }
    }

    /// <summary>把远端文件名字段净化为安全的本地文件名（防路径穿越、绝对路径与非法字符）</summary>
    public static string SanitizeFileName(string name)
    {
        var fileName = Path.GetFileName(name ?? "");
        if (string.IsNullOrWhiteSpace(fileName) || fileName is "." or "..")
            fileName = "download";
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var c in invalid) fileName = fileName.Replace(c, '_');
        return string.IsNullOrWhiteSpace(fileName) ? "download" : fileName;
    }

    public static bool VerifySha1(string path, string expected)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var sha = SHA1.Create();
            var hash = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            return hash.Equals(expected.Trim().ToLowerInvariant(), StringComparison.Ordinal);
        }
        catch { return false; }
    }

    /// <summary>SHA1 校验在后台线程执行</summary>
    public static Task<bool> VerifySha1Async(string path, string expected, CancellationToken ct = default) =>
        Task.Run(() => VerifySha1(path, expected), ct);
}
