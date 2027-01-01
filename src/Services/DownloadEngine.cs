using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AetherMC.Models;

namespace AetherMC.Services;

public class DownloadEngine
{
    private const long InMemoryMaxBytes = 6 * 1024 * 1024;           // <= 6 MB inside batch: RAM stream + instant SHA1 + single atomic disk write
    private const long SingleChunkThresholdBytes = 1 * 1024 * 1024;  // Standalone file (Update / Mod / Shader / Java): >= 1 MB -> multi-mirror chunked racing + live progress!
    private const long BatchChunkThresholdBytes = 6 * 1024 * 1024;   // Inside batch: > 6 MB (zero dead zone!) -> 4-8 chunks with SemaphoreSlim(4)
    private const int SingleChunkSegments = 16;
    private const int BatchChunkSegments = 8;
    private const int RaceProbeBytes = 65536; // 64 KB
    private const int StreamBufferSize = 131072; // 128 KB high-throughput buffer

    private sealed class HostSpeedStats
    {
        public double EwmaBytesPerSec = 1024 * 1024;
        public double EwmaSuccessRate = 1.0;
        public int Samples;
        public readonly object Gate = new();

        public double EffectiveWeight
        {
            get
            {
                lock (Gate)
                {
                    // Cubic reliability penalty: a host with 35% timeout rate drops to ~27% weight automatically!
                    double reliability = Math.Clamp(EwmaSuccessRate, 0.05, 1.0);
                    return Math.Max(8_192, EwmaBytesPerSec * reliability * reliability * reliability);
                }
            }
        }

        public void RecordSuccess(long bytes, double elapsedSec)
        {
            if (bytes <= 0 || elapsedSec <= 0.001) return;
            double speed = Math.Min(bytes / elapsedSec, 100 * 1024 * 1024);
            lock (Gate)
            {
                EwmaBytesPerSec = Samples == 0 ? speed : (EwmaBytesPerSec * 0.72 + speed * 0.28);
                EwmaSuccessRate = Samples == 0 ? 1.0 : (EwmaSuccessRate * 0.85 + 0.15);
                Samples++;
            }
        }

