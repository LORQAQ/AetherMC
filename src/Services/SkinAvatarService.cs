using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using AetherMC.Models;
using AetherMC.UI.Rendering;

namespace AetherMC.Services;

public class SkinAvatarService
{
    private readonly ConcurrentDictionary<string, byte[]?> _rawSkinCache = new();
    private readonly ConcurrentDictionary<string, ImageSource> _isoHeadCache = new();
    private readonly ConcurrentDictionary<string, ImageSource> _fullBodyCache = new();
    private const int MaxCacheEntries = 24;

    public async Task<ImageSource> GetAvatarAsync(Account? account, CancellationToken ct = default)
    {
        if (account == null)
            return Skin3DRenderer.RenderIsometricHead(null, slimAlex: false, size: 96);

        var key = $"{account.Uuid}:{account.SkinUrl}:{account.UseSlimSkin}";
        if (_isoHeadCache.TryGetValue(key, out var cached))
            return cached;

        if (_isoHeadCache.Count >= MaxCacheEntries)
            _isoHeadCache.Clear();

        var bytes = await LoadSkinBytesAsync(account, ct);
        var rendered = Skin3DRenderer.RenderIsometricHead(bytes, account.UseSlimSkin, size: 96);
        _isoHeadCache[key] = rendered;
        return rendered;
    }

    public async Task<ImageSource> GetFullBodyPreviewAsync(Account? account, CancellationToken ct = default)
    {
        if (account == null)
            return Skin3DRenderer.RenderFullBodyPreview(null, slimAlex: false, pixelScale: 7);

        var key = $"{account.Uuid}:{account.SkinUrl}:{account.UseSlimSkin}";
        if (_fullBodyCache.TryGetValue(key, out var cached))
            return cached;

        if (_fullBodyCache.Count >= MaxCacheEntries)
            _fullBodyCache.Clear();

        var bytes = await LoadSkinBytesAsync(account, ct);
        var rendered = Skin3DRenderer.RenderFullBodyPreview(bytes, account.UseSlimSkin, pixelScale: 7);
        _fullBodyCache[key] = rendered;
        return rendered;
    }

    public async Task<byte[]?> GetRawSkinBytesAsync(Account? account, CancellationToken ct = default)
    {
        if (account == null) return null;
        return await LoadSkinBytesAsync(account, ct);
    }

    private async Task<byte[]?> LoadSkinBytesAsync(Account account, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(account.SkinUrl))
            return null;

        if (_rawSkinCache.TryGetValue(account.SkinUrl, out var cached))
            return cached;

        if (_rawSkinCache.Count >= MaxCacheEntries)
            _rawSkinCache.Clear();

        try
        {
            byte[] bytes = File.Exists(account.SkinUrl)
                ? await File.ReadAllBytesAsync(account.SkinUrl, ct)
                : await HttpClientFactory.GetBytesWithProxyFallbackAsync(
                    MirrorService.BuildModrinthCdnUrls(account.SkinUrl), ct, perUrlTimeoutSec: 8);
            if (bytes.Length == 0) return null;
            _rawSkinCache[account.SkinUrl] = bytes;
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public void ClearMemoryCache()
    {
        _isoHeadCache.Clear();
        _fullBodyCache.Clear();
        _rawSkinCache.Clear();
    }
}
