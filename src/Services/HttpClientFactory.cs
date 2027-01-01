using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace AetherMC.Services;

public static class HttpClientFactory
{
    private static readonly ConcurrentDictionary<string, (IPAddress[] Ips, DateTimeOffset CachedAt)> DnsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, IPAddress> PreferredHostIp = new(StringComparer.OrdinalIgnoreCase);

    private static Socket CreateTunedSocket(AddressFamily family, bool isBulk)
    {
        var sock = new Socket(family, SocketType.Stream, ProtocolType.Tcp)
        {
            NoDelay = true
        };
        if (isBulk)
            sock.ReceiveBufferSize = 262144;
        return sock;
    }

    /// <summary>
    /// RFC 8305 Happy Eyeballs Multi-IP TCP Racer:
    /// Starts TCP connect to the previously proven fastest IP (or first IPv4) immediately;
    /// if it stalls > 200ms (e.g. a dead/blackholed China CDN edge IP or broken IPv6 route),
    /// races up to 3 backup IPs in parallel and caches the fastest responder.
    /// </summary>
    private static async ValueTask<Stream> ConnectHappyEyeballsAsync(SocketsHttpConnectionContext ctx, bool isBulk, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var port = ctx.DnsEndPoint.Port;

        if (IPAddress.TryParse(host, out var literalIp))
        {
            var s = CreateTunedSocket(literalIp.AddressFamily, isBulk);
            try
            {
                await s.ConnectAsync(literalIp, port, ct);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        IPAddress[] ips;
        if (DnsCache.TryGetValue(host, out var cached) && DateTimeOffset.UtcNow - cached.CachedAt < TimeSpan.FromSeconds(60))
        {
            ips = cached.Ips;
        }
        else
        {
            ips = await Dns.GetHostAddressesAsync(host, ct);
            if (ips.Length == 0)
                throw new SocketException((int)SocketError.HostNotFound);
            DnsCache[host] = (ips, DateTimeOffset.UtcNow);
        }

        // Order: cached fastest IP first -> IPv4 -> IPv6 (avoids broken IPv6 routes & dead CDN edge IPs!)
        var ordered = new List<IPAddress>(ips.Length);
        if (PreferredHostIp.TryGetValue(host, out var bestIp) && ips.Contains(bestIp))
            ordered.Add(bestIp);
        foreach (var ip in ips)
            if (ip.AddressFamily == AddressFamily.InterNetwork && !ordered.Contains(ip))
                ordered.Add(ip);
        foreach (var ip in ips)
            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !ordered.Contains(ip))
                ordered.Add(ip);

        if (ordered.Count == 1)
        {
            var s = CreateTunedSocket(ordered[0].AddressFamily, isBulk);
            try
            {
                await s.ConnectAsync(ordered[0], port, ct);
                return new NetworkStream(s, ownsSocket: true);
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int winnerClaimed = 0;

        Task<(Socket? Sock, IPAddress Ip, Exception? Err)> StartAttempt(IPAddress ip) =>
            Task.Run(async () =>
            {
                if (raceCts.IsCancellationRequested)
                    return ((Socket?)null, ip, (Exception?)null);
                var sock = CreateTunedSocket(ip.AddressFamily, isBulk);
                try
                {
                    await sock.ConnectAsync(ip, port, raceCts.Token);
                    if (Interlocked.CompareExchange(ref winnerClaimed, 1, 0) == 0)
                        return ((Socket?)sock, ip, (Exception?)null);
                    sock.Dispose();
                    return ((Socket?)null, ip, (Exception?)null);
                }
                catch (Exception ex)
                {
                    sock.Dispose();
                    return ((Socket?)null, ip, ex);
                }
            });

        var activeTasks = new List<Task<(Socket? Sock, IPAddress Ip, Exception? Err)>>(4)
        {
            StartAttempt(ordered[0])
        };

        var earlyDelay = Task.Delay(200, raceCts.Token);
        var early = await Task.WhenAny(activeTasks[0], earlyDelay);
        Socket? winner = null;
        IPAddress? winnerIp = null;
        Exception? lastEx = null;

        if (early == activeTasks[0])
        {
            var r0 = await activeTasks[0];
            activeTasks.RemoveAt(0);
            if (r0.Sock != null)
            {
                winner = r0.Sock;
                winnerIp = r0.Ip;
            }
            else
            {
                lastEx = r0.Err;
                for (int i = 1; i < Math.Min(ordered.Count, 4); i++)
                    activeTasks.Add(StartAttempt(ordered[i]));
            }
        }
        else
        {
            for (int i = 1; i < Math.Min(ordered.Count, 4); i++)
                activeTasks.Add(StartAttempt(ordered[i]));
        }

        while (winner == null && activeTasks.Count > 0)
        {
            var done = await Task.WhenAny(activeTasks);
            activeTasks.Remove(done);
            var res = await done;
            if (res.Sock != null)
            {
                winner = res.Sock;
                winnerIp = res.Ip;
                break;
            }
            lastEx = res.Err ?? lastEx;
        }

        try { raceCts.Cancel(); } catch { }

        if (winner != null && winnerIp != null)
        {
            PreferredHostIp[host] = winnerIp;
            return new NetworkStream(winner, ownsSocket: true);
        }

        PreferredHostIp.TryRemove(host, out _);
        throw lastEx ?? new SocketException((int)SocketError.TimedOut);
    }

    private static readonly Lazy<HttpClient> SharedClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 256,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectCallback = (ctx, ct) => ConnectHappyEyeballsAsync(ctx, isBulk: false, ct)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AetherMC/2.0.0 (Windows NT; Lightweight Minecraft Launcher)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    });

    private static HttpClient CreateBulkClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            AutomaticDecompression = DecompressionMethods.None,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 512,
            ConnectTimeout = TimeSpan.FromSeconds(7),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectCallback = (ctx, ct) => ConnectHappyEyeballsAsync(ctx, isBulk: true, ct)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AetherMC/2.0.0 (Windows NT; Lightweight Minecraft Launcher)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    }