        public void RecordFailure()
        {
            lock (Gate)
            {
                EwmaSuccessRate = Samples == 0 ? 0.45 : (EwmaSuccessRate * 0.75);
                EwmaBytesPerSec *= 0.80;
                Samples++;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, HostSpeedStats> HostStats = new(StringComparer.OrdinalIgnoreCase);

    private static string GetHostKey(string url)
    {
        try { return new Uri(url).Host; }
        catch { return url; }
    }

    private static void RecordHostSuccess(string url, long bytes, double elapsedSec)
    {
        HostStats.GetOrAdd(GetHostKey(url), _ => new HostSpeedStats()).RecordSuccess(bytes, elapsedSec);
    }

    private static void RecordHostFailure(string url)
    {
        HostStats.GetOrAdd(GetHostKey(url), _ => new HostSpeedStats()).RecordFailure();
    }

    private static List<string> SelectWeightedCandidateOrder(IReadOnlyList<string> rawUrls, int batchIndex)
    {
        var distinct = rawUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count <= 1) return distinct;

        if (batchIndex < 0)
        {
            return distinct
                .OrderByDescending(u => HostStats.TryGetValue(GetHostKey(u), out var s) ? s.EffectiveWeight : 1024 * 1024)
                .ToList();
        }

        // First 12 items sample both mirrors evenly
        if (batchIndex < 12)
        {
            if (batchIndex % 2 == 1)
                (distinct[0], distinct[1]) = (distinct[1], distinct[0]);
            return distinct;
        }

        var top2 = distinct.Take(2).ToList();
        double w0 = HostStats.TryGetValue(GetHostKey(top2[0]), out var s0) ? s0.EffectiveWeight : 1024 * 1024;
        double w1 = HostStats.TryGetValue(GetHostKey(top2[1]), out var s1) ? s1.EffectiveWeight : 1024 * 1024;

        double p0 = w0 / (w0 + w1);
        if (p0 > 0.88) p0 = 0.96;
        else if (p0 < 0.12) p0 = 0.04;

        double slot = (batchIndex * 0.61803398875) % 1.0;
        if (slot >= p0)
            (distinct[0], distinct[1]) = (distinct[1], distinct[0]);

        return distinct;
    }

    /// <summary>
    /// Interleaves huge files first (so client.jar starts at t=0), then mixes medium & small files
    /// so we neither starve 64 large music tracks simultaneously nor hit a 99% long-tail!
    /// </summary>
    private static List<(DownloadItem Item, int Index)> BuildInterleavedSchedule(IReadOnlyList<DownloadItem> items)
    {
        var huge = new List<DownloadItem>();
        var medium = new List<DownloadItem>();
        var small = new List<DownloadItem>();

        foreach (var it in items)
        {
            if (it.ExpectedSize >= BatchChunkThresholdBytes) huge.Add(it);
            else if (it.ExpectedSize >= 512 * 1024) medium.Add(it);
            else small.Add(it);
        }

        huge.Sort((a, b) => b.ExpectedSize.CompareTo(a.ExpectedSize));
        medium.Sort((a, b) => b.ExpectedSize.CompareTo(a.ExpectedSize));
        small.Sort((a, b) => b.ExpectedSize.CompareTo(a.ExpectedSize));

        var ordered = new List<DownloadItem>(items.Count);
        ordered.AddRange(huge);

        // Interleave 1 medium file with every 4 small files -> keeps file count flying AND pipe saturated!
        int mi = 0, si = 0;
        while (mi < medium.Count || si < small.Count)
        {
            if (mi < medium.Count) ordered.Add(medium[mi++]);
            for (int k = 0; k < 4 && si < small.Count; k++)
                ordered.Add(small[si++]);
        }

        return ordered.Select((item, idx) => (item, idx)).ToList();
    }

    public static async Task<bool> VerifyFileAsync(
        string filePath,
        string? expectedSha1 = null,
        string? expectedSha512 = null,
        long expectedSize = 0,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            return false;

        var info = new FileInfo(filePath);
        if (info.Length == 0)
            return false;

        if (expectedSize > 0 && info.Length != expectedSize)
            return false;

        if (!string.IsNullOrWhiteSpace(expectedSha512))
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var hash = await SHA512.HashDataAsync(fs, ct);
            return string.Equals(Convert.ToHexString(hash), expectedSha512.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha1))
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var hash = await SHA1.HashDataAsync(fs, ct);
            return string.Equals(Convert.ToHexString(hash), expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    private static bool VerifyBytesInMemory(byte[] data, int length, string? expectedSha1, string? expectedSha512, long expectedSize)
    {
        if (length <= 0) return false;
        if (expectedSize > 0 && length != expectedSize) return false;

        if (!string.IsNullOrWhiteSpace(expectedSha512))
        {
            var hash = SHA512.HashData(data.AsSpan(0, length));
            return string.Equals(Convert.ToHexString(hash), expectedSha512.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha1))
        {
            var hash = SHA1.HashData(data.AsSpan(0, length));
            return string.Equals(Convert.ToHexString(hash), expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    public async Task DownloadBatchAsync(
        string taskName,
        IReadOnlyList<DownloadItem> items,
        int maxConcurrency,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default,
        bool cleanupOnCancel = true)
    {
        if (items.Count == 0)
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = taskName,
                CurrentStage = "所有文件均已就绪",
                CompletedFiles = 0,
                TotalFiles = 0,
                Percent = 100
            });
            return;
        }

        // Pre-create all unique target directories once up-front
        var uniqueDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var d = Path.GetDirectoryName(item.DestinationPath);
            if (!string.IsNullOrEmpty(d)) uniqueDirs.Add(d);
        }
        foreach (var d in uniqueDirs)
            Directory.CreateDirectory(d);

        var scheduledItems = BuildInterleavedSchedule(items);

        var clampedConcurrency = Math.Clamp(maxConcurrency, 1, 192);
        int totalFiles = scheduledItems.Count;
        int completedFiles = 0;
        long totalExpectedBytes = items.Sum(i => i.ExpectedSize > 0 ? i.ExpectedSize : 0);
        long downloadedBytes = 0;

        var createdFiles = new ConcurrentBag<string>();
        var touchedPartFiles = new ConcurrentBag<string>();
        using var chunkGate = new SemaphoreSlim(4, 4); // Up to 4 large files chunking cleanly -> eliminates 6-15 MB dead zone without socket explosion!

        var sw = Stopwatch.StartNew();
        long lastSampleBytes = 0;
        long lastSampleMs = 0;
        double currentSpeed = 0;
        var reportGate = new object();

        void ReportNow(string stage, bool force = false)
        {
            if (progress == null) return;
            lock (reportGate)
            {
                long nowMs = sw.ElapsedMilliseconds;
                if (!force && nowMs - lastSampleMs < 110)
                    return;

                long curBytes = Interlocked.Read(ref downloadedBytes);
                if (totalExpectedBytes > 0 && curBytes > totalExpectedBytes) curBytes = totalExpectedBytes;
                long deltaMs = Math.Max(1, nowMs - lastSampleMs);
                long deltaBytes = Math.Max(0, curBytes - lastSampleBytes);
                double instantSpeed = deltaBytes * 1000.0 / deltaMs;
                currentSpeed = currentSpeed <= 0 ? instantSpeed : (currentSpeed * 0.65 + instantSpeed * 0.35);

                lastSampleMs = nowMs;
                lastSampleBytes = curBytes;

                int done = Volatile.Read(ref completedFiles);
                double pct = totalExpectedBytes > 0
                    ? Math.Min(100.0, curBytes * 100.0 / totalExpectedBytes)
                    : (done * 100.0 / totalFiles);

                progress.Report(new DownloadProgressSnapshot
                {
                    TaskName = taskName,
                    CurrentStage = stage,
                    CompletedFiles = done,
                    TotalFiles = totalFiles,
                    DownloadedBytes = curBytes,
                    TotalBytes = totalExpectedBytes,
                    BytesPerSecond = currentSpeed,
                    Percent = pct
                });
            }
        }

        ReportNow($"双源并发高速下载 ({totalFiles} 个文件，{clampedConcurrency} 并发)...", force: true);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = clampedConcurrency,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(scheduledItems, options, async (entry, token) =>
            {
                await DownloadSingleInternalAsync(
                    entry.Item,
                    enableChunked,
                    isInsideBatch: totalFiles > 6,
                    batchTotalCount: totalFiles,
                    batchIndex: entry.Index,
                    chunkGate: totalFiles > 6 ? chunkGate : null,
                    bytesDelta =>
                    {
                        Interlocked.Add(ref downloadedBytes, bytesDelta);
                        ReportNow($"正在下载: {entry.Item.DisplayName}");
                    },
                    createdFiles,
                    touchedPartFiles,
                    token);

                Interlocked.Increment(ref completedFiles);
                ReportNow($"已完成: {entry.Item.DisplayName}");
            });

            ReportNow("下载与完整性校验全部完成", force: true);
        }
        catch (OperationCanceledException)
        {
            if (cleanupOnCancel)
            {
                progress?.Report(new DownloadProgressSnapshot
                {
                    TaskName = taskName,
                    CurrentStage = "正在清理已取消的下载文件...",
                    Percent = 0
                });
                CleanupBatchArtifacts(createdFiles, touchedPartFiles);
            }
            throw;
        }
    }

