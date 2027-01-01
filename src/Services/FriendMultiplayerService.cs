using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AetherMC.Models;

namespace AetherMC.Services;

public enum FriendRoomTransportMode
{
    EasyTierP2P,
    Ipv6Direct,
    PublicRelay
}

public sealed record EasyTierRelayNode(string Uri, string Host, int Port, int LatencyMs, bool IsReachable);

public sealed record LanWorldInfo(string Motd, int Port, string SourceIp, DateTime LastSeenUtc)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(Motd) ? $"本地局域网世界 (端口 {Port})" : Motd;
    public string DisplaySub => $"端口 {Port} · 本地局域网";
}

public sealed record HostedRoomSession(
    FriendRoomTransportMode Mode,
    string InviteCode,
    string PublicAddress,
    string LocalLanAddress,
    int LocalPort,
    string WorldName,
    bool OfflineCompatible,
    string TransportSummary,
    DateTime StartedAtUtc);

public sealed record DecodedRoomInvite(
    FriendRoomTransportMode Mode,
    string Host,
    int Port,
    bool OfflineCompatibleHint,
    string RawAddress,
    string? P2PNetworkName = null,
    string? P2PNetworkSecret = null,
    IReadOnlyList<string>? P2PRelays = null)
{
    public string DisplayAddress => Mode switch
    {
        FriendRoomTransportMode.EasyTierP2P => $"国内 P2P 房间 · 端口 {Port}",
        FriendRoomTransportMode.Ipv6Direct => $"[{Host}]:{Port}",
        _ => $"{Host}:{Port}"
    };

    public string ModeLabel => Mode switch
    {
        FriendRoomTransportMode.EasyTierP2P => "国内 P2P 打洞 (低延迟)",
        FriendRoomTransportMode.Ipv6Direct => "公网 IPv6 直连 (零中转)",
        _ => "公网中转"
    };
}

public sealed record JoinedRoomSession(
    DecodedRoomInvite Target,
    int LocalBridgePort,
    string LocalDirectAddress);

/// <summary>
/// Domestic Ultra-Low-Latency Friend Multiplayer Engine supporting BOTH Official and Offline accounts:
/// 1) EasyTier P2P (--no-tun, zero Admin UAC, Terracotta-grade NAT traversal + ZSTD + KCP Proxy, 15~50ms in China).
/// 2) Public IPv6 Point-to-Point Direct with built-in IPv6->IPv4 dual-stack forwarder (20~40ms, zero relay).
/// 3) Zero-download Windows OpenSSH Port-443 Public Relay fallback (for symmetric NAT / overseas play).
/// 4) Auto Minecraft LAN UDP multicast scanner + guest LAN multicast re-broadcaster + 1-click offline-auth helper mod installer.
/// </summary>
public sealed class FriendMultiplayerService : IDisposable
{
    private const string LanMulticastIp = "224.0.2.60";
    private const int LanMulticastPort = 4445;
    private const string SelfBroadcastMarker = "[AetherMC]";
    private const string PinggyFreeSuffix = ".run.pinggy-free.link";
    private const string PinggyAltSuffix = ".a.free.pinggy.link";
    private const string EasyTierVersion = "v2.7.2";
    private const string EasyTierHostVirtualIp = "10.144.144.1";

    private static readonly string[] BuiltInChinaEasyTierRelays =
    [
        "tcp://183.230.36.171:11010",
        "tcp://et1.fuis.top:11010",
        "tcp://easytier.weiai.org.cn:11010",
        "tcp://225284.xyz:11010",
        "tcp://ethd.ruixuan.online:22020"
    ];

