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
    private const long ChunkedThresholdBytes = 1024 * 1024; // 1 MB
    private const int ChunkSegmentCount = 16;
    private const int RaceProbeBytes = 65536; // 64 KB dual-source speed race probe
    private const int StreamBufferSize = 65536; // 64 KB

    private sealed class HostSpeedStats
    {
        public double EwmaBytesPerSec = 512 * 1024; // Initial neutral 512 KB/s prior
        public int Samples;
        public double FailurePenalty;
        public readonly object Gate = new();

        public double EffectiveScore
        {
            get
            {
                lock (Gate)
                    return EwmaBytesPerSec / (1.0 + FailurePenalty * 3.0);
            }
        }

        public void RecordSuccess(long bytes, double elapsedSec)
        {
            if (bytes <= 0 || elapsedSec <= 0.001) return;
            double speed = bytes / elapsedSec;
            lock (Gate)
            {
                EwmaBytesPerSec = Samples == 0 ? speed : (EwmaBytesPerSec * 0.65 + speed * 0.35);
                Samples++;
                FailurePenalty = Math.Max(0, FailurePenalty * 0.6 - 0.1);
            }
        }

        public void RecordFailure()
        {
            lock (Gate)
            {
                FailurePenalty = Math.Min(10.0, FailurePenalty + 1.5);
                EwmaBytesPerSec *= 0.7;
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
        var stats = HostStats.GetOrAdd(GetHostKey(url), _ => new HostSpeedStats());
        stats.RecordSuccess(bytes, elapsedSec);
    }

    private static void RecordHostFailure(string url)
    {
        var stats = HostStats.GetOrAdd(GetHostKey(url), _ => new HostSpeedStats());
        stats.RecordFailure();
    }

    /// <summary>
    /// Dynamically orders candidate URLs using live EWMA throughput so whichever mirror/CDN is
    /// genuinely fastest on the user's current network handles the bulk of files automatically.
    /// </summary>
    private static List<string> OrderCandidatesByLiveSpeed(IReadOnlyList<string> rawUrls, int batchIndex)
    {
        var distinct = rawUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count <= 1) return distinct;

        // First 8 files in a batch explore both primary & secondary mirrors evenly to measure live speed!
        if (batchIndex >= 0 && batchIndex < 8)
        {
            if (batchIndex % 2 == 1)
            {
                (distinct[0], distinct[1]) = (distinct[1], distinct[0]);
            }
            return distinct;
        }

        // Periodic 5% exploration so we recover immediately if a previously slow host becomes fast
        bool hasBothSamples = distinct.Take(2).All(u => HostStats.TryGetValue(GetHostKey(u), out var s) && s.Samples > 0);
        if (!hasBothSamples)
            return distinct;

        var ordered = distinct
            .OrderByDescending(u => HostStats.TryGetValue(GetHostKey(u), out var s) ? s.EffectiveScore : 512 * 1024)
            .ToList();

        if (batchIndex > 0 && batchIndex % 20 == 0 && ordered.Count >= 2)
            (ordered[0], ordered[1]) = (ordered[1], ordered[0]);

        return ordered;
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

        // Largest-first scheduling eliminates the "99% long-tail" wait on client.jar & big sound files!
        var scheduledItems = items
            .OrderByDescending(i => i.ExpectedSize)
            .Select((item, idx) => (Item: item, Index: idx))
            .ToList();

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

        ReportNow($"准备高速下载 ({totalFiles} 个文件，{clampedConcurrency} 并发)...", force: true);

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
                    entry.Index,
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
        return DownloadSingleInternalAsync(item, enableChunked, batchIndex: -1, onBytesReceived, null, null, ct);
    }

    private static async Task DownloadSingleInternalAsync(
        DownloadItem item,
        bool enableChunked,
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

        var parentDir = Path.GetDirectoryName(item.DestinationPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        var partPath = item.DestinationPath + ".aether.part";
        touchedPartTracker?.Add(partPath);
        Exception? lastException = null;

        try
        {
            var urls = OrderCandidatesByLiveSpeed(item.CandidateUrls, batchIndex);
            if (urls.Count == 0)
                throw new InvalidOperationException($"下载项 {item.DisplayName} 缺少有效 URL");

            // Large files (>= 1 MB): race top 2 mirrors simultaneously for 64 KB, then pull 16 parallel chunks from the winner!
            if (enableChunked && (item.ExpectedSize <= 0 || item.ExpectedSize >= ChunkedThresholdBytes))
            {
                ct.ThrowIfCancellationRequested();
                TryDeleteQuietly(partPath);
                bool chunkedOk = await TryRaceAndChunkedDownloadAsync(urls, partPath, item.ExpectedSize, onBytesReceived, ct);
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

            // Fast cross-mirror failover: pass 1 tries each mirror once; pass 2 retries only if all mirrors failed
            for (int pass = 1; pass <= 2; pass++)
            {
                var passUrls = pass == 1 ? urls : OrderCandidatesByLiveSpeed(item.CandidateUrls, -1);
                foreach (var url in passUrls)
                {
                    ct.ThrowIfCancellationRequested();
                    var sw = Stopwatch.StartNew();
                    long fileBytes = 0;
                    try
                    {
                        await StreamDownloadCleanAsync(
                            url,
                            partPath,
                            item.ExpectedSize,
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
                    await Task.Delay(180, ct);
            }

            throw new HttpRequestException($"下载失败 [{item.DisplayName}]: {lastException?.Message}", lastException);
        }
        catch
        {
            // ALWAYS clean up temporary .aether.part files on cancellation or failure!
            TryDeleteQuietly(partPath);
            throw;
        }
    }

    private sealed record RaceProbeWin(string WinningUrl, long TotalLength, byte[] FirstChunk);

    /// <summary>
    /// Races up to 2 candidate mirrors concurrently with a 64 KB Range GET; whichever mirror
    /// returns 206 PartialContent fastest immediately wins and drives 16 parallel segments,
    /// with automatic cross-mirror segment healing if any individual segment stalls.
    /// </summary>
    private static async Task<bool> TryRaceAndChunkedDownloadAsync(
        IReadOnlyList<string> urls,
        string partPath,
        long knownSize,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        if (knownSize > 0 && knownSize < ChunkedThresholdBytes)
            return false;

        var probeCandidates = urls.Take(2).ToList();
        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var probeTasks = probeCandidates.Select(u => ProbeRangeRaceAsync(u, raceCts.Token)).ToList();

        RaceProbeWin? winner = null;
        while (probeTasks.Count > 0)
        {
            var finished = await Task.WhenAny(probeTasks);
            probeTasks.Remove(finished);
            var res = await finished;
            if (res != null)
            {
                winner = res;
                raceCts.Cancel(); // Cancel slower loser immediately
                break;
            }
        }

        if (winner == null || winner.TotalLength < ChunkedThresholdBytes)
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

            // Persist the 64 KB already downloaded during the race probe!
            long firstLen = Math.Min(winner.FirstChunk.Length, contentLength);
            await RandomAccess.WriteAsync(fileHandle, winner.FirstChunk.AsMemory(0, (int)firstLen), 0, ct);
            onBytesReceived?.Invoke(firstLen);

            if (firstLen >= contentLength)
                return true;

            long remaining = contentLength - firstLen;
            int segCount = (int)Math.Clamp(remaining / (256 * 1024), 4, ChunkSegmentCount);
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
                            hdrCts.CancelAfter(TimeSpan.FromSeconds(8));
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
                                    readCts.CancelAfter(TimeSpan.FromSeconds(9));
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

    private static async Task<RaceProbeWin?> ProbeRangeRaceAsync(string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, RaceProbeBytes - 1);
            using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (resp.StatusCode != HttpStatusCode.PartialContent)
                return null;

            long? totalLen = resp.Content.Headers.ContentRange?.Length;
            if (totalLen is not long len || len < ChunkedThresholdBytes)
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

    private static async Task StreamDownloadCleanAsync(
        string url,
        string partPath,
        long expectedSize,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        bool isSmall = expectedSize > 0 && expectedSize < 512 * 1024;
        int headerTimeoutSec = isSmall ? 6 : 10;
        int readTimeoutSec = isSmall ? 8 : 12;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hdrCts.CancelAfter(TimeSpan.FromSeconds(headerTimeoutSec));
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
                readCts.CancelAfter(TimeSpan.FromSeconds(readTimeoutSec));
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

        // Prune empty leaf directories (deepest first), never touching root .minecraft/assets/libraries/versions folders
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