    public Task DownloadSingleAsync(
        DownloadItem item,
        bool enableChunked = true,
        Action<long>? onBytesReceived = null,
        CancellationToken ct = default)
    {
        return DownloadSingleInternalAsync(item, enableChunked, isInsideBatch: false, batchTotalCount: 1, batchIndex: -1, chunkGate: null, onBytesReceived, null, null, ct);
    }

    private static async Task DownloadSingleInternalAsync(
        DownloadItem item,
        bool enableChunked,
        bool isInsideBatch,
        int batchTotalCount,
        int batchIndex,
        SemaphoreSlim? chunkGate,
        Action<long>? onBytesReceived,
        ConcurrentBag<string>? createdFilesTracker,
        ConcurrentBag<string>? touchedPartTracker,
        CancellationToken ct)
    {
        if (await VerifyFileAsync(item.DestinationPath, item.ExpectedSha1, item.ExpectedSha512, item.ExpectedSize, ct))
        {
            if (item.ExpectedSize > 0)
                onBytesReceived?.Invoke(item.ExpectedSize);
            return;
        }

        var urls = SelectWeightedCandidateOrder(item.CandidateUrls, batchIndex);
        if (urls.Count == 0)
            throw new InvalidOperationException($"下载项 {item.DisplayName} 缺少有效 URL");

        // FAST PATH for batch small files (<= 6 MB) or tiny standalone files (< 1 MB):
        // Standalone files >= 1 MB (like 2.7 MB launcher updates / shaders) go straight to multi-mirror chunked racing for live progress & multi-pipe speed!
        bool useInMemoryFastPath = item.ExpectedSize > 0
            && item.ExpectedSize <= InMemoryMaxBytes
            && (isInsideBatch || !enableChunked || item.ExpectedSize < SingleChunkThresholdBytes);
        if (useInMemoryFastPath)
        {
            if (!isInsideBatch)
            {
                var pDir = Path.GetDirectoryName(item.DestinationPath);
                if (!string.IsNullOrEmpty(pDir)) Directory.CreateDirectory(pDir);
            }

            await DownloadSmallFileHedgedInMemoryAsync(item, urls, onBytesReceived, createdFilesTracker, ct);
            return;
        }

        // LARGE FILE PATH (> 4 MB or unknown size)
        var parentDir = Path.GetDirectoryName(item.DestinationPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var partPath = item.DestinationPath + ".aether.part";
        touchedPartTracker?.Add(partPath);
        Exception? lastException = null;

        try
        {
            long chunkThreshold = isInsideBatch ? BatchChunkThresholdBytes : SingleChunkThresholdBytes;
            int chunkSegments = isInsideBatch
                ? (item.ExpectedSize >= 15 * 1024 * 1024 ? BatchChunkSegments : 4)
                : SingleChunkSegments;

            if (enableChunked && (item.ExpectedSize <= 0 || item.ExpectedSize >= chunkThreshold))
            {
                bool acquiredGate = chunkGate == null || await chunkGate.WaitAsync(0, ct);
                if (acquiredGate)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        TryDeleteQuietly(partPath);
                        bool chunkedOk = await TryRaceAndChunkedDownloadAsync(urls, partPath, item.ExpectedSize, chunkThreshold, chunkSegments, onBytesReceived, ct);
                        if (chunkedOk)
                        {
                            if (await VerifyFileAsync(partPath, item.ExpectedSha1, item.ExpectedSha512, item.ExpectedSize, ct))
                            {
                                ct.ThrowIfCancellationRequested();
                                File.Move(partPath, item.DestinationPath, overwrite: true);
                                createdFilesTracker?.Add(item.DestinationPath);
                                return;
                            }
                            TryDeleteQuietly(partPath);
                        }
                    }
                    finally
                    {
                        chunkGate?.Release();
                    }
                }
            }

            // Streaming fallback for large files (3 passes across all candidate mirrors)
            for (int pass = 1; pass <= 3; pass++)
            {
                var passUrls = pass == 1 ? urls : SelectWeightedCandidateOrder(item.CandidateUrls, -1);
                foreach (var url in passUrls)
                {
                    ct.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    long fileBytes = 0;
                    try
                    {
                        bool hasAlternateMirror = passUrls.Count > 1 && pass < 3;
                        long slowFloor = !hasAlternateMirror ? 0 : (batchTotalCount <= 80 ? 450 * 1024 : 160 * 1024);
                        await StreamLargeFileToDiskAsync(
                            url,
                            partPath,
                            abortIfSlowerThanBytesPerSec: slowFloor,
                            delta =>
                            {
                                fileBytes += delta;
                                onBytesReceived?.Invoke(delta);
                            },
                            ct);

                        sw.Stop();
                        if (!await VerifyFileAsync(partPath, item.ExpectedSha1, item.ExpectedSha512, item.ExpectedSize, ct))
                        {
                            RecordHostFailure(url);
                            if (fileBytes > 0) onBytesReceived?.Invoke(-fileBytes);
                            TryDeleteQuietly(partPath);
                            throw new IOException($"文件校验失败 (SHA/Size 不匹配): {item.DisplayName}");
                        }

                        RecordHostSuccess(url, fileBytes > 0 ? fileBytes : item.ExpectedSize, sw.Elapsed.TotalSeconds);
                        ct.ThrowIfCancellationRequested();
                        File.Move(partPath, item.DestinationPath, overwrite: true);
                        createdFilesTracker?.Add(item.DestinationPath);
                        return;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        RecordHostFailure(url);
                        if (fileBytes > 0) onBytesReceived?.Invoke(-fileBytes);
                        lastException = ex;
                        TryDeleteQuietly(partPath);
                    }
                }

                if (pass < 3)
                    await Task.Delay(200 * pass, ct);
            }

            throw new HttpRequestException($"下载失败 [{item.DisplayName}]: {lastException?.Message}", lastException);
        }
        catch
        {
            TryDeleteQuietly(partPath);
            throw;
        }
    }

