using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AetherMC.Services;

/// <summary>
/// Ultra-low-memory thumbnail loader: decodes remote icons at 48x48px, freezes them,
/// caches on disk, and strictly bounds in-memory entries to keep RAM minimal.
/// </summary>
public class ThumbnailCacheService
{
    private readonly string _iconCacheDir;
    private readonly ConcurrentDictionary<string, ImageSource> _memCache = new();
    private readonly SemaphoreSlim _fetchGate = new(8, 8);
    private const int MaxMemoryEntries = 48;

    public ThumbnailCacheService(CryptoStorageService storage)
    {
        _iconCacheDir = Path.Combine(storage.CacheDirectory, "icons");
        Directory.CreateDirectory(_iconCacheDir);
    }

    public async Task<ImageSource?> GetIconAsync(string? url, int decodeWidth = 48, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        if (_memCache.TryGetValue(url, out var cached))
            return cached;

        if (_memCache.Count >= MaxMemoryEntries)
            _memCache.Clear();

        var fileKey = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
        var diskPath = Path.Combine(_iconCacheDir, fileKey + ".img");

        try
        {
            byte[] bytes;
            if (File.Exists(diskPath) && new FileInfo(diskPath).Length > 0)
            {
                bytes = await File.ReadAllBytesAsync(diskPath, ct);
            }
            else
            {
                await _fetchGate.WaitAsync(ct);
                try
                {
                    var candidateUrls = MirrorService.BuildModrinthCdnUrls(url);
                    bytes = Array.Empty<byte>();
                    foreach (var u in candidateUrls)
                    {
                        try
                        {
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            cts.CancelAfter(TimeSpan.FromSeconds(5));
                            bytes = await HttpClientFactory.Client.GetByteArrayAsync(u, cts.Token);
                            if (bytes.Length > 0) break;
                        }
                        catch
                        {
                            if (HttpClientFactory.HasActiveSystemProxy)
                            {
                                try
                                {
                                    using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    cts2.CancelAfter(TimeSpan.FromSeconds(5));
                                    bytes = await HttpClientFactory.DirectApiClient.GetByteArrayAsync(u, cts2.Token);
                                    if (bytes.Length > 0) break;
                                }
                                catch { }
                            }
                        }
                    }
                    if (bytes.Length == 0) return null;
                    if (bytes.Length <= 2 * 1024 * 1024)
                    {
                        try { await File.WriteAllBytesAsync(diskPath, bytes, ct); } catch { }
                    }
                }
                finally
                {
                    _fetchGate.Release();
                }
            }

            var bmp = DecodeBounded(bytes, decodeWidth);
            if (bmp != null)
                _memCache[url] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public void ClearMemoryCache() => _memCache.Clear();

    private static BitmapImage? DecodeBounded(byte[] bytes, int decodeWidth)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            img.DecodePixelWidth = decodeWidth;
            img.DecodePixelHeight = decodeWidth;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }
}
