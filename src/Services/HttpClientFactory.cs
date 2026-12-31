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

    public static HttpClient Client => SharedClient.Value;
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
