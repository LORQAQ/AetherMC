using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace AetherMC.Services;

public static class HttpClientFactory
{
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
            MaxAutomaticRedirections = 10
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
            ConnectCallback = async (ctx, ct) =>
            {
                var sock = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)
                {
                    NoDelay = true,
                    ReceiveBufferSize = 262144
                };
                try
                {
                    await sock.ConnectAsync(ctx.DnsEndPoint, ct);
                    return new System.Net.Sockets.NetworkStream(sock, ownsSocket: true);
                }
                catch
                {
                    sock.Dispose();
                    throw;
                }
            }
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
            MaxAutomaticRedirections = 10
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

    /// <summary>
    /// Hedged multi-mirror API fetch: starts primary mirror immediately; if it fails fast (e.g. 403/timeout)
    /// or takes > 900ms, races the backup mirror in parallel so users never wait 15s on a blocked host.
    /// Automatically falls back to DirectApiClient if a stale/broken system proxy blocks all connections.
    /// </summary>
    public static async Task<string> GetStringWithFallbackAsync(IEnumerable<string> urls, CancellationToken ct = default, int perUrlTimeoutSec = 10)
    {
        var list = urls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0)
            throw new ArgumentException("缺少有效的请求地址");

        Exception? firstPassEx = null;
        try
        {
            return await FetchUrlsRacedAsync(Client, list, perUrlTimeoutSec, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            firstPassEx = ex;
        }

        // If a system proxy was active (or stale after VPN closed), retry once via DirectApiClient (UseProxy=false)!
        if (HasActiveSystemProxy)
        {
            try
            {
                return await FetchUrlsRacedAsync(DirectApiClient, list, perUrlTimeoutSec, ct);
            }
            catch { }
        }

        throw new HttpRequestException($"所有镜像源均请求失败: {firstPassEx?.Message}", firstPassEx);
    }

    private static async Task<string> FetchUrlsRacedAsync(HttpClient httpClient, List<string> urls, int perUrlTimeoutSec, CancellationToken ct)
    {
        Exception? lastEx = null;
        if (urls.Count >= 2)
        {
            using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t0 = FetchSingleStringSafeAsync(httpClient, urls[0], perUrlTimeoutSec, raceCts.Token);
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
                var t1 = FetchSingleStringSafeAsync(httpClient, urls[1], perUrlTimeoutSec, raceCts.Token);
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
                var r = await FetchSingleStringSafeAsync(httpClient, urls[i], perUrlTimeoutSec, ct);
                if (r.Text != null) return r.Text;
                lastEx = r.Error ?? lastEx;
            }
        }
        else
        {
            var r = await FetchSingleStringSafeAsync(httpClient, urls[0], perUrlTimeoutSec, ct);
            if (r.Text != null) return r.Text;
            lastEx = r.Error;
        }

        throw lastEx ?? new HttpRequestException("请求失败");
    }

    private static async Task<(string? Text, Exception? Error)> FetchSingleStringSafeAsync(HttpClient httpClient, string url, int timeoutSec, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            string current = url;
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
                resp.EnsureSuccessStatusCode();
                var text = await resp.Content.ReadAsStringAsync(cts.Token);
                return (text, null);
            }
            return (null, new HttpRequestException("重定向次数过多"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (null, ex);
        }
    }
}
