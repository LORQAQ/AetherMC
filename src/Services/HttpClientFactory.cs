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

    private static readonly Lazy<HttpClient> SharedBulkDownloadClient = new(() =>
    {
        // Dedicated HTTP/1.1 bulk download client (like PCL2's HttpWebRequest):
        // Avoids HTTP/2 single-TCP Head-of-Line blocking on lossy cross-border routes while
        // maintaining 256 persistent keep-alive connections per CDN host!
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None, // Avoid wasting CPU/headers on already-compressed .jar/.ogg/.png
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            MaxConnectionsPerServer = 256,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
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
    });

    public static HttpClient Client => SharedClient.Value;
    public static HttpClient BulkDownloadClient => SharedBulkDownloadClient.Value;

    public static async Task<string> GetStringWithFallbackAsync(IEnumerable<string> urls, CancellationToken ct = default, int perUrlTimeoutSec = 15)
    {
        Exception? lastEx = null;
        foreach (var url in urls.Distinct())
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(perUrlTimeoutSec));
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                using var resp = await Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(cts.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                lastEx = ex;
            }
        }
        throw new HttpRequestException($"所有镜像源均请求失败: {lastEx?.Message}", lastEx);
    }
}
