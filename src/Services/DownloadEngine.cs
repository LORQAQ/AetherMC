using System.Buffers;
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
    private const long ChunkedThresholdBytes = 1024 * 1024; // 1 MB (accelerate big jars & mods too!)
    private const int ChunkSegmentCount = 12;
    private const int StreamBufferSize = 65536; // 64 KB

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
        CancellationToken ct = default)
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

        var clampedConcurrency = Math.Clamp(maxConcurrency, 1, 128);
        int totalFiles = items.Count;
        int completedFiles = 0;
        long totalExpectedBytes = items.Sum(i => i.ExpectedSize > 0 ? i.ExpectedSize : 0);
        long downloadedBytes = 0;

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
                if (!force && nowMs - lastSampleMs < 120)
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

        await Parallel.ForEachAsync(items, options, async (item, token) =>
        {
            await DownloadSingleAsync(
                item,
                enableChunked,
                bytesDelta =>
                {
                    Interlocked.Add(ref downloadedBytes, bytesDelta);
                    ReportNow($"正在下载: {item.DisplayName}");
                },
                token);

            Interlocked.Increment(ref completedFiles);
            ReportNow($"已完成: {item.DisplayName}");
        });

        ReportNow("下载与完整性校验全部完成", force: true);
    }

    public async Task DownloadSingleAsync(
        DownloadItem item,
        bool enableChunked = true,
        Action<long>? onBytesReceived = null,
        CancellationToken ct = default)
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
        Exception? lastException = null;

        try
        {
            var urls = item.CandidateUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();
            if (urls.Count == 0)
                throw new InvalidOperationException($"下载项 {item.DisplayName} 缺少有效 URL");

            foreach (var url in urls)
            {
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        bool usedChunked = false;
                        // Only use chunked download when no resumable partial file exists yet
                        if (enableChunked && !File.Exists(partPath))
                        {
                            usedChunked = await TryChunkedDownloadAsync(url, partPath, item.ExpectedSize, onBytesReceived, ct);
                        }

                        if (!usedChunked)
                        {
                            await StreamDownloadWithResumeAsync(url, partPath, onBytesReceived, ct);
                        }

                        if (!await VerifyFileAsync(partPath, item.ExpectedSha1, item.ExpectedSha512, item.ExpectedSize, ct))
                        {
                            TryDeleteQuietly(partPath);
                            throw new IOException($"文件校验失败 (SHA/Size 不匹配): {item.DisplayName}");
                        }

                        File.Move(partPath, item.DestinationPath, overwrite: true);
                        return;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        lastException = ex;
                        if (attempt < 2)
                            await Task.Delay(250 * attempt, ct);
                        else
                            TryDeleteQuietly(partPath);
                    }
                }
            }

            throw new HttpRequestException($"下载失败 [{item.DisplayName}]: {lastException?.Message}", lastException);
        }
        catch
        {
            // Keep resumable .part only if canceled mid-large-file; delete on hard failure
            if (!ct.IsCancellationRequested)
                TryDeleteQuietly(partPath);
            throw;
        }
    }

    private static async Task<bool> TryChunkedDownloadAsync(
        string url,
        string partPath,
        long knownSize,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        if (knownSize > 0 && knownSize < ChunkedThresholdBytes)
            return false;

        long contentLength = knownSize;
        bool supportsRange = false;

        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
            using var headCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var headResp = await HttpClientFactory.Client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, headCts.Token);
            if (headResp.IsSuccessStatusCode)
            {
                if (headResp.Content.Headers.ContentLength is long len && len > 0)
                    contentLength = len;

                supportsRange = headResp.Headers.AcceptRanges.Any(r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));
            }
        }
        catch { }

        // Some CDNs omit Accept-Ranges on HEAD or reject HEAD: probe with 1-byte Range GET
        if (!supportsRange)
        {
            try
            {
                using var probeReq = new HttpRequestMessage(HttpMethod.Get, url);
                probeReq.Headers.Range = new RangeHeaderValue(0, 0);
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromSeconds(8));
                using var probeResp = await HttpClientFactory.Client.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, probeCts.Token);
                if (probeResp.StatusCode == HttpStatusCode.PartialContent &&
                    probeResp.Content.Headers.ContentRange?.Length is long totalLen && totalLen > 0)
                {
                    supportsRange = true;
                    contentLength = totalLen;
                }
            }
            catch { }
        }

        if (!supportsRange || contentLength < ChunkedThresholdBytes)
            return false;

        try
        {
            using var fileHandle = File.OpenHandle(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                FileOptions.Asynchronous,
                preallocationSize: contentLength);

            long segmentSize = contentLength / ChunkSegmentCount;
            using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var tasks = new List<Task>(ChunkSegmentCount);

            for (int i = 0; i < ChunkSegmentCount; i++)
            {
                long start = i * segmentSize;
                long end = (i == ChunkSegmentCount - 1) ? (contentLength - 1) : (start + segmentSize - 1);

                tasks.Add(Task.Run(async () =>
                {
                    Exception? segErr = null;
                    for (int segTry = 0; segTry < 2; segTry++)
                    {
                        long writeOffset = start;
                        try
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, url);
                            req.Headers.Range = new RangeHeaderValue(start, end);
                            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                            hdrCts.CancelAfter(TimeSpan.FromSeconds(10));
                            using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);
                            if (resp.StatusCode != HttpStatusCode.PartialContent)
                                throw new IOException($"Server ignored Range header (HTTP {(int)resp.StatusCode})");

                            await using var netStream = await resp.Content.ReadAsStreamAsync(segCts.Token);
                            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                            try
                            {
                                while (true)
                                {
                                    using var readCts = CancellationTokenSource.CreateLinkedTokenSource(segCts.Token);
                                    readCts.CancelAfter(TimeSpan.FromSeconds(12));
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

                            return;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            segErr = ex;
                            if (segTry == 0)
                                await Task.Delay(150, segCts.Token);
                        }
                    }

                    segCts.Cancel();
                    throw segErr ?? new IOException("Segment download failed");
                }, segCts.Token));
            }

            await Task.WhenAll(tasks);
            return true;
        }
        catch when (!ct.IsCancellationRequested)
        {
            TryDeleteQuietly(partPath);
            return false;
        }
    }

    private static async Task StreamDownloadWithResumeAsync(
        string url,
        string partPath,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        long existingLen = 0;
        if (File.Exists(partPath))
        {
            existingLen = new FileInfo(partPath).Length;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingLen > 0)
            req.Headers.Range = new RangeHeaderValue(existingLen, null);

        using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        hdrCts.CancelAfter(TimeSpan.FromSeconds(12));
        using var resp = await HttpClientFactory.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, hdrCts.Token);

        // If range was not satisfiable (416) or server ignored Range (200), restart clean
        FileMode mode;
        if (existingLen > 0 && resp.StatusCode == HttpStatusCode.PartialContent)
        {
            mode = FileMode.Append;
            onBytesReceived?.Invoke(existingLen);
        }
        else if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDeleteQuietly(partPath);
            using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
            using var retryHdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            retryHdrCts.CancelAfter(TimeSpan.FromSeconds(12));
            using var retryResp = await HttpClientFactory.Client.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, retryHdrCts.Token);
            retryResp.EnsureSuccessStatusCode();
            await CopyStreamToFileAsync(retryResp, partPath, FileMode.Create, onBytesReceived, ct);
            return;
        }
        else
        {
            resp.EnsureSuccessStatusCode();
            mode = FileMode.Create;
        }

        await CopyStreamToFileAsync(resp, partPath, mode, onBytesReceived, ct);
    }

    private static async Task CopyStreamToFileAsync(
        HttpResponseMessage resp,
        string partPath,
        FileMode mode,
        Action<long>? onBytesReceived,
        CancellationToken ct)
    {
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fs = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, StreamBufferSize, useAsync: true);

        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            while (true)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readCts.CancelAfter(TimeSpan.FromSeconds(12));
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

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
