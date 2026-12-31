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
    private const long InMemoryMaxBytes = 4 * 1024 * 1024;          // <= 4 MB: stream in RAM + instant SHA1 + 1 single atomic write (kills Defender 3x-scan!)
    private const long SingleChunkThresholdBytes = 2 * 1024 * 1024; // Single big file download (Java/Modpack): >= 2 MB -> 12-segment raced chunks
    private const long BatchChunkThresholdBytes = 8 * 1024 * 1024;  // Inside 64-file batch: only >= 8 MB (e.g. client.jar) chunks -> prevents socket explosion!
    private const int SingleChunkSegments = 12;
    private const int BatchChunkSegments = 8;
    private const int RaceProbeBytes = 65536; // 64 KB
    private const int StreamBufferSize = 65536; // 64 KB

    private sealed class HostSpeedStats
    {
        public double EwmaBytesPerSec = 1024 * 1024; // 1 MB/s neutral prior
        public int Samples;
        public double FailurePenalty;
        public readonly object Gate = new();

        public double EffectiveWeight
        {
            get
            {
                lock (Gate)
                    return Math.Max(16_384, EwmaBytesPerSec / (1.0 + FailurePenalty * 4.0));
            }
        }

        public void RecordSuccess(long bytes, double elapsedSec)
        {
            if (bytes <= 0 || elapsedSec <= 0.001) return;
            double speed = Math.Min(bytes / elapsedSec, 80 * 1024 * 1024);
            lock (Gate)
            {
                EwmaBytesPerSec = Samples == 0 ? speed : (EwmaBytesPerSec * 0.72 + speed * 0.28);
                Samples++;
                FailurePenalty = Math.Max(0, FailurePenalty * 0.65 - 0.12);
            }
        }

        public void RecordFailure()
        {
            lock (Gate)
            {
                FailurePenalty = Math.Min(12.0, FailurePenalty + 1.4);
                EwmaBytesPerSec *= 0.75;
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

    /// <summary>
    /// PCL2-style multi-source weighted distribution:
    /// Uses BOTH mirrors simultaneously proportional to their real-time throughput (aggregating bandwidth!),
    /// while automatically shifting 95%+ traffic away from any dead/throttled source.
    /// </summary>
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

        // First 12 items alternate evenly to collect fresh real-time speed samples on both sources
        if (batchIndex < 12)
        {
            if (batchIndex % 2 == 1)
                (distinct[0], distinct[1]) = (distinct[1], distinct[0]);
            return distinct;
        }

        // Aggregate BOTH sources simultaneously proportional to their live speed weights!
        var top2 = distinct.Take(2).ToList();
        double w0 = HostStats.TryGetValue(GetHostKey(top2[0]), out var s0) ? s0.EffectiveWeight : 1024 * 1024;
        double w1 = HostStats.TryGetValue(GetHostKey(top2[1]), out var s1) ? s1.EffectiveWeight : 1024 * 1024;

        // If one host is dramatically slower (< 20% of the fast host), keep 95% on the fast host (5% recovery probe)
        double total = w0 + w1;
        double p0 = w0 / total;
        if (p0 > 0.85) p0 = 0.95;
        else if (p0 < 0.15) p0 = 0.05;

        // Deterministic low-discrepancy split across batch items
        double slot = ((batchIndex * 0.61803398875) % 1.0);
        if (slot >= p0)
        {
            (distinct[0], distinct[1]) = (distinct[1], distinct[0]);
        }
        return distinct;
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
            var hex = Convert.ToHexString(hash);
            return string.Equals(hex, expectedSha512.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha1))
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            var hash = await SHA1.HashDataAsync(fs, ct);
            var hex = Convert.ToHexString(hash);
            return string.Equals(hex, expectedSha1.Trim(), StringComparison.OrdinalIgnoreCase);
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

        // Pre-create all unique parent directories ONCE up-front (avoids thousands of redundant NTFS checks!)
        var uniqueDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var d = Path.GetDirectoryName(item.DestinationPath);
            if (!string.IsNullOrEmpty(d)) uniqueDirs.Add(d);
        }
        foreach (var d in uniqueDirs)
            Directory.CreateDirectory(d);

        // Largest-first scheduling eliminates the "99% long-tail" wait on client.jar & large music files!
        var scheduledItems = items
            .OrderByDescending(i => i.ExpectedSize)
            .Select((item, idx) => (Item: item, Index: idx))
            .ToList();

        // Scale concurrency cleanly across dual sources (up to 96 concurrent lightweight tasks for tiny assets)
        var clampedConcurrency = Math.Clamp(maxConcurrency, 1, 128);
        int totalFiles = scheduledItems.Count;
        int completedFiles = 0;
        long totalExpectedBytes = items.Sum(i => i.ExpectedSize > 0 ? i.ExpectedSize : 0);
        long downloadedBytes = 0;

        var createdFiles = new ConcurrentBag<string>();
        var touchedPartFiles = new ConcurrentBag<string>();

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
                    isInsideBatch: true,
                    batchIndex: entry.Index,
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
        return DownloadSingleInternalAsync(item, enableChunked, isInsideBatch: false, batchIndex: -1, onBytesReceived, null, null, ct);
    }

    private static async Task DownloadSingleInternalAsync(
        DownloadItem item,
        bool enableChunked,
        bool isInsideBatch,
        int batchIndex,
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

        // FAST PATH (PCL2 style): Files <= 4 MB stream directly into RAM, verify SHA1 in RAM,
        // kill stragglers via 2.5s hedged dual-source race, then write atomically ONCE to disk!
        if (item.ExpectedSize > 0 && item.ExpectedSize <= InMemoryMaxBytes)
        {
            if (!isInsideBatch)
            {
                var pDir = Path.GetDirectoryName(item.DestinationPath);
                if (!string.IsNullOrEmpty(pDir)) Directory.CreateDirectory(pDir);
            }

            await DownloadSmallFileHedgedInMemoryAsync(item, urls, onBytesReceived, createdFilesTracker, ct);
            return;
        }

        // LARGE FILE PATH (> 4 MB or unknown size, e.g. client.jar, Adoptium Java, Modpack archive)
        var parentDir = Path.GetDirectoryName(item.DestinationPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var partPath = item.DestinationPath + ".aether.part";
        touchedPartTracker?.Add(partPath);
        Exception? lastException = null;

        try
        {
            long chunkThreshold = isInsideBatch ? BatchChunkThresholdBytes : SingleChunkThresholdBytes;
            int chunkSegments = isInsideBatch ? BatchChunkSegments : SingleChunkSegments;

            if (enableChunked && (item.ExpectedSize <= 0 || item.ExpectedSize >= chunkThreshold))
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

            // Streaming fallback for large files (pass 1 tries all sources once; pass 2 retries if all failed)
            for (int pass = 1; pass <= 2; pass++)
            {
                var passUrls = pass == 1 ? urls : SelectWeightedCandidateOrder(item.CandidateUrls, -1);
                foreach (var url in passUrls)
                {
                    ct.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    long fileBytes = 0;
                    try
                    {
                        await StreamLargeFileToDiskAsync(
                            url,
                            partPath,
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
                        lastException = ex;
                        TryDeleteQuietly(partPath);
                    }
                }

                if (pass < 2)
                    await Task.Delay(150, ct);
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
    /// Downloads a small/medium file (&lt;= 4 MB) directly into memory with on-the-fly SHA1 verification,
    /// firing a hedged request to the alternate mirror if the primary takes longer than the hedge budget (2.2s–4.5s).
    /// Eliminates 99% of straggler stalls and eliminates Defender 3x temp-file scans!
    /// </summary>
    private static async Task DownloadSmallFileHedgedInMemoryAsync(
        DownloadItem item,
        IReadOnlyList<string> urls,
        Action<long>? onBytesReceived,
        ConcurrentBag<string>? createdFilesTracker,
        CancellationToken ct)
    {
        Exception? lastErr = null;
        int hedgeDelayMs = item.ExpectedSize < 512 * 1024 ? 2200 : 4200;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            string primary = attempt == 0 ? urls[0] : (urls.Count > 1 ? urls[1] : urls[0]);
            string? backup = urls.Count > 1 ? (attempt == 0 ? urls[1] : urls[0]) : null;

            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var primaryTask = FetchAndVerifyInMemoryAsync(primary, item, raceCts.Token);
            Task<(byte[] Data, int Length, string Url)?>? backupTask = null;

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
                        // Primary failed immediately -> try backup immediately!
                        backupTask = FetchAndVerifyInMemoryAsync(backup, item, raceCts.Token);
                        var bRes = await backupTask;
                        if (bRes != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, bRes.Value.Data, bRes.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                    }
                    else
                    {
                        // Primary is slow (straggler!) -> fire hedged backup request IN PARALLEL while keeping primary alive!
                        backupTask = FetchAndVerifyInMemoryAsync(backup, item, raceCts.Token);
                        var winnerTask = await Task.WhenAny(primaryTask, backupTask);
                        var wRes = await winnerTask;
                        if (wRes != null)
                        {
                            raceCts.Cancel();
                            await CommitVerifiedMemoryFileAsync(item.DestinationPath, wRes.Value.Data, wRes.Value.Length, onBytesReceived, createdFilesTracker, ct);
                            return;
                        }
                        // Winner failed -> await the other candidate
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

            if (attempt == 0)
                await Task.Delay(120, ct);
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
        // If canceled right at the commit boundary, clean up immediately!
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
            int hdrTimeoutSec = item.ExpectedSize < 512 * 1024 ? 5 : 8;
            int totalTimeoutSec = item.ExpectedSize < 512 * 1024 ? 8 : 14;

            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hdrCts.CancelAfter(TimeSpan.FromSeconds(hdrTimeoutSec));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                RecordHostFailure(url);
                return null;
            }

            using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bodyCts.CancelAfter(TimeSpan.FromSeconds(totalTimeoutSec));

            int initialCap = item.ExpectedSize > 0 ? (int)item.ExpectedSize : 65536;
            using var ms = new MemoryStream(initialCap);
            await using var net = await resp.Content.ReadAsStreamAsync(bodyCts.Token);
            var buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                while (true)
                {
                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(bodyCts.Token);
                    readCts.CancelAfter(TimeSpan.FromSeconds(5));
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
            // Copy exact-sized slice only if MemoryStream over-allocated significantly
            if (rawBuf.Length == len)
                return (rawBuf, len, url);
            var exact = new byte[len];
            Buffer.BlockCopy(rawBuf, 0, exact, 0, len);
            return (exact, len, url);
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

        var probeCandidates = urls.Take(2).ToList();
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
        string? backupUrl = urls.FirstOrDefault(u => !string.Equals(u, primaryUrl, StringComparison.OrdinalIgnoreCase));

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
            int segCount = (int)Math.Clamp(remaining / (512 * 1024), 4, maxSegments);
            long segSize = remaining / segCount;

            using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = new List<Task>(segCount);

            for (int i = 0; i < segCount; i++)
            {
                long start = firstLen + i * segSize;
                long end = (i == segCount - 1) ? (contentLength - 1) : (start + segSize - 1);

                tasks.Add(Task.Run(async () =>
                {
                    Exception? segErr = null;
                    string[] segUrls = backupUrl != null
                        ? [primaryUrl, backupUrl, primaryUrl]
                        : [primaryUrl, primaryUrl];

                    foreach (var attemptUrl in segUrls)
                    {
                        long writeOffset = start;
                        var segSw = Stopwatch.StartNew();
                        try
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, attemptUrl);
                            req.Headers.Range = new RangeHeaderValue(start, end);
                            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                            hdrCts.CancelAfter(TimeSpan.FromSeconds(7));
                            using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                            if (resp.StatusCode != HttpStatusCode.PartialContent)
                                throw new IOException($"HTTP {(int)resp.StatusCode}");

                            await using var netStream = await resp.Content.ReadAsStreamAsync(segCts.Token);
                            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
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
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, RaceProbeBytes - 1);
            using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (resp.StatusCode != HttpStatusCode.PartialContent)
                return null;

            long? totalLen = resp.Content.Headers.ContentRange?.Length;
            if (totalLen is not long len || len < chunkThreshold)
                return null;

            var data = await resp.Content.ReadAsByteArrayAsync(cts.Token);
            sw.Stop();
            if (data.Length == 0)
                return null;

            RecordHostSuccess(url, data.Length, sw.Elapsed.TotalSeconds);
            return new RaceProbeWin(url, len, data);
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
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hdrCts.CancelAfter(TimeSpan.FromSeconds(9));
        using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
        resp.EnsureSuccessStatusCode();

        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(10));
                int read = await netStream.ReadAsync(buffer.AsMemory(0, StreamBufferSize), readCts.Token);
                if (read <= 0) break;
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                onBytesReceived?.Invoke(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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