    private static readonly Lazy<HttpClient> SharedBulkDownloadClient = new(() => CreateBulkClient(useProxy: true));
    private static readonly Lazy<HttpClient> SharedDirectBulkClient = new(() => CreateBulkClient(useProxy: false));

    private static readonly Lazy<HttpClient> SharedDirectApiClient = new(() =>
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 128,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectCallback = (ctx, ct) => ConnectHappyEyeballsAsync(ctx, isBulk: false, ct)
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("AetherMC/2.0.0 (Windows NT; Lightweight Minecraft Launcher)");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        return client;
    });

    public static HttpClient Client => SharedClient.Value;
    public static HttpClient DirectApiClient => SharedDirectApiClient.Value;
    public static HttpClient BulkDownloadClient => SharedBulkDownloadClient.Value;
    public static HttpClient DirectBulkDownloadClient => SharedDirectBulkClient.Value;

    public static bool HasActiveSystemProxy
    {
        get
        {
            try
            {
                var uri = new Uri("https://piston-data.mojang.com/");
                var proxy = HttpClient.DefaultProxy;
                if (proxy == null || proxy.IsBypassed(uri)) return false;
                var pUri = proxy.GetProxy(uri);
                return pUri != null && !string.Equals(pUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }

    private static readonly string[] ChinaDomesticHostSuffixes =
    [
        "bmclapi2.bangbang93.com",
        "mod.mcimirror.top",
        "mirrors.tuna.tsinghua.edu.cn",
        "mirror.nju.edu.cn",
        "maven.aliyun.com",
        "littleskin.cn",
        "skin.mualliance.ltd",
        "info.qtet.cn",
        "v1.hitokoto.cn",
        "dict.youdao.com",
        "fanyi.baidu.com",
        "gh-proxy.org",
        "gh.catmak.name",
        "ghproxy.vip",
        "gh.nxnow.top",
        "ghfile.geekertao.top",
        "wget.la",
        "gcore.jsdelivr.net",
        "testingcf.jsdelivr.net",
        "bangbang93.com",
        "mcimirror.top"
    ];

    public static bool IsChinaDomesticHost(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host;
        foreach (var suffix in ChinaDomesticHostSuffixes)
        {
            if (host.Equals(suffix, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static HttpClient[] GetOrderedClients(string? url, bool bulk = false)
    {
        var proxyClient = bulk ? BulkDownloadClient : Client;
        var directClient = bulk ? DirectBulkDownloadClient : DirectApiClient;

        if (!HasActiveSystemProxy)
            return [proxyClient];

        // Route known domestic China mirrors directly first (even under global VPN or stale system proxy),
        // with system proxy as fallback in case of a strict corporate/campus intranet proxy.
        return IsChinaDomesticHost(url)
            ? [directClient, proxyClient]
            : [proxyClient, directClient];
    }

    /// <summary>
    /// Resilient HTTP request sender: routes known domestic China endpoints directly first,
    /// and automatically falls back between System Proxy and Direct (UseProxy=false) so stale/dead proxies never break login or APIs.
    /// </summary>
    public static async Task<HttpResponseMessage> SendWithProxyFallbackAsync(
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
        CancellationToken ct = default,
        int timeoutSec = 15)
    {
        using var probeReq = requestFactory();
        var url = probeReq.RequestUri?.ToString();
        var clients = GetOrderedClients(url, bulk: false);

        Exception? lastEx = null;
        foreach (var hc in clients)
        {
            try
            {
                using var req = requestFactory();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                return await hc.SendAsync(req, completionOption, cts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
            }
        }

        throw lastEx ?? new HttpRequestException("网络请求失败");
    }

    /// <summary>
    /// Hedged multi-mirror API fetch: starts primary mirror immediately; if it fails fast (e.g. 403/timeout)
    /// or takes > 900ms, races the backup mirror in parallel so users never wait 15s on a blocked host.
    /// Routes domestic China mirrors directly and automatically falls back if a stale/broken system proxy blocks connections.
    /// </summary>
    public static async Task<string> GetStringWithFallbackAsync(IEnumerable<string> urls, CancellationToken ct = default, int perUrlTimeoutSec = 10, bool forceDirectOnly = false)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
            throw new ArgumentException("缺少有效的请求地址");

        Exception? firstPassEx = null;
        try
        {
            return await FetchUrlsRacedAsync(preferAlternateClient: false, forceDirectOnly, list, perUrlTimeoutSec, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            firstPassEx = ex;
        }

        // If a system proxy was active (or stale after VPN closed), retry once with inverted client order!
        if (!forceDirectOnly && HasActiveSystemProxy)
        {
            try
            {
                return await FetchUrlsRacedAsync(preferAlternateClient: true, forceDirectOnly: false, list, perUrlTimeoutSec, ct);
            }
            catch { }
        }

        throw new HttpRequestException($"所有镜像源均请求失败: {firstPassEx?.Message}", firstPassEx);
    }

    /// <summary>
    /// Hedged multi-mirror JSON POST (e.g. MCIM Modrinth update check & MCIM CurseForge batch files):
    /// races backup mirror if primary fails or takes > 900ms, with full domestic-direct & stale-proxy resilience.
    /// </summary>
    public static async Task<string> PostJsonWithFallbackAsync(
        IEnumerable<string> urls,
        string jsonBody,
        CancellationToken ct = default,
        int perUrlTimeoutSec = 10,
        bool forceDirectOnly = false)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
            throw new ArgumentException("缺少有效的请求地址");

        Exception? firstPassEx = null;
        try
        {
            return await PostUrlsRacedAsync(preferAlternateClient: false, forceDirectOnly, list, jsonBody, perUrlTimeoutSec, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            firstPassEx = ex;
        }

        if (!forceDirectOnly && HasActiveSystemProxy)
        {
            try
            {
                return await PostUrlsRacedAsync(preferAlternateClient: true, forceDirectOnly: false, list, jsonBody, perUrlTimeoutSec, ct);
            }
            catch { }
        }

        throw new HttpRequestException($"所有镜像源均提交失败: {firstPassEx?.Message}", firstPassEx);
    }

    /// <summary>
    /// Resilient multi-URL byte fetch for skins, avatars, and mod/modpack thumbnails with automatic domestic-direct & stale-proxy fallback.
    /// </summary>
    public static async Task<byte[]> GetBytesWithProxyFallbackAsync(
        IEnumerable<string> urls,
        CancellationToken ct = default,
        int perUrlTimeoutSec = 8)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
            return Array.Empty<byte>();

        foreach (var url in list)
        {
            foreach (var hc in GetOrderedClients(url, bulk: false))
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(perUrlTimeoutSec));
                    var bytes = await hc.GetByteArrayAsync(url, cts.Token);
                    if (bytes.Length > 0)
                        return bytes;
                }
                catch when (!ct.IsCancellationRequested)
                {
                }
            }
        }
        return Array.Empty<byte>();
    }

    private static HttpClient PickClientForPass(string url, bool preferAlternateClient, bool forceDirectOnly = false)
    {
        if (forceDirectOnly) return DirectApiClient;
        var ordered = GetOrderedClients(url, bulk: false);
        if (ordered.Length == 1) return ordered[0];
        return preferAlternateClient ? ordered[1] : ordered[0];
    }

    private static async Task<string> FetchUrlsRacedAsync(bool preferAlternateClient, bool forceDirectOnly, List<string> urls, int perUrlTimeoutSec, CancellationToken ct)
    {
        Exception? lastEx = null;
        if (urls.Count >= 2)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t0 = FetchSingleStringSafeAsync(PickClientForPass(urls[0], preferAlternateClient, forceDirectOnly), urls[0], perUrlTimeoutSec, raceCts.Token);
            var delay = Task.Delay(900, raceCts.Token);
            var first = await Task.WhenAny(t0, delay);

            if (first == t0)
            {
                var r0 = await t0;
                if (r0.Text != null)
                {
                    raceCts.Cancel();
                    return r0.Text;
                }
                lastEx = r0.Error;
            }
            else
            {
                // Primary slow (> 900ms) -> race secondary mirror in parallel!
                var t1 = FetchSingleStringSafeAsync(PickClientForPass(urls[1], preferAlternateClient, forceDirectOnly), urls[1], perUrlTimeoutSec, raceCts.Token);
                var winner = await Task.WhenAny(t0, t1);
                var wRes = await winner;
                if (wRes.Text != null)
                {
                    raceCts.Cancel();
                    return wRes.Text;
                }
                lastEx = wRes.Error;

                var other = winner == t0 ? t1 : t0;
                var oRes = await other;
                if (oRes.Text != null)
                {
                    raceCts.Cancel();
                    return oRes.Text;
                }
                lastEx = oRes.Error ?? lastEx;
            }

            // Try remaining urls (starting at index 1 if t0 failed fast, or index 2 if both raced)
            int startIdx = first == t0 ? 1 : 2;
            for (int i = startIdx; i < urls.Count; i++)
            {
                var r = await FetchSingleStringSafeAsync(PickClientForPass(urls[i], preferAlternateClient, forceDirectOnly), urls[i], perUrlTimeoutSec, ct);
                if (r.Text != null) return r.Text;
                lastEx = r.Error ?? lastEx;
            }
        }
        else
        {
            var r = await FetchSingleStringSafeAsync(PickClientForPass(urls[0], preferAlternateClient, forceDirectOnly), urls[0], perUrlTimeoutSec, ct);
            if (r.Text != null) return r.Text;
            lastEx = r.Error;
        }

        throw lastEx ?? new HttpRequestException("请求失败");
    }

    private static async Task<string> PostUrlsRacedAsync(bool preferAlternateClient, bool forceDirectOnly, List<string> urls, string jsonBody, int perUrlTimeoutSec, CancellationToken ct)
    {
        Exception? lastEx = null;
        if (urls.Count >= 2)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t0 = PostSingleJsonSafeAsync(PickClientForPass(urls[0], preferAlternateClient, forceDirectOnly), urls[0], jsonBody, perUrlTimeoutSec, raceCts.Token);
            var delay = Task.Delay(900, raceCts.Token);
            var first = await Task.WhenAny(t0, delay);

            if (first == t0)
            {
                var r0 = await t0;
                if (r0.Text != null)
                {
                    raceCts.Cancel();
                    return r0.Text;
                }
                lastEx = r0.Error;
            }
            else
            {
                var t1 = PostSingleJsonSafeAsync(PickClientForPass(urls[1], preferAlternateClient, forceDirectOnly), urls[1], jsonBody, perUrlTimeoutSec, raceCts.Token);
                var winner = await Task.WhenAny(t0, t1);
                var wRes = await winner;
                if (wRes.Text != null)
                {
                    raceCts.Cancel();
                    return wRes.Text;
                }
                lastEx = wRes.Error;

                var other = winner == t0 ? t1 : t0;
                var oRes = await other;
                if (oRes.Text != null)
                {
                    raceCts.Cancel();
                    return oRes.Text;
                }
                lastEx = oRes.Error ?? lastEx;
            }

            int startIdx = first == t0 ? 1 : 2;
            for (int i = startIdx; i < urls.Count; i++)
            {
                var r = await PostSingleJsonSafeAsync(PickClientForPass(urls[i], preferAlternateClient, forceDirectOnly), urls[i], jsonBody, perUrlTimeoutSec, ct);
                if (r.Text != null) return r.Text;
                lastEx = r.Error ?? lastEx;
            }
        }
        else
        {
            var r = await PostSingleJsonSafeAsync(PickClientForPass(urls[0], preferAlternateClient, forceDirectOnly), urls[0], jsonBody, perUrlTimeoutSec, ct);
            if (r.Text != null) return r.Text;
            lastEx = r.Error;
        }

        throw lastEx ?? new HttpRequestException("POST 请求失败");
    }

    private static async Task<(string? Text, Exception? Error)> PostSingleJsonSafeAsync(HttpClient httpClient, string url, string jsonBody, int timeoutSec, CancellationToken ct)
    {
        Exception? lastErr = null;
        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                using var req = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json")
                };
                using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                int code = (int)resp.StatusCode;
                if (retry == 0 && code is 502 or 503 or 504)
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out var u))
                        PreferredHostIp.TryRemove(u.Host, out _);
                    await Task.Delay(350, ct);
                    continue;
                }
                resp.EnsureSuccessStatusCode();
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                return (text, null);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastErr = ex;
                break;
            }
        }
        return (null, lastErr);
    }

    private static async Task<(string? Text, Exception? Error)> FetchSingleStringSafeAsync(HttpClient httpClient, string url, int timeoutSec, CancellationToken ct)
    {
        Exception? lastErr = null;
        for (int retry = 0; retry < 2; retry++)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                string current = url;
                bool shouldRetry5xx = false;
                for (int hop = 0; hop < 3; hop++)
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, current);
                    using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    int code = (int)resp.StatusCode;
                    if (code is 301 or 302 or 307 or 308 && resp.Headers.Location != null)
                    {
                        var loc = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location.ToString()
                            : new Uri(new Uri(current), resp.Headers.Location).ToString();
                        if (loc.StartsWith("http://api.curse.tools/", StringComparison.OrdinalIgnoreCase))
                            loc = "https://" + loc["http://".Length..];
                        current = loc;
                        continue;
                    }
                    if (retry == 0 && code is 502 or 503 or 504)
                    {
                        if (Uri.TryCreate(current, UriKind.Absolute, out var u))
                            PreferredHostIp.TryRemove(u.Host, out _);
                        shouldRetry5xx = true;
                        break;
                    }
                    resp.EnsureSuccessStatusCode();
                    var text = await resp.Content.ReadAsStringAsync(cts.Token);
                    return (text, null);
                }
                if (shouldRetry5xx)
                {
                    await Task.Delay(350, ct);
                    continue;
                }
                return (null, new HttpRequestException("重定向次数过多"));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastErr = ex;
                break;
            }
        }
        return (null, lastErr);
    }
}