    private static readonly Regex MotdRegex = new(@"\[MOTD\](.*?)\[/MOTD\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PortRegex = new(@"\[AD\](\d+)\[/AD\]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ColorCodeRegex = new(@"§.", RegexOptions.Compiled);
    private static readonly Regex InviteCodeRegex = new(@"AE-[A-Za-z0-9\-_]{6,}", RegexOptions.Compiled);
    private static readonly Regex Ipv6BracketRegex = new(@"\[([0-9a-fA-F:]+)\]:(\d{2,5})", RegexOptions.Compiled);
    private static readonly Regex HostPortRegex = new(@"(?:tcp://)?([A-Za-z0-9\.\-]+):(\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EasyTierUriRegex = new(@"tcp://([A-Za-z0-9\.\-]+):(\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly object _lanLock = new();
    private readonly Dictionary<int, LanWorldInfo> _detectedWorlds = new();
    private CancellationTokenSource? _lanScanCts;
    private Task? _lanScanTask;

    // Host processes / listeners
    private Process? _hostProcess;
    private string? _tempAskPassPath;
    private CancellationTokenSource? _hostIpv6Cts;
    private TcpListener? _hostIpv6Listener;

    // Guest processes / listeners
    private Process? _guestEasyTierProcess;
    private CancellationTokenSource? _guestCts;
    private TcpListener? _guestListener;

    private List<EasyTierRelayNode> _cachedChinaNodes = new();
    private DateTimeOffset _nodesCheckedAt = DateTimeOffset.MinValue;

    public HostedRoomSession? ActiveHostSession { get; private set; }
    public JoinedRoomSession? ActiveJoinedSession { get; private set; }

    public event Action<IReadOnlyList<LanWorldInfo>>? LanWorldsUpdated;
    public event Action<string>? HostTunnelUnexpectedlyStopped;

    #region 1. Unified Invite Code Codec (Supports EasyTier P2P, IPv6 Direct, Public Relay & Chat Paste)

    public static string EncodeP2PInviteCode(string netId, string secret, int mcPort, bool offlineCompatible, IReadOnlyList<string> relays)
    {
        var relayStr = string.Join(";", relays.Take(2).Select(r => r.Replace("tcp://", "", StringComparison.OrdinalIgnoreCase)));
        var payload = $"E|{netId}|{secret}|{mcPort}|{(offlineCompatible ? 'O' : 'M')}|{relayStr}";
        return "AE-" + ToBase64Url(payload);
    }

    public static string EncodeIpv6InviteCode(string ipv6, int port, bool offlineCompatible)
    {
        var payload = $"6|{ipv6.Trim()}|{port}|{(offlineCompatible ? 'O' : 'M')}";
        return "AE-" + ToBase64Url(payload);
    }

    public static string EncodeInviteCode(string host, int port, bool offlineCompatible)
    {
        var compactHost = host.Trim();
        if (compactHost.EndsWith(PinggyFreeSuffix, StringComparison.OrdinalIgnoreCase))
            compactHost = compactHost[..^PinggyFreeSuffix.Length] + "~f";
        else if (compactHost.EndsWith(PinggyAltSuffix, StringComparison.OrdinalIgnoreCase))
            compactHost = compactHost[..^PinggyAltSuffix.Length] + "~a";

        var payload = $"{compactHost}:{port}|{(offlineCompatible ? 'O' : 'M')}";
        return "AE-" + ToBase64Url(payload);
    }

    public static bool TryDecodeInviteCode(string? rawInput, out DecodedRoomInvite? invite)
    {
        invite = null;
        if (string.IsNullOrWhiteSpace(rawInput)) return false;

        // 1. Extract AE-... code even from full QQ/WeChat chat message
        var codeMatch = InviteCodeRegex.Match(rawInput);
        if (codeMatch.Success)
        {
            var decoded = FromBase64Url(codeMatch.Value[3..]);
            if (!string.IsNullOrWhiteSpace(decoded))
            {
                // Format A: Domestic EasyTier P2P -> E|netId|secret|mcPort|O/M|relay1;relay2
                if (decoded.StartsWith("E|", StringComparison.Ordinal))
                {
                    var parts = decoded.Split('|');
                    if (parts.Length >= 6 &&
                        !string.IsNullOrWhiteSpace(parts[1]) &&
                        !string.IsNullOrWhiteSpace(parts[2]) &&
                        int.TryParse(parts[3], out int mcPort) && mcPort is > 0 and <= 65535)
                    {
                        bool offlineHint = !parts[4].Equals("M", StringComparison.OrdinalIgnoreCase);
                        var relays = parts[5]
                            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(r => r.Contains("://", StringComparison.Ordinal) ? r : $"tcp://{r}")
                            .ToList();
                        if (relays.Count == 0) relays.AddRange(BuiltInChinaEasyTierRelays.Take(2));

                        var netName = parts[1].StartsWith("aethermc-", StringComparison.Ordinal) ? parts[1] : $"aethermc-{parts[1]}";
                        invite = new DecodedRoomInvite(
                            FriendRoomTransportMode.EasyTierP2P,
                            EasyTierHostVirtualIp,
                            mcPort,
                            offlineHint,
                            $"{EasyTierHostVirtualIp}:{mcPort}",
                            P2PNetworkName: netName,
                            P2PNetworkSecret: parts[2],
                            P2PRelays: relays);
                        return true;
                    }
                }

                // Format B: IPv6 Direct -> 6|ipv6|port|O/M
                if (decoded.StartsWith("6|", StringComparison.Ordinal))
                {
                    var parts = decoded.Split('|');
                    if (parts.Length >= 4 &&
                        IPAddress.TryParse(parts[1], out var ip6) && ip6.AddressFamily == AddressFamily.InterNetworkV6 &&
                        int.TryParse(parts[2], out int v6Port) && v6Port is > 0 and <= 65535)
                    {
                        bool offlineHint = !parts[3].Equals("M", StringComparison.OrdinalIgnoreCase);
                        invite = new DecodedRoomInvite(
                            FriendRoomTransportMode.Ipv6Direct,
                            parts[1],
                            v6Port,
                            offlineHint,
                            $"[{parts[1]}]:{v6Port}");
                        return true;
                    }
                }

                // Format C: Public Relay -> host:port|O/M
                var legacyParts = decoded.Split('|');
                var hp = legacyParts[0];
                bool legacyOffline = legacyParts.Length < 2 || !legacyParts[1].Equals("M", StringComparison.OrdinalIgnoreCase);
                int colon = hp.LastIndexOf(':');
                if (colon > 0 && int.TryParse(hp[(colon + 1)..], out int port) && port is > 0 and <= 65535)
                {
                    var host = hp[..colon];
                    if (host.EndsWith("~f", StringComparison.Ordinal)) host = host[..^2] + PinggyFreeSuffix;
                    else if (host.EndsWith("~a", StringComparison.Ordinal)) host = host[..^2] + PinggyAltSuffix;

                    invite = new DecodedRoomInvite(
                        FriendRoomTransportMode.PublicRelay,
                        host,
                        port,
                        legacyOffline,
                        $"{host}:{port}");
                    return true;
                }
            }
        }

        // 2. Bracketed IPv6 direct address [240e:...]:25565
        var v6Match = Ipv6BracketRegex.Match(rawInput);
        if (v6Match.Success &&
            IPAddress.TryParse(v6Match.Groups[1].Value, out _) &&
            int.TryParse(v6Match.Groups[2].Value, out int p6) && p6 is > 0 and <= 65535)
        {
            var host6 = v6Match.Groups[1].Value;
            invite = new DecodedRoomInvite(FriendRoomTransportMode.Ipv6Direct, host6, p6, true, $"[{host6}]:{p6}");
            return true;
        }

        // 3. Direct IPv4 / hostname:port
        var hpMatch = HostPortRegex.Match(rawInput);
        if (hpMatch.Success && int.TryParse(hpMatch.Groups[2].Value, out int rawPort) && rawPort is > 0 and <= 65535)
        {
            var host = hpMatch.Groups[1].Value;
            invite = new DecodedRoomInvite(FriendRoomTransportMode.PublicRelay, host, rawPort, true, $"{host}:{rawPort}");
            return true;
        }

        return false;
    }

    public static string BuildShareMessage(HostedRoomSession session)
    {
        var modeTag = session.OfflineCompatible ? "正版 / 离线均可进" : "正版验证";
        if (session.Mode == FriendRoomTransportMode.EasyTierP2P)
        {
            return $"来我的世界低延迟开黑！\n房间：{session.WorldName}（国内 P2P · {modeTag}）\n复制下方邀请码到 AetherMC → 联机 → 加入房间：\n{session.InviteCode}";
        }
        return $"来我的世界联机吧！\n房间：{session.WorldName}（{modeTag}）\nAetherMC 邀请码：{session.InviteCode}\n直连地址：{session.PublicAddress}";
    }

    private static string ToBase64Url(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? FromBase64Url(string token)
    {
        try
        {
            var b = token.Replace('-', '+').Replace('_', '/');
            int pad = (4 - b.Length % 4) % 4;
            if (pad > 0) b += new string('=', pad);
            return Encoding.UTF8.GetString(Convert.FromBase64String(b));
        }
        catch { return null; }
    }

    #endregion

    #region 2. EasyTier Domestic China Nodes Discovery & Runtime Manager

    public static string GetEasyTierExePath(CryptoStorageService storage) =>
        Path.Combine(storage.LibrariesCacheDirectory, "easytier", "easytier-core.exe");

    public static bool IsEasyTierInstalled(CryptoStorageService storage)
    {
        var exe = GetEasyTierExePath(storage);
        var dir = Path.GetDirectoryName(exe)!;
        return File.Exists(exe) &&
               new FileInfo(exe).Length > 1_000_000 &&
               File.Exists(Path.Combine(dir, "Packet.dll"));
    }

    public async Task<string> EnsureEasyTierBinaryAsync(
        CryptoStorageService storage,
        DownloadEngine downloader,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        var exePath = GetEasyTierExePath(storage);
        if (IsEasyTierInstalled(storage))
            return exePath;

        var dir = Path.GetDirectoryName(exePath)!;
        Directory.CreateDirectory(dir);

        var zipName = $"easytier-windows-x86_64-{EasyTierVersion}.zip";
        var rawUrl = $"https://github.com/EasyTier/EasyTier/releases/download/{EasyTierVersion}/{zipName}";
        // Verified Range 206 fast China GitHub mirrors for multi-mirror parallel chunked downloads!
        var candidateUrls = new List<string>
        {
            $"https://gh.catmak.name/{rawUrl}",
            $"https://v6.gh-proxy.org/{rawUrl}",
            $"https://ghproxy.vip/{rawUrl}",
            $"https://gh.nxnow.top/{rawUrl}",
            $"https://gh-proxy.org/{rawUrl}",
            $"https://ghfile.geekertao.top/{rawUrl}",
            rawUrl
        };

        var zipPath = Path.Combine(storage.CacheDirectory, zipName);
        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = "准备国内 P2P 核心",
            CurrentStage = $"正在高速下载 EasyTier {EasyTierVersion}...",
            Percent = 10
        });

        long totalDownloaded = 0;
        await downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = zipName,
            CandidateUrls = candidateUrls,
            DestinationPath = zipPath
        }, enableChunked: true, delta =>
        {
            long cur = Interlocked.Add(ref totalDownloaded, delta);
            double pct = Math.Clamp(10 + (cur / 42_500_000.0) * 78.0, 10, 88);
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = "准备国内 P2P 核心",
                CurrentStage = $"正在下载国内 P2P 引擎 ({cur / (1024.0 * 1024.0):F1} MB)...",
                Percent = pct
            });
        }, ct);

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = "准备国内 P2P 核心",
            CurrentStage = "正在解压 easytier-core.exe...",
            Percent = 92
        });

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            bool foundCore = false;
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/')) continue;
                bool isCore = entry.Name.Equals("easytier-core.exe", StringComparison.OrdinalIgnoreCase);
                bool isDll = entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
                if (!isCore && !isDll) continue;

                entry.ExtractToFile(Path.Combine(dir, entry.Name), overwrite: true);
                if (isCore) foundCore = true;
            }
            if (!foundCore)
                throw new InvalidOperationException("下载的 EasyTier 压缩包中缺少 easytier-core.exe");
        }

        try { File.Delete(zipPath); } catch { }

        progress?.Report(new DownloadProgressSnapshot
        {
            TaskName = "准备国内 P2P 核心",
            CurrentStage = "国内 P2P 引擎已就绪",
            Percent = 100
        });
        return exePath;
    }

    public async Task<IReadOnlyList<EasyTierRelayNode>> DiscoverFastChinaNodesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        if (!forceRefresh && _cachedChinaNodes.Count > 0 && DateTimeOffset.UtcNow - _nodesCheckedAt < TimeSpan.FromMinutes(8))
            return _cachedChinaNodes;

        var candidates = new HashSet<string>(BuiltInChinaEasyTierRelays, StringComparer.OrdinalIgnoreCase);

        // Fetch fresh community domestic China EasyTier nodes dynamically (with domestic-direct & stale-proxy resilience)
        try
        {
            var statusHtml = await HttpClientFactory.GetStringWithFallbackAsync(
                ["https://info.qtet.cn/uptime/status/easytier"],
                ct,
                perUrlTimeoutSec: 4);
            foreach (Match m in EasyTierUriRegex.Matches(statusHtml))
                candidates.Add(m.Value);
        }
        catch { }

        // Parallel 1.8s TCP race to find the genuinely fastest domestic nodes from THIS user's ISP
        var tasks = candidates.Select(uri => ProbeTcpRelayAsync(uri, ct));
        var results = await Task.WhenAll(tasks);

        var sorted = results
            .Where(r => r.IsReachable)
            .OrderBy(r => r.LatencyMs)
            .ToList();

        _cachedChinaNodes = sorted;
        _nodesCheckedAt = DateTimeOffset.UtcNow;
        return sorted;
    }

    private static async Task<EasyTierRelayNode> ProbeTcpRelayAsync(string uri, CancellationToken ct)
    {
        var m = EasyTierUriRegex.Match(uri);
        if (!m.Success || !int.TryParse(m.Groups[2].Value, out int port))
            return new EasyTierRelayNode(uri, "", 0, 9999, false);

        var host = m.Groups[1].Value;
        var sw = Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(1800));
            await tcp.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return new EasyTierRelayNode(uri, host, port, (int)sw.ElapsedMilliseconds, true);
        }
        catch
        {
            return new EasyTierRelayNode(uri, host, port, 9999, false);
        }
    }

    #endregion

    #region 3. Automatic Minecraft LAN World Scanner (UDP 224.0.2.60:4445)

    public void StartLanScanning()
    {
        if (_lanScanTask != null && !_lanScanTask.IsCompleted) return;
        _lanScanCts = new CancellationTokenSource();
        var ct = _lanScanCts.Token;
        _lanScanTask = Task.Run(() => RunLanScannerLoopAsync(ct), ct);
    }

    public void StopLanScanning()
    {
        try { _lanScanCts?.Cancel(); } catch { }
        _lanScanCts = null;
        _lanScanTask = null;
    }

    public IReadOnlyList<LanWorldInfo> GetDetectedLanWorlds()
    {
        lock (_lanLock)
        {
            PruneStaleWorldsLocked();
            return _detectedWorlds.Values.OrderByDescending(w => w.LastSeenUtc).ToList();
        }
    }

    public static bool TryParseLanPacket(string packetText, string sourceIp, out LanWorldInfo? info)
    {
        info = null;
        var pm = PortRegex.Match(packetText);
        if (!pm.Success || !int.TryParse(pm.Groups[1].Value, out int port) || port <= 0 || port > 65535)
            return false;

        var mm = MotdRegex.Match(packetText);
        var motd = mm.Success ? ColorCodeRegex.Replace(mm.Groups[1].Value, "").Trim() : "";
        if (motd.Contains(SelfBroadcastMarker, StringComparison.OrdinalIgnoreCase))
            return false;

        info = new LanWorldInfo(motd, port, sourceIp, DateTime.UtcNow);
        return true;
    }

    private async Task RunLanScannerLoopAsync(CancellationToken ct)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.ExclusiveAddressUse = false;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, LanMulticastPort));
            try { udp.JoinMulticastGroup(IPAddress.Parse(LanMulticastIp)); } catch { }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var receiveTask = udp.ReceiveAsync(ct).AsTask();
                    var delayTask = Task.Delay(2500, ct);
                    var done = await Task.WhenAny(receiveTask, delayTask);
                    bool changed = false;

                    if (done == receiveTask)
                    {
                        var res = await receiveTask;
                        var text = Encoding.UTF8.GetString(res.Buffer);
                        if (TryParseLanPacket(text, res.RemoteEndPoint.Address.ToString(), out var world) && world != null)
                        {
                            lock (_lanLock) { _detectedWorlds[world.Port] = world; changed = true; }
                        }
                    }

                    lock (_lanLock) { if (PruneStaleWorldsLocked()) changed = true; }
                    if (changed) LanWorldsUpdated?.Invoke(GetDetectedLanWorlds());
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(600, ct); }
            }
        }
        catch { }
        finally { try { udp?.Dispose(); } catch { } }
    }

    private bool PruneStaleWorldsLocked()
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-10);
        var expired = _detectedWorlds.Where(kv => kv.Value.LastSeenUtc < cutoff).Select(kv => kv.Key).ToList();
        foreach (var k in expired) _detectedWorlds.Remove(k);
        return expired.Count > 0;
    }

    #endregion

    #region 4. Host Friend Room (3 Modes: Domestic EasyTier P2P / IPv6 Direct / Public Relay)

    public async Task<HostedRoomSession> StartHostRoomAsync(
        FriendRoomTransportMode mode,
        int localMcPort,
        string worldName,
        bool offlineCompatible,
        CryptoStorageService? storage = null,
        DownloadEngine? downloader = null,
        string? customEasyTierNode = null,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (localMcPort <= 0 || localMcPort > 65535)
            throw new ArgumentException("请输入有效的本地端口号 (1~65535)");

        StopHostRoom();

        return mode switch
        {
            FriendRoomTransportMode.EasyTierP2P => await StartHostEasyTierP2PAsync(
                localMcPort, worldName, offlineCompatible,
                storage ?? throw new ArgumentNullException(nameof(storage)),
                downloader ?? throw new ArgumentNullException(nameof(downloader)),
                customEasyTierNode, progress, ct),
            FriendRoomTransportMode.Ipv6Direct => StartHostIpv6Direct(localMcPort, worldName, offlineCompatible),
            _ => await StartHostPinggyRelayAsync(localMcPort, worldName, offlineCompatible, ct)
        };
    }

    // Convenience overload for legacy callers/tests using PublicRelay
    public Task<HostedRoomSession> StartHostRoomAsync(int localMcPort, string worldName, bool offlineCompatible, string? _ = null, CancellationToken ct = default) =>
        StartHostPinggyRelayAsync(localMcPort, worldName, offlineCompatible, ct);

    private async Task<HostedRoomSession> StartHostEasyTierP2PAsync(
        int localMcPort,
        string worldName,
        bool offlineCompatible,
        CryptoStorageService storage,
        DownloadEngine downloader,
        string? customNode,
        IProgress<DownloadProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var exePath = await EnsureEasyTierBinaryAsync(storage, downloader, progress, ct);

        var relays = new List<string>();
        string relayDesc;
        if (!string.IsNullOrWhiteSpace(customNode))
        {
            var normalized = customNode.Trim();
            if (!normalized.Contains("://", StringComparison.Ordinal)) normalized = "tcp://" + normalized;
            relays.Add(normalized);
            relayDesc = $"自选节点 ({normalized})";
        }
        else
        {
            var fastest = await DiscoverFastChinaNodesAsync(forceRefresh: false, ct);
            if (fastest.Count == 0)
                throw new InvalidOperationException("当前未能连上国内 EasyTier 引导节点，请稍后重试或切换为「IPv6 直连 / 公网中转」。");

            relays.AddRange(fastest.Take(2).Select(n => n.Uri));
            relayDesc = $"国内低延迟引导 {fastest[0].LatencyMs} ms (打通后 P2P 直连)";
        }

        var netId = GenerateShortToken(8);
        var secret = GenerateShortToken(8);
        var netName = $"aethermc-{netId}";
        int rpcPort = GetFreeTcpPort();
        int listenPort = GetFreeTcpPort();

        var argList = new List<string>
        {
            "--no-tun",
            "--compression=zstd",
            "--multi-thread",
            "--latency-first",
            "--enable-kcp-proxy",
            "--ipv4", EasyTierHostVirtualIp,
            $"--tcp-whitelist={localMcPort}",
            $"--udp-whitelist={localMcPort}",
            "--network-name", netName,
            "--network-secret", secret,
            "-l", $"tcp://0.0.0.0:{listenPort}",
            "-l", $"udp://0.0.0.0:{listenPort}",
            "-r", rpcPort.ToString()
        };
        foreach (var r in relays)
        {
            argList.Add("-p");
            argList.Add(r);
        }

        var proc = StartHiddenProcess(exePath, argList, out var stderrBuf);
        _hostProcess = proc;

        // Give EasyTier ~1.6s to initialize & verify it didn't exit immediately
        await Task.Delay(1600, ct);
        if (proc.HasExited)
        {
            int code = proc.ExitCode;
            string err;
            lock (stderrBuf) err = stderrBuf.ToString().Trim();
            StopHostRoom();
            throw new InvalidOperationException($"EasyTier 国内 P2P 启动失败：{(string.IsNullOrWhiteSpace(err) ? $"退出码 {code}" : err)}");
        }

        var inviteCode = EncodeP2PInviteCode(netId, secret, localMcPort, offlineCompatible, relays);
        var lanIp = GetPrimaryLocalLanIp() ?? "127.0.0.1";
        var displayName = string.IsNullOrWhiteSpace(worldName) ? $"国内 P2P 房间 ({localMcPort})" : worldName.Trim();

        var session = new HostedRoomSession(
            Mode: FriendRoomTransportMode.EasyTierP2P,
            InviteCode: inviteCode,
            PublicAddress: $"EasyTier P2P · {relayDesc}",
            LocalLanAddress: $"{lanIp}:{localMcPort}",
            LocalPort: localMcPort,
            WorldName: displayName,
            OfflineCompatible: offlineCompatible,
            TransportSummary: $"国内 P2P · {relayDesc}",
            StartedAtUtc: DateTime.UtcNow);

        ActiveHostSession = session;
        proc.Exited += (_, _) =>
        {
            if (ActiveHostSession != null && ReferenceEquals(_hostProcess, proc))
            {
                ActiveHostSession = null;
                HostTunnelUnexpectedlyStopped?.Invoke("EasyTier P2P 进程已退出，可点击「刷新线路」重启房间。");
            }
        };
        return session;
    }

    private HostedRoomSession StartHostIpv6Direct(int localMcPort, string worldName, bool offlineCompatible)
    {
        var publicV6 = GetPrimaryGlobalIpv6();
        if (string.IsNullOrWhiteSpace(publicV6))
            throw new InvalidOperationException("当前网络未分配公网 IPv6 地址，建议改用「国内 P2P」模式。");

        // Bind a clean dual-stack IPv6 listener -> forward to local IPv4 Minecraft world so Java IPv4-only LAN binds still work!
        var listener = new TcpListener(IPAddress.IPv6Any, 0);
        listener.Server.DualMode = false; // Listen cleanly on IPv6 without clashing with local IPv4 Minecraft port
        listener.Start();
        int v6Port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var cts = new CancellationTokenSource();
        _hostIpv6Listener = listener;
        _hostIpv6Cts = cts;
        _ = Task.Run(() => RunTcpBridgeLoopAsync(listener, "127.0.0.1", localMcPort, cts.Token), cts.Token);

        var inviteCode = EncodeIpv6InviteCode(publicV6, v6Port, offlineCompatible);
        var lanIp = GetPrimaryLocalLanIp() ?? "127.0.0.1";
        var displayName = string.IsNullOrWhiteSpace(worldName) ? $"IPv6 直连房间 ({localMcPort})" : worldName.Trim();

        var session = new HostedRoomSession(
            Mode: FriendRoomTransportMode.Ipv6Direct,
            InviteCode: inviteCode,
            PublicAddress: $"[{publicV6}]:{v6Port}",
            LocalLanAddress: $"{lanIp}:{localMcPort}",
            LocalPort: localMcPort,
            WorldName: displayName,
            OfflineCompatible: offlineCompatible,
            TransportSummary: "公网 IPv6 点对点直连 · 零中转",
            StartedAtUtc: DateTime.UtcNow);

        ActiveHostSession = session;
        return session;
    }

    private async Task<HostedRoomSession> StartHostPinggyRelayAsync(
        int localMcPort,
        string worldName,
        bool offlineCompatible,
        CancellationToken ct)
    {
        var sshPath = FindWindowsSshExe();
        if (string.IsNullOrEmpty(sshPath))
            throw new InvalidOperationException("未检测到 Windows 内置 OpenSSH (ssh.exe)。");

        int inspectPort = GetFreeTcpPort();
        var askPass = Path.Combine(Path.GetTempPath(), $"aethermc_ask_{Guid.NewGuid():N}.cmd");
        await File.WriteAllTextAsync(askPass, "@echo.", Encoding.ASCII, ct);
        _tempAskPassPath = askPass;

        // free.pinggy.io with -T connects cleanly directly from China without PTY disconnect resets (a.pinggy.io as fallback)
        string[] relayHosts = ["tcp@free.pinggy.io", "tcp@a.pinggy.io"];
        string? publicEndpoint = null;
        string lastErr = "";
        Process? proc = null;

        using var localHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        foreach (var relayHost in relayHosts)
        {
            ct.ThrowIfCancellationRequested();
            var args = $"-p 443 -T -o StrictHostKeyChecking=no -o UserKnownHostsFile=NUL -o PubkeyAuthentication=no -o ConnectTimeout=7 -o ServerAliveInterval=25 -o ServerAliveCountMax=3 -o ExitOnForwardFailure=yes -R0:127.0.0.1:{localMcPort} -L{inspectPort}:localhost:4300 {relayHost}";

            var psi = new ProcessStartInfo
            {
                FileName = sshPath,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true
            };
            psi.Environment["SSH_ASKPASS"] = askPass;
            psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";
            psi.Environment["DISPLAY"] = "none";

            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stderrBuf = new StringBuilder();
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderrBuf) stderrBuf.AppendLine(e.Data); };
            p.OutputDataReceived += (_, _) => { };

            if (!p.Start())
                throw new InvalidOperationException("无法启动内置联机隧道进程。");

            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _hostProcess = p;
            proc = p;

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (p.HasExited)
                {
                    lock (stderrBuf) lastErr = stderrBuf.ToString().Trim();
                    break;
                }

                try
                {
                    var json = await localHttp.GetStringAsync($"http://127.0.0.1:{inspectPort}/urls", ct);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("urls", out var urlsEl) && urlsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var u in urlsEl.EnumerateArray())
                        {
                            var s = u.GetString();
                            if (!string.IsNullOrWhiteSpace(s) && s.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
                            {
                                publicEndpoint = s["tcp://".Length..].Trim();
                                break;
                            }
                        }
                    }
                    if (!string.IsNullOrEmpty(publicEndpoint)) break;
                }
                catch { }

                await Task.Delay(350, ct);
            }

            if (!string.IsNullOrEmpty(publicEndpoint))
                break;

            KillAndDisposeProcess(p);
            _hostProcess = null;
            proc = null;
        }

        CleanupTempAskPass();

        if (string.IsNullOrEmpty(publicEndpoint) || proc == null)
        {
            StopHostRoom();
            throw new InvalidOperationException($"公网中转连接失败：{(string.IsNullOrWhiteSpace(lastErr) ? "远程中转未响应，建议切换至「国内 P2P」模式" : lastErr)}");
        }

        int colon = publicEndpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(publicEndpoint[(colon + 1)..], out int pubPort))
        {
            StopHostRoom();
            throw new InvalidOperationException($"无法解析中转地址：{publicEndpoint}");
        }

        var pubHost = publicEndpoint[..colon];
        var inviteCode = EncodeInviteCode(pubHost, pubPort, offlineCompatible);
        var lanIp = GetPrimaryLocalLanIp() ?? "127.0.0.1";
        var displayName = string.IsNullOrWhiteSpace(worldName) ? $"我的联机房间 ({localMcPort})" : worldName.Trim();

        var session = new HostedRoomSession(
            Mode: FriendRoomTransportMode.PublicRelay,
            InviteCode: inviteCode,
            PublicAddress: publicEndpoint,
            LocalLanAddress: $"{lanIp}:{localMcPort}",
            LocalPort: localMcPort,
            WorldName: displayName,
            OfflineCompatible: offlineCompatible,
            TransportSummary: "免下载公网中转 (443)",
            StartedAtUtc: DateTime.UtcNow);

        ActiveHostSession = session;
        proc.Exited += (_, _) =>
        {
            if (ActiveHostSession != null && ReferenceEquals(_hostProcess, proc))
            {
                ActiveHostSession = null;
                HostTunnelUnexpectedlyStopped?.Invoke("免费公网中转已断开，可点击「刷新线路」重连或切换至国内 P2P。");
            }
        };
        return session;
    }

    public void StopHostRoom()
    {
        ActiveHostSession = null;
        try { _hostIpv6Cts?.Cancel(); } catch { }
        _hostIpv6Cts = null;
        try { _hostIpv6Listener?.Stop(); } catch { }
        _hostIpv6Listener = null;

        var p = _hostProcess;
        _hostProcess = null;
        KillAndDisposeProcess(p);
        CleanupTempAskPass();
    }

    private void CleanupTempAskPass()
    {
        var path = _tempAskPassPath;
        _tempAskPassPath = null;
        if (!string.IsNullOrEmpty(path))
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    #endregion

    #region 5. Guest Join (Auto-Detects EasyTier P2P / IPv6 Direct / Public Relay + LAN Re-Broadcast)

    public async Task<JoinedRoomSession> JoinRoomAsync(
        DecodedRoomInvite target,
        CryptoStorageService? storage = null,
        DownloadEngine? downloader = null,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        StopJoinedRoom();

        var cts = new CancellationTokenSource();
        _guestCts = cts;

        if (target.Mode == FriendRoomTransportMode.EasyTierP2P)
        {
            var exePath = await EnsureEasyTierBinaryAsync(
                storage ?? throw new ArgumentNullException(nameof(storage)),
                downloader ?? throw new ArgumentNullException(nameof(downloader)),
                progress,
                ct);

            int localGuestPort = GetFreeTcpPort();
            int rpcPort = GetFreeTcpPort();
            int listenPort = GetFreeTcpPort();
            var relays = target.P2PRelays != null && target.P2PRelays.Count > 0
                ? target.P2PRelays
                : BuiltInChinaEasyTierRelays.Take(2).ToList();

            var argList = new List<string>
            {
                "--no-tun",
                "--compression=zstd",
                "--multi-thread",
                "--latency-first",
                "--enable-kcp-proxy",
                "-d",
                "--tcp-whitelist=0",
                "--udp-whitelist=0",
                "--network-name", target.P2PNetworkName ?? "aethermc-room",
                "--network-secret", target.P2PNetworkSecret ?? "aethermc",
                $"--port-forward=tcp://127.0.0.1:{localGuestPort}/{EasyTierHostVirtualIp}:{target.Port}",
                "-l", $"tcp://0.0.0.0:{listenPort}",
                "-l", $"udp://0.0.0.0:{listenPort}",
                "-r", rpcPort.ToString()
            };
            foreach (var r in relays)
            {
                argList.Add("-p");
                argList.Add(r);
            }

            var proc = StartHiddenProcess(exePath, argList, out var stderrBuf);
            _guestEasyTierProcess = proc;

            // Wait for EasyTier port-forward to bind locally (usually < 1.2s)
            await Task.Delay(1500, ct);
            if (proc.HasExited)
            {
                int code = proc.ExitCode;
                string err;
                lock (stderrBuf) err = stderrBuf.ToString().Trim();
                StopJoinedRoom();
                throw new InvalidOperationException($"EasyTier 加入房间失败：{(string.IsNullOrWhiteSpace(err) ? $"退出码 {code}" : err)}");
            }

            _ = Task.Run(() => RunGuestLanBroadcastAsync("国内 P2P 好友房间", localGuestPort, cts.Token), cts.Token);
            var p2pSession = new JoinedRoomSession(target, localGuestPort, $"127.0.0.1:{localGuestPort}");
            ActiveJoinedSession = p2pSession;
            return p2pSession;
        }

        // IPv6 Direct or Public Relay: pure-C# local TCP bridge (127.0.0.1:localPort -> remote) + LAN re-broadcast
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        _guestListener = listener;

        _ = Task.Run(() => RunTcpBridgeLoopAsync(listener, target.Host, target.Port, cts.Token), cts.Token);
        _ = Task.Run(() => RunGuestLanBroadcastAsync(target.Host, localPort, cts.Token), cts.Token);

        var session = new JoinedRoomSession(target, localPort, $"127.0.0.1:{localPort}");
        ActiveJoinedSession = session;
        return session;
    }

    public void StopJoinedRoom()
    {
        ActiveJoinedSession = null;
        try { _guestCts?.Cancel(); } catch { }
        _guestCts = null;
        try { _guestListener?.Stop(); } catch { }
        _guestListener = null;

        var p = _guestEasyTierProcess;
        _guestEasyTierProcess = null;
        KillAndDisposeProcess(p);
    }

    private static async Task RunTcpBridgeLoopAsync(TcpListener listener, string remoteHost, int remotePort, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? localClient = null;
            try
            {
                localClient = await listener.AcceptTcpClientAsync(ct);
                var clientCopy = localClient;
                _ = Task.Run(async () =>
                {
                    using (clientCopy)
                    using (var remote = new TcpClient())
                    {
                        try
                        {
                            clientCopy.NoDelay = true;
                            remote.NoDelay = true;
                            await remote.ConnectAsync(remoteHost, remotePort, ct);
                            await using var ls = clientCopy.GetStream();
                            await using var rs = remote.GetStream();
                            var up = ls.CopyToAsync(rs, 16384, ct);
                            var down = rs.CopyToAsync(ls, 16384, ct);
                            await Task.WhenAny(up, down);
                        }
                        catch { }
                    }
                }, ct);
            }
            catch (OperationCanceledException) { break; }
            catch { localClient?.Dispose(); }
        }
    }

    private static async Task RunGuestLanBroadcastAsync(string label, int localPort, CancellationToken ct)
    {
        using var udp = new UdpClient();
        var endpoint = new IPEndPoint(IPAddress.Parse(LanMulticastIp), LanMulticastPort);
        var payload = Encoding.UTF8.GetBytes($"[MOTD]{SelfBroadcastMarker} {label}[/MOTD][AD]{localPort}[/AD]");

        while (!ct.IsCancellationRequested)
        {
            try { await udp.SendAsync(payload, payload.Length, endpoint); } catch { }
            try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { break; }
        }
    }

    #endregion

    #region 6. One-Click Official + Offline Mixed Play Mod Helper

    private static readonly string[] KnownOfflineLanModMarkers =
    [
        "lan-server-properties",
        "lanserverproperties",
        "mcwifipnp",
        "customlan",
        "custom-lan"
    ];

    public static bool IsOfflineLanHelperInstalled(LocalVersionInfo? version)
    {
        if (version == null) return false;
        var modsDir = Path.Combine(version.GameDirectory, "mods");
        if (!Directory.Exists(modsDir)) return false;

        foreach (var file in Directory.EnumerateFiles(modsDir, "*.jar"))
        {
            var fn = Path.GetFileName(file);
            if (KnownOfflineLanModMarkers.Any(m => fn.Contains(m, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    public static async Task<string> InstallOfflineLanHelperModAsync(
        ModrinthService modrinth,
        LocalVersionInfo version,
        bool enableChunked,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (version.LoaderType == ModLoaderType.Vanilla || version.LoaderType == ModLoaderType.OptiFine)
            throw new InvalidOperationException("原版核心无法直接加载离线互通插件，请先在「下载 → 游戏版本」安装一个带 Fabric / NeoForge / Forge 加载器的版本。");

        var loaderSlug = version.ModrinthLoaderSlug;
        string[] candidateSlugs = ["mcwifipnp", "lan-server-properties"];

        foreach (var slug in candidateSlugs)
        {
            var versions = await modrinth.GetProjectVersionsAsync(slug, version.MinecraftVersion, loaderSlug, ct);
            var best = versions.FirstOrDefault(v => v.PrimaryFile != null);
            if (best != null)
            {
                await modrinth.InstallResourceAsync(
                    best,
                    "mod",
                    version,
                    installDependencies: true,
                    maxConcurrency: 8,
                    enableChunked: enableChunked,
                    progress: progress,
                    ct: ct);
                return slug == "mcwifipnp" ? "LAN World Plug-n-Play (局域网离线互通)" : "LAN Server Properties (局域网离线互通)";
            }
        }

        throw new InvalidOperationException($"Modrinth 暂未收录适配 {version.MinecraftVersion} ({version.ShortLoaderName}) 的局域网离线互通组件。");
    }

    #endregion

    #region Helpers

    private static Process StartHiddenProcess(string exePath, IEnumerable<string> args, out StringBuilder stderrBuf)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var buf = new StringBuilder();
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (buf) buf.AppendLine(e.Data); };
        proc.OutputDataReceived += (_, _) => { };

        if (!proc.Start())
            throw new InvalidOperationException($"无法启动进程: {Path.GetFileName(exePath)}");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        stderrBuf = buf;
        return proc;
    }

    private static void KillAndDisposeProcess(Process? p)
    {
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        try { p.Dispose(); } catch { }
    }

    private static string GenerateShortToken(int length)
    {
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];
        for (int i = 0; i < length; i++) chars[i] = alphabet[bytes[i] % alphabet.Length];
        return new string(chars);
    }

    private static string? FindWindowsSshExe()
    {
        var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (File.Exists(sys32)) return sys32;

        var sysNative = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative", "OpenSSH", "ssh.exe");
        if (File.Exists(sysNative)) return sysNative;

        return "ssh.exe";
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public static string? GetPrimaryLocalLanIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description;
                if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VMware", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    public static string? GetPrimaryGlobalIpv6()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var desc = ni.Description;
                if (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VMware", StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    var ip = ua.Address;
                    if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || IPAddress.IsLoopback(ip)) continue;
                    var bytes = ip.GetAddressBytes();
                    // Filter ULA (fc00::/7) and Teredo (2001:0000::/32)
                    if ((bytes[0] & 0xFE) == 0xFC) continue;
                    if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) continue;
                    if (ua.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                        return ip.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        StopLanScanning();
        StopHostRoom();
        StopJoinedRoom();
    }

    #endregion
}