    /// <summary>
    /// Downloads &lt;= 4 MB files into RAM over HTTP/1.1 with on-the-fly SHA1 verification.
    /// Uses first-byte / read-inactivity timeouts ONLY (NEVER aborts an actively streaming file!),
    /// and fires a parallel hedged backup if the primary stalls past 2.5s.
    /// </summary>
    private static async Task DownloadSmallFileHedgedInMemoryAsync(
        DownloadItem item,
        IReadOnlyList<string> urls,
        Action<long>? onBytesReceived,
        ConcurrentBag<string>? createdFilesTracker,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        int hedgeDelayMs = item.ExpectedSize < 256 * 1024 ? 2000 : 2600;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string primary = urls[(attempt * 2) % urls.Count];
            string? backup = urls.Count > 1 ? urls[(attempt * 2 + 1) % urls.Count] : null;
            if (string.Equals(backup, primary, StringComparison.OrdinalIgnoreCase)) backup = null;

            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var primaryTask = FetchAndVerifyInMemoryAsync(primary, item, raceCts.Token);

            try
            {
                if (backup != null)
                {
                    var delayTask = Task.Delay(hedgeDelayMs, raceCts.Token);
                    var first = await Task.WhenAny(primaryTask, delayTask);
                    if (first == primaryTask)
                    {
                        var res = await primaryTask;
                        if (res != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, res.Value.Data, res.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                        var bRes = await FetchAndVerifyInMemoryAsync(backup, item, raceCts.Token);
                        if (bRes != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, bRes.Value.Data, bRes.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                    }
                    else
                    {
                        // Primary slow -> fire hedged backup in parallel while primary keeps streaming!
                        var backupTask = FetchAndVerifyInMemoryAsync(backup, item, raceCts.Token);
                        var winnerTask = await Task.WhenAny(primaryTask, backupTask);
                        var wRes = await winnerTask;
                        if (wRes != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, wRes.Value.Data, wRes.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                        var otherTask = winnerTask == primaryTask ? backupTask : primaryTask;
                        var oRes = await otherTask;
                        if (oRes != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, oRes.Value.Data, oRes.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                    }
                }
                else
                {
                    var res = await primaryTask;
                    if (res != null)
                    {
                        await CommitVerifiedMemoryFileAsync(item.DestinationPath, res.Value.Data, res.Value.Length, onBytesReceived, createdFilesTracker, ct);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastErr = ex;
            }

            if (attempt < 2)
                await Task.Delay(180 * (attempt + 1), ct);
        }

        throw new HttpRequestException($"下载失败 [{item.DisplayName}]: {lastErr?.Message ?? "所有镜像源均校验失败或超时"}", lastErr);
    }

    private static async Task CommitVerifiedMemoryFileAsync(
        string destPath,
        byte[] data,
        int length,
        Action<long>? onBytesReceived,
        ConcurrentBag<string>? createdFilesTracker,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, Math.Min(StreamBufferSize, Math.Max(4096, length)), useAsync: true))
        {
            await fs.WriteAsync(data.AsMemory(0, length), ct);
        }
        createdFilesTracker?.Add(destPath);
        onBytesReceived?.Invoke(length);
        if (ct.IsCancellationRequested)
        {
            TryDeleteQuietly(destPath);
            ct.ThrowIfCancellationRequested();
        }
    }

    private static async Task<(byte[] Data, int Length, string Url)?> FetchAndVerifyInMemoryAsync(
        string url,
        DownloadItem item,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            int hdrTimeoutSec = item.ExpectedSize < 256 * 1024 ? 6 : 10;
            var bulkClients = HttpClientFactory.GetOrderedClients(url, bulk: true);
            HttpResponseMessage? resp = null;
            for (int ci = 0; ci < bulkClients.Length; ci++)
            {
                try
                {
                    using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    hdrCts.CancelAfter(TimeSpan.FromSeconds(hdrTimeoutSec));
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    resp = await bulkClients[ci].SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                    break;
                }
                catch when (!ct.IsCancellationRequested && ci < bulkClients.Length - 1)
                {
                }
            }
            if (resp == null)
            {
                RecordHostFailure(url);
                return null;
            }
            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    RecordHostFailure(url);
                    return null;
                }

                int initialCap = item.ExpectedSize > 0 ? (int)item.ExpectedSize : 65536;
                using var ms = new MemoryStream(initialCap);
                await using var net = await resp.Content.ReadAsStreamAsync(ct);
                var buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                try
                {
                    // Per-read inactivity timeout ONLY (8s with 0 bytes = dead; actively streaming files NEVER get killed!)
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(TimeSpan.FromSeconds(8));
                        int read = await net.ReadAsync(buf.AsMemory(0, StreamBufferSize), readCts.Token);
                        if (read <= 0) break;
                        ms.Write(buf, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                sw.Stop();
                var rawBuf = ms.GetBuffer();
                int len = (int)ms.Length;

                if (!VerifyBytesInMemory(rawBuf, len, item.ExpectedSha1, item.ExpectedSha512, item.ExpectedSize))
                {
                    RecordHostFailure(url);
                    return null;
                }

                RecordHostSuccess(url, len, sw.Elapsed.TotalSeconds);
                if (rawBuf.Length == len)
                    return (rawBuf, len, url);
                var exact = new byte[len];
                Buffer.BlockCopy(rawBuf, 0, exact, 0, len);
                return (exact, len, url);
            }
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                RecordHostFailure(url);
            return null;
        }
    }

    private sealed record RaceProbeWin(string WinningUrl, long TotalLength, byte[] FirstChunk);

    private static async Task<bool> TryRaceAndChunkedDownloadAsync(
        IReadOnlyList<string> urls,
        string partPath,
        long knownSize,
        long chunkThreshold,
        int maxSegments,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        if (knownSize > 0 && knownSize < chunkThreshold)
            return false;

        var probeCandidates = urls.Take(4).ToList();
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var probeTasks = probeCandidates.Select(u => ProbeRangeRaceAsync(u, chunkThreshold, raceCts.Token)).ToList();

        RaceProbeWin? winner = null;
        while (probeTasks.Count > 0)
        {
            var finished = await Task.WhenAny(probeTasks);
            probeTasks.Remove(finished);
            var res = await finished;
            if (res != null)
            {
                winner = res;
                raceCts.Cancel();
                break;
            }
        }

        if (winner == null || winner.TotalLength < chunkThreshold)
            return false;

        long contentLength = winner.TotalLength;
        string primaryUrl = winner.WinningUrl;
        var orderedMirrors = new List<string> { primaryUrl };
        foreach (var u in urls)
        {
            if (!orderedMirrors.Contains(u, StringComparer.OrdinalIgnoreCase))
                orderedMirrors.Add(u);
        }

        try
        {
            using var fileHandle = File.OpenHandle(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous,
                preallocationSize: contentLength);

            long firstLen = Math.Min(winner.FirstChunk.Length, contentLength);
            await RandomAccess.WriteAsync(fileHandle, winner.FirstChunk.AsMemory(0, (int)firstLen), 0, ct);
            onBytesReceived?.Invoke(firstLen);

            if (firstLen >= contentLength)
                return true;

            long remaining = contentLength - firstLen;
            int segCount = (int)Math.Clamp(remaining / (256 * 1024), 4, maxSegments);
            long segSize = remaining / segCount;

            // Stripe segments across top 3 mirrors when standalone multi-source racing is active (aggregates multiple CDN pipes!)
            int stripeMirrorCount = maxSegments >= 8 ? Math.Min(3, orderedMirrors.Count) : 1;
            bool useDualPath = HttpClientFactory.HasActiveSystemProxy && maxSegments >= 8;

            using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = new List<Task>(segCount);

            for (int i = 0; i < segCount; i++)
            {
                int segIdx = i;
                long start = firstLen + i * segSize;
                long end = (i == segCount - 1) ? (contentLength - 1) : (start + segSize - 1);

                tasks.Add(Task.Run(async () =>
                {
                    Exception? segErr = null;
                    var attempts = new List<(string Url, HttpClient Client)>();
                    var segPrimaryUrl = orderedMirrors[segIdx % stripeMirrorCount];
                    var primaryClients = HttpClientFactory.GetOrderedClients(segPrimaryUrl, bulk: true);
                    var primaryClient = (useDualPath && !HttpClientFactory.IsChinaDomesticHost(segPrimaryUrl) && segIdx % 3 == 2)
                        ? HttpClientFactory.DirectBulkDownloadClient
                        : primaryClients[0];
                    attempts.Add((segPrimaryUrl, primaryClient));
                    foreach (var altClient in primaryClients)
                    {
                        if (!ReferenceEquals(altClient, primaryClient))
                            attempts.Add((segPrimaryUrl, altClient));
                    }
                    foreach (var altUrl in orderedMirrors)
                    {
                        if (string.Equals(altUrl, segPrimaryUrl, StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var bc in HttpClientFactory.GetOrderedClients(altUrl, bulk: true))
                            attempts.Add((altUrl, bc));
                    }
                    attempts.Add((primaryUrl, HttpClientFactory.GetOrderedClients(primaryUrl, bulk: true)[0]));

                    for (int attemptIdx = 0; attemptIdx < attempts.Count; attemptIdx++)
                    {
                        var (attemptUrl, segClient) = attempts[attemptIdx];
                        long writeOffset = start;
                        var segSw = Stopwatch.StartNew();
                        try
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, attemptUrl);
                            req.Headers.Range = new RangeHeaderValue(start, end);
                            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                            hdrCts.CancelAfter(TimeSpan.FromSeconds(7));
                            using var resp = await segClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                            if (resp.StatusCode != HttpStatusCode.PartialContent)
                                throw new IOException($"HTTP {(int)resp.StatusCode}");

                            await using var netStream = await resp.Content.ReadAsStreamAsync(segCts.Token);
                            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                            bool hasNextAttempt = attemptIdx < attempts.Count - 1;
                            try
                            {
                                while (true)
                                {
                                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                                    readCts.CancelAfter(TimeSpan.FromSeconds(8));
                                    int read = await netStream.ReadAsync(buffer.AsMemory(0, StreamBufferSize), readCts.Token);
                                    if (read <= 0) break;
                                    await RandomAccess.WriteAsync(fileHandle, buffer.AsMemory(0, read), writeOffset, segCts.Token);
                                    writeOffset += read;
                                    onBytesReceived?.Invoke(read);

                                    // Kill slow tail segments dripping < 120 KB/s after 2.5s so fast backup mirror finishes immediately!
                                    if (hasNextAttempt && segSw.Elapsed.TotalSeconds >= 2.5)
                                    {
                                        double segRate = (writeOffset - start) / segSw.Elapsed.TotalSeconds;
                                        if (segRate < 120 * 1024)
                                            throw new IOException($"Slow segment ({segRate / 1024.0:F0} KB/s), switching mirror");
                                    }
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(buffer);
                            }

                            long expectedSegLen = end - start + 1;
                            if (writeOffset - start < expectedSegLen)
                                throw new IOException($"Incomplete segment ({writeOffset - start}/{expectedSegLen})");

                            segSw.Stop();
                            RecordHostSuccess(attemptUrl, expectedSegLen, segSw.Elapsed.TotalSeconds);
                            return;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            RecordHostFailure(attemptUrl);
                            segErr = ex;
                        }
                    }

                    segCts.Cancel();
                    throw segErr ?? new IOException("Segment download failed");
                }, segCts.Token));
            }

            await Task.WhenAll(tasks);
            return true;
        }
        catch
        {
            TryDeleteQuietly(partPath);
            if (ct.IsCancellationRequested) throw;
            return false;
        }
    }

    private static async Task<RaceProbeWin?> ProbeRangeRaceAsync(string url, long chunkThreshold, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var bulkClients = HttpClientFactory.GetOrderedClients(url, bulk: true);
            HttpResponseMessage? resp = null;
            for (int ci = 0; ci < bulkClients.Length; ci++)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(5));
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Range = new RangeHeaderValue(0, RaceProbeBytes - 1);
                    resp = await bulkClients[ci].SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    break;
                }
                catch when (!ct.IsCancellationRequested && ci < bulkClients.Length - 1)
                {
                }
            }
            if (resp == null) return null;
            using var readAllCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readAllCts.CancelAfter(TimeSpan.FromSeconds(6));
            using (resp)
            {
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    return null;

                long? totalLen = resp.Content.Headers.ContentRange?.Length;
                if (totalLen is not long len || len < chunkThreshold)
                    return null;

                var data = await resp.Content.ReadAsByteArrayAsync(readAllCts.Token);
                sw.Stop();
                if (data.Length == 0)
                    return null;

                RecordHostSuccess(url, data.Length, sw.Elapsed.TotalSeconds);
                return new RaceProbeWin(url, len, data);
            }
        }
        catch
        {
            if (!ct.IsCancellationRequested)
                RecordHostFailure(url);
            return null;
        }
    }

    private static async Task StreamLargeFileToDiskAsync(
        string url,
        string partPath,
        long abortIfSlowerThanBytesPerSec,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        var bulkClients = HttpClientFactory.GetOrderedClients(url, bulk: true);
        HttpResponseMessage? resp = null;
        Exception? lastErr = null;
        for (int ci = 0; ci < bulkClients.Length; ci++)
        {
            try
            {
                using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hdrCts.CancelAfter(TimeSpan.FromSeconds(10));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                resp = await bulkClients[ci].SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                break;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ci < bulkClients.Length - 1)
            {
                lastErr = ex;
            }
        }
        if (resp == null)
            throw lastErr ?? new IOException($"无法连接下载源: {url}");
        using (resp)
        {
            resp.EnsureSuccessStatusCode();

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            var speedSw = Stopwatch.StartNew();
            long streamTotal = 0;
            try
            {
                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    readCts.CancelAfter(TimeSpan.FromSeconds(10));
                    int read = await netStream.ReadAsync(buffer.AsMemory(0, StreamBufferSize), readCts.Token);
                    if (read <= 0) break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    streamTotal += read;
                    onBytesReceived?.Invoke(read);

                    // Kick off throttled slow mirror nodes after 3s so the backup fast mirror takes over immediately!
                    if (abortIfSlowerThanBytesPerSec > 0 && speedSw.Elapsed.TotalSeconds >= 3.0)
                    {
                        double curRate = streamTotal / speedSw.Elapsed.TotalSeconds;
                        if (curRate < abortIfSlowerThanBytesPerSec)
                            throw new IOException($"Slow mirror node ({curRate / 1024.0:F0} KB/s), switching mirror");
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private static void CleanupBatchArtifacts(ConcurrentBag<string> createdFiles, ConcurrentBag<string> touchedPartFiles)
    {
        var candidateDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in touchedPartFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            TryDeleteQuietly(part);
            var dir = Path.GetDirectoryName(part);
            if (!string.IsNullOrEmpty(dir)) candidateDirs.Add(dir);
        }

        foreach (var file in createdFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            TryDeleteQuietly(file);
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) candidateDirs.Add(dir);
        }

        foreach (var dir in candidateDirs.OrderByDescending(d => d.Length))
        {
            try
            {
                var name = Path.GetFileName(dir);
                if (string.Equals(name, ".minecraft", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "versions", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "libraries", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "assets", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "objects", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "mods", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir, recursive: false);
            }
            catch { }
        }
    }

    public static void TryDeleteDirectoryQuietly(string? dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return;
        try
        {
            if (Directory.Exists(dirPath))
                Directory.Delete(dirPath, recursive: true);
        }
        catch { }
    }

    public static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
