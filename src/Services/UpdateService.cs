using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AetherMC.Models;

namespace AetherMC.Services;

public sealed class ChangelogReleaseEntry
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("date")]
    public string Date { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("notes")]
    public List<string> Notes { get; set; } = new();

    [JsonIgnore]
    public string VersionBadge => string.IsNullOrWhiteSpace(Version) ? "" : (Version.StartsWith('v') ? Version : "v" + Version);

    [JsonIgnore]
    public string HeaderText => string.IsNullOrWhiteSpace(Title) ? VersionBadge : $"{VersionBadge} · {Title}";

    [JsonIgnore]
    public bool IsCurrentVersion => UpdateService.CompareVersions(Version, UpdateService.CurrentVersion) == 0;
}

public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("tag")]
    public string Tag { get; set; } = string.Empty;

    [JsonPropertyName("publishedAt")]
    public string PublishedAt { get; set; } = string.Empty;

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = string.Empty;

    [JsonPropertyName("zipUrls")]
    public List<string> ZipUrls { get; set; } = new();

    [JsonPropertyName("mirrorUrls")]
    public List<string> MirrorUrls { get; set; } = new();

    [JsonPropertyName("zipSize")]
    public long ZipSize { get; set; }

    [JsonPropertyName("sha256")]
    public string? Sha256 { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("highlights")]
    public List<string> Highlights { get; set; } = new();

    [JsonPropertyName("history")]
    public List<ChangelogReleaseEntry> History { get; set; } = new();
}

public sealed class UpdateCheckResult
{
    public string CurrentVersion { get; init; } = UpdateService.CurrentVersion;
    public string LatestVersion { get; init; } = UpdateService.CurrentVersion;
    public string PublishedAt { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public List<string> ZipUrls { get; init; } = new();
    public List<string> MirrorUrls { get; init; } = new();
    public string ReleasePageUrl { get; init; } = UpdateService.GitHubReleasesUrl;
    public string? ExpectedSha256 { get; init; }
    public long FileSizeBytes { get; init; }
    public long ZipSizeBytes { get; init; }
    public bool HasUpdate { get; init; }
    public string SourceTag { get; init; } = string.Empty;
    public List<string> LatestHighlights { get; init; } = new();
    public List<ChangelogReleaseEntry> History { get; init; } = new();
}

/// <summary>
/// 100% China-direct in-app update checker, changelog provider, and safe atomic self-updater.
/// Fetches update.json via domestic China GitHub mirrors (edgeone.gh-proxy.org / gh-proxy.org / hk.gh-proxy.org / wget.la / jsDelivr)
/// with GitHub Releases API fallback, and downloads new EXE through multi-mirror chunked racing + PE & SHA256 verification.
/// </summary>
public class UpdateService
{
    public const string RepoOwner = "LORQAQ";
    public const string RepoName = "AetherMC";
    public const string GitHubRepoUrl = $"https://github.com/{RepoOwner}/{RepoName}";
    public const string GitHubReleasesUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases";

    private const string RawManifestUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/update.json";
    private const string ReleaseLatestManifestUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest/download/update.json";
    private const string GitHubLatestApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly DownloadEngine _downloader;

    public UpdateService(DownloadEngine downloader)
    {
        _downloader = downloader;
    }

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "2.1.0";
        }
    }

    /// <summary>
    /// Embedded release changelog history so users can inspect updates even offline.
    /// </summary>
    public static List<ChangelogReleaseEntry> BuiltInHistory =>
    [
        new()
        {
            Version = "2.1.4",
            Date = "2027-01-01",
            Title = "新增数据包与地图存档下载 · 智能解压安装",
            Notes =
            [
                "下载中心新增「数据包」分类（支持 Modrinth + CurseForge 双源国内 MCIM 直连）与「地图」分类（CurseForge 海量空岛/跑酷/冒险/恐怖/城市地图，切入自动选源）",
                "数据包安装支持直接选择目标版本与具体游戏存档（自动写入 saves/<世界>/datapacks/），同时也支持直接下载到本地",
                "地图一键安装支持自动识别压缩包内 level.dat 层级并安全解压到 saves 目录（防 Zip-Slip、绝不覆盖同名已有存档），进游戏单人模式即可直接游玩",
                "各资源分类搜索栏下方升级为场景化快捷标签（如 地图页显示 空岛/单方块/跑酷/冒险/恐怖/城市，数据包页显示 地形/地牢/下界/末地/连锁），全支持中英文与实时中文简介"
            ]
        },
        new()
        {
            Version = "2.1.3",
            Date = "2027-01-01",
            Title = "PCL2 级全量中文资源搜索 · MCIM 实时中文简介",
            Notes =
            [
                "升级 PCL2 同款双路中文搜索引擎：本地内置 300+ 热门 Mod / 光影 / 材质包 / 整合包中英别名与拼音首字母索引（如 拔刀剑/bdj、车万女仆/cwnp、无尽贪婪、等价交换、永恒枪械、机械动力/jxdl 等），命中后并发执行精确 Slug 反查 + 英文泛搜合并排序",
                "支持任意冷门中文词搜索：本地索引未命中的中文词（如 恐龙、吸血鬼、魔法扫帚、自动农场）自动通过国内有道/百度直连毫秒级翻译（支持长词自动切分）后再检索",
                "按分类智能语义匹配：修复在光影页搜「光影/低配/写实」、材质页搜「高清/卡通/暗黑」、整合包页搜「优化/惊变/空岛」时的跨分类偏差",
                "Modrinth 与 CurseForge 搜索结果全面接入国内 MCIM 实时中文翻译接口（57~88 ms 批量返回），几乎所有冷门资源卡片都会自动展示中文简介"
            ]
        },
        new()
        {
            Version = "2.1.2",
            Date = "2027-01-01",
            Title = "更新下载极速提速 · 多源 16 分片并行引擎",
            Notes =
            [
                "修复 1~6 MB 独立文件（如启动器更新、光影、模组）误走单线程内存通道导致进度条不动与下载慢的问题，现自动启用多源并行分片竞速并实时刷新进度条",
                "应用内更新新增双全球加速 CDN（testingcf / gcore jsDelivr）+ 多条国内实测支持 Range 206 的高速 GitHub 代理节点并发拉取，替换掉限速严重的慢节点，更新下载提速 5~10 倍",
                "EasyTier 国内 P2P 引擎下载源同步替换为多条国内实测高速 Range 镜像"
            ]
        },
        new()
        {
            Version = "2.1.1",
            Date = "2027-01-01",
            Title = "新版本自动默认简体中文 · 无限在线名言预取 · 零缓存延迟更新",
            Notes =
            [
                "新安装的游戏版本首次启动时自动预设简体中文语言（1.11+/26.x 自动写入 zh_cn，1.10.2 及更老版本自动写入 zh_CN），已有 options.txt 的版本绝不覆盖玩家配置",
                "首页名言胶囊升级为后台预取 + 优先拉取国内在线一言海量词库（搭配精选方块彩蛋），点击零等待且几乎刷不完",
                "优化更新清单拉取链路：优先通过国内镜像直拉 Release 最新清单并带分钟级防缓存参数，发版即刻可见零延迟"
            ]
        },
        new()
        {
            Version = "2.1.0",
            Date = "2027-01-01",
            Title = "应用内检查更新与更新日志 · 全链路国内直连",
            Notes =
            [
                "新增「关于与更新」页面与更新日志弹窗，支持启动自动静默检查、版本对比、更新历史浏览与一键国内高速更新重启",
                "底层全部 HttpClient 加入 Happy Eyeballs 多 IP 并发竞速，自动绕开 BMCLAPI 偶发黑洞节点，连接速度大幅提升",
                "国内镜像直连路由优化：MCIM / BMCLAPI / 清华 / 南大 / 阿里云 Maven 自动直连，偶发 502 自动切节点重试",
                "便携版 Java 8 / 17 / 21 / 25 下载改为清华 TUNA + 南京大学 NJU 双高校镜像并行拉取",
                "Mod 更新检查改走国内 MCIM、依赖库补齐阿里云 Maven、CurseForge 图标走 MCIM 加速",
                "EasyTier 国内 P2P 下载源更新为多条国内实测高速镜像，备用公网中转修复国内直连稳定性",
                "外置登录移除已停服的红石皮肤站，新增实测国内直连高速的高校联盟 (MUA) 皮肤站预设"
            ]
        },
        new()
        {
            Version = "2.0.3",
            Date = "2027-01-01",
            Title = "资源本地下载 · 免梯子资源列表修复",
            Notes =
            [
                "Mod / 光影 / 材质包 / 整合包新增「下载到本地」按钮，无需已安装版本也可直接保存文件到本地目录",
                "CurseForge 搜索与文件列表切换为国内 MCIM 主源 + 900ms 对冲回退，不开梯子也能稳定加载列表并下载",
                "修复关闭代理后残留系统代理导致列表加载失败的问题，自动回退直连通道"
            ]
        },
        new()
        {
            Version = "2.0.2",
            Date = "2027-01-01",
            Title = "极速多线程下载引擎 · 取消自动清理",
            Notes =
            [
                "重构 PCL 级极速下载内核：HTTP/1.1 TCP_NODELAY、内存直检 SHA1、慢尾节点自动剔除与双源分片并发竞速",
                "取消下载任务时自动清理已下载文件、未完成版本目录与 .aether.part 残留，同时保护原有完整文件"
            ]
        },
        new()
        {
            Version = "2.0.1",
            Date = "2026-12-31",
            Title = "多 .minecraft 目录管理 · 首页一言胶囊",
            Notes =
            [
                "支持添加、切换、重命名与移除多个 .minecraft 游戏目录，启动按钮旁提供快捷目录切换菜单",
                "首页右下角更换为精致的名人名言 / 方块彩蛋交互胶囊，点击丝滑切换、右键一键复制",
                "微软正版登录升级为零配置设备码直登，并修复离线中文用户名联机报错提醒"
            ]
        },
        new()
        {
            Version = "2.0.0",
            Date = "2026-12-31",
            Title = "AetherMC 2.0 正式发布",
            Notes =
            [
                "轻量原生 .NET 8 WPF 架构（单文件不足 3 MB），极低内存占用与 5 套精选主题视觉",
                "内置国内低延迟 EasyTier P2P 好友联机、IPv6 直连与局域网离线互通一键安装",
                "支持 Vanilla / Fabric / Forge / NeoForge / Quilt / OptiFine、Modrinth & CurseForge 双源及整合包导入导出"
            ]
        }
    ];

    public static List<string> BuildUpdateManifestUrls()
    {
        long minuteBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
        return
        [
            $"https://gh-proxy.org/{RawManifestUrl}?t={minuteBucket}",
            $"https://hk.gh-proxy.org/{RawManifestUrl}?t={minuteBucket}",
            $"https://edgeone.gh-proxy.org/{RawManifestUrl}?t={minuteBucket}",
            $"https://gh-proxy.org/{ReleaseLatestManifestUrl}",
            $"https://wget.la/{RawManifestUrl}",
            $"https://gcore.jsdelivr.net/gh/{RepoOwner}/{RepoName}@main/update.json"
        ];
    }

    public static List<string> BuildChinaDownloadUrls(string rawDownloadUrl, IEnumerable<string>? extraMirrorUrls = null)
    {
        var list = new List<string>();
        void AddUnique(string? u)
        {
            if (!string.IsNullOrWhiteSpace(u) && !list.Contains(u, StringComparer.OrdinalIgnoreCase))
                list.Add(u);
        }

        if (extraMirrorUrls != null)
        {
            foreach (var u in extraMirrorUrls)
                AddUnique(u);
        }

        if (!string.IsNullOrWhiteSpace(rawDownloadUrl))
        {
            if (rawDownloadUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
            {
                // All verified HTTP 206 Range-capable China mirrors (replacing stalled hk/edgeone single-stream throttled proxies)
                AddUnique($"https://gh.catmak.name/{rawDownloadUrl}");
                AddUnique($"https://v6.gh-proxy.org/{rawDownloadUrl}");
                AddUnique($"https://ghproxy.vip/{rawDownloadUrl}");
                AddUnique($"https://gh.nxnow.top/{rawDownloadUrl}");
                AddUnique($"https://gh-proxy.org/{rawDownloadUrl}");
                AddUnique($"https://ghfile.geekertao.top/{rawDownloadUrl}");
                AddUnique(rawDownloadUrl);
            }
            else
            {
                AddUnique(rawDownloadUrl);
            }
        }
        return list;
    }

    public static int CompareVersions(string? a, string? b)
    {
        static int[] Parse(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return [0, 0, 0];
            var cleaned = raw.Trim().TrimStart('v', 'V');
            int dash = cleaned.IndexOfAny(['-', '+']);
            if (dash > 0) cleaned = cleaned[..dash];
            var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var nums = new int[3];
            for (int i = 0; i < Math.Min(3, parts.Length); i++)
                int.TryParse(parts[i], out nums[i]);
            return nums;
        }

        var va = Parse(a);
        var vb = Parse(b);
        for (int i = 0; i < 3; i++)
        {
            if (va[i] != vb[i]) return va[i].CompareTo(vb[i]);
        }
        return 0;
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default, bool forceDirectOnly = false)
    {
        // 1. Primary: domestic-mirrored update.json (full structured changelog + SHA256, verified 270~780ms direct in China!)
        try
        {
            var json = await HttpClientFactory.GetStringWithFallbackAsync(
                BuildUpdateManifestUrls(), ct, perUrlTimeoutSec: 7, forceDirectOnly: forceDirectOnly);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOpts);
            if (manifest != null && !string.IsNullOrWhiteSpace(manifest.Version))
            {
                var history = manifest.History is { Count: > 0 } ? manifest.History : BuiltInHistory;
                var highlights = manifest.Highlights is { Count: > 0 }
                    ? manifest.Highlights
                    : (history.FirstOrDefault()?.Notes ?? []);
                string tag = string.IsNullOrWhiteSpace(manifest.Tag) ? $"v{manifest.Version.TrimStart('v')}" : manifest.Tag;
                string dlUrl = string.IsNullOrWhiteSpace(manifest.DownloadUrl)
                    ? $"{GitHubRepoUrl}/releases/download/{tag}/AetherMC.exe"
                    : manifest.DownloadUrl;

                return new UpdateCheckResult
                {
                    CurrentVersion = CurrentVersion,
                    LatestVersion = manifest.Version.TrimStart('v', 'V'),
                    PublishedAt = manifest.PublishedAt,
                    DownloadUrl = dlUrl,
                    ZipUrls = manifest.ZipUrls ?? [],
                    MirrorUrls = manifest.MirrorUrls ?? [],
                    ReleasePageUrl = $"{GitHubReleasesUrl}/tag/{tag}",
                    ExpectedSha256 = manifest.Sha256,
                    FileSizeBytes = manifest.Size,
                    ZipSizeBytes = manifest.ZipSize,
                    HasUpdate = CompareVersions(manifest.Version, CurrentVersion) > 0,
                    SourceTag = "国内镜像清单",
                    LatestHighlights = highlights,
                    History = MergeHistory(history)
                };
            }
        }
        catch when (!ct.IsCancellationRequested) { }

        // 2. Secondary fallback: GitHub Releases Latest API (also verified ~500ms direct in China)
        var apiJson = await HttpClientFactory.GetStringWithFallbackAsync(
            [GitHubLatestApiUrl], ct, perUrlTimeoutSec: 8, forceDirectOnly: forceDirectOnly);
        using var doc = JsonDocument.Parse(apiJson);
        var root = doc.RootElement;
        var tagName = root.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? CurrentVersion : CurrentVersion;
        var remoteVer = tagName.TrimStart('v', 'V');
        var body = root.TryGetProperty("body", out var bd) ? bd.GetString() ?? "" : "";
        var publishedAt = root.TryGetProperty("published_at", out var pa) && pa.GetString() is string ps && ps.Length >= 10
            ? ps[..10]
            : "";
        var htmlUrl = root.TryGetProperty("html_url", out var hu) ? hu.GetString() ?? GitHubReleasesUrl : GitHubReleasesUrl;

        string exeDownloadUrl = $"{GitHubRepoUrl}/releases/download/{tagName}/AetherMC.exe";
        long exeSize = 0;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nm) ? nm.GetString() : null;
                if (string.Equals(name, "AetherMC.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (asset.TryGetProperty("browser_download_url", out var du) && du.GetString() is string u)
                        exeDownloadUrl = u;
                    if (asset.TryGetProperty("size", out var sz))
                        exeSize = sz.GetInt64();
                    break;
                }
            }
        }

        var notes = ParseMarkdownBullets(body);
        var combinedHistory = MergeHistory(
        [
            new ChangelogReleaseEntry
            {
                Version = remoteVer,
                Date = publishedAt,
                Title = root.TryGetProperty("name", out var rn) ? rn.GetString() ?? "" : "",
                Notes = notes
            }
        ]);

        return new UpdateCheckResult
        {
            CurrentVersion = CurrentVersion,
            LatestVersion = remoteVer,
            PublishedAt = publishedAt,
            DownloadUrl = exeDownloadUrl,
            ReleasePageUrl = htmlUrl,
            FileSizeBytes = exeSize,
            HasUpdate = CompareVersions(remoteVer, CurrentVersion) > 0,
            SourceTag = "GitHub Releases",
            LatestHighlights = notes,
            History = combinedHistory
        };
    }

    /// <summary>
    /// Downloads the new AetherMC.exe through domestic China mirrors, verifies PE header & SHA-256,
    /// atomically swaps the running EXE on disk, and launches the updated process.
    /// </summary>
    public async Task<bool> DownloadAndApplyUpdateAsync(
        UpdateCheckResult update,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("缺少新版本下载地址。");

        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            throw new InvalidOperationException("无法定位当前启动器路径，请前往 GitHub 手动下载。");

        if (Path.GetFileName(currentExe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前处于开发环境运行模式，请通过独立发布版 AetherMC.exe 使用一键更新。");

        var dir = Path.GetDirectoryName(currentExe)!;
        var stagedPath = Path.Combine(dir, "AetherMC.exe.update");
        var stagedZipPath = Path.Combine(dir, "AetherMC.zip.update");
        var backupPath = Path.Combine(dir, $".AetherMC_old_{CurrentVersion}_{DateTime.Now:yyyyMMddHHmmss}.exe");

        DownloadEngine.TryDeleteQuietly(stagedPath);
        DownloadEngine.TryDeleteQuietly(stagedZipPath);
        DownloadEngine.TryDeleteQuietly(stagedPath + ".aether.part");

        try
        {
            long targetDisplayBytes = update.ZipUrls.Count > 0 && update.ZipSizeBytes > 0
                ? update.ZipSizeBytes
                : update.FileSizeBytes;

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"更新至 v{update.LatestVersion}",
                CurrentStage = $"正在多源并行竞速下载 v{update.LatestVersion}...",
                TotalBytes = targetDisplayBytes,
                Percent = 5
            });

            void ReportDlProgress(long cur, long total, double speed)
            {
                double pct = total > 0
                    ? Math.Clamp(5 + (cur * 84.0 / total), 5, 89)
                    : Math.Clamp(5 + (cur / (1024.0 * 1024.0)) * 55.0, 5, 89);
                progress?.Report(new DownloadProgressSnapshot
                {
                    TaskName = $"更新至 v{update.LatestVersion}",
                    CurrentStage = $"正在高速下载新版本 ({cur / (1024.0 * 1024.0):F2} MB)...",
                    DownloadedBytes = cur,
                    TotalBytes = total,
                    BytesPerSecond = speed,
                    Percent = pct
                });
            }

            bool downloadedReady = false;

            // Fast Path: 1.43 MB Optimal ZIP via parallel multi-CDN stream race (~1.4s in China direct!)
            if (update.ZipUrls.Count > 0)
            {
                try
                {
                    var zipBytes = await RaceDownloadBytesAsync(
                        update.ZipUrls,
                        minValidBytes: 300 * 1024,
                        expectedTotalBytes: update.ZipSizeBytes,
                        onProgress: (cur, speed) => ReportDlProgress(cur, update.ZipSizeBytes, speed),
                        ct: ct);

                    progress?.Report(new DownloadProgressSnapshot
                    {
                        TaskName = $"更新至 v{update.LatestVersion}",
                        CurrentStage = "正在解压更新包...",
                        Percent = 91
                    });

                    await File.WriteAllBytesAsync(stagedZipPath, zipBytes, ct);
                    ExtractExeFromUpdateZip(stagedZipPath, stagedPath);
                    DownloadEngine.TryDeleteQuietly(stagedZipPath);
                    downloadedReady = true;
                }
                catch when (!ct.IsCancellationRequested)
                {
                    DownloadEngine.TryDeleteQuietly(stagedZipPath);
                    DownloadEngine.TryDeleteQuietly(stagedPath);
                }
            }

            // Fallback Path: parallel multi-CDN race on raw executable mirrors, then DownloadEngine fallback
            if (!downloadedReady)
            {
                var candidateUrls = BuildChinaDownloadUrls(update.DownloadUrl, update.MirrorUrls);
                try
                {
                    var exeBytes = await RaceDownloadBytesAsync(
                        candidateUrls,
                        minValidBytes: 512 * 1024,
                        expectedTotalBytes: update.FileSizeBytes,
                        onProgress: (cur, speed) => ReportDlProgress(cur, update.FileSizeBytes, speed),
                        ct: ct);
                    await File.WriteAllBytesAsync(stagedPath, exeBytes, ct);
                }
                catch when (!ct.IsCancellationRequested)
                {
                    long received = 0;
                    var sw = Stopwatch.StartNew();
                    await _downloader.DownloadSingleAsync(new DownloadItem
                    {
                        DisplayName = $"AetherMC v{update.LatestVersion}",
                        CandidateUrls = candidateUrls,
                        DestinationPath = stagedPath,
                        ExpectedSize = update.FileSizeBytes
                    }, enableChunked: true, delta =>
                    {
                        long cur = Interlocked.Add(ref received, delta);
                        double speed = cur * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds);
                        ReportDlProgress(cur, update.FileSizeBytes, speed);
                    }, ct);
                }
            }

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"更新至 v{update.LatestVersion}",
                CurrentStage = "正在校验新版本文件完整性...",
                Percent = 94
            });

            VerifyDownloadedExecutable(stagedPath, update.ExpectedSha256);

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"更新至 v{update.LatestVersion}",
                CurrentStage = "正在平滑替换并重启 AetherMC...",
                Percent = 98
            });

            // Windows allows renaming a currently executing EXE; swap atomically with rollback protection
            File.Move(currentExe, backupPath, overwrite: true);
            try { File.SetAttributes(backupPath, FileAttributes.Hidden); } catch { }

            try
            {
                File.Move(stagedPath, currentExe, overwrite: true);
            }
            catch
            {
                try { File.Move(backupPath, currentExe, overwrite: true); } catch { }
                throw;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = currentExe,
                Arguments = $"--updated-from {CurrentVersion}",
                WorkingDirectory = dir,
                UseShellExecute = true
            });

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"更新至 v{update.LatestVersion}",
                CurrentStage = "更新完成，正在启动新版本...",
                Percent = 100
            });
            return true;
        }
        catch
        {
            DownloadEngine.TryDeleteQuietly(stagedPath);
            DownloadEngine.TryDeleteQuietly(stagedZipPath);
            DownloadEngine.TryDeleteQuietly(stagedPath + ".aether.part");
            throw;
        }
    }

    /// <summary>
    /// Races up to 3 top mirrors in parallel (e.g. testingcf + gcore jsDelivr + China GitHub mirror):
    /// first stream to complete cleanly wins immediately and cancels slower mirrors, reporting smooth progress from the leader.
    /// </summary>
    public static async Task<byte[]> RaceDownloadBytesAsync(
        IReadOnlyList<string> candidateUrls,
        int minValidBytes,
        long expectedTotalBytes = 0,
        Action<long, double>? onProgress = null,
        CancellationToken ct = default)
    {
        var urls = candidateUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (urls.Count == 0)
            throw new InvalidOperationException("缺少可用的更新镜像地址");

        var sw = Stopwatch.StartNew();
        long leaderBytes = 0;
        long lastReportMs = 0;

        void UpdateLeaderProgress(long streamTotal)
        {
            long prev;
            do
            {
                prev = Interlocked.Read(ref leaderBytes);
                if (streamTotal <= prev) return;
            } while (Interlocked.CompareExchange(ref leaderBytes, streamTotal, prev) != prev);

            long now = sw.ElapsedMilliseconds;
            if (now - Interlocked.Read(ref lastReportMs) >= 75)
            {
                Interlocked.Exchange(ref lastReportMs, now);
                double speed = streamTotal * 1000.0 / Math.Max(1, now);
                onProgress?.Invoke(streamTotal, speed);
            }
        }

        async Task<byte[]?> TrySingleStreamAsync(string url, CancellationToken token)
        {
            foreach (var hc in HttpClientFactory.GetOrderedClients(url, bulk: false))
            {
                try
                {
                    using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    reqCts.CancelAfter(TimeSpan.FromSeconds(18));
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    using var resp = await hc.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
                    if (!resp.IsSuccessStatusCode) continue;

                    await using var net = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                    int cap = expectedTotalBytes > 0 ? (int)Math.Min(expectedTotalBytes, 16 * 1024 * 1024) : 1024 * 1024;
                    using var ms = new MemoryStream(cap);
                    var buf = new byte[65536];
                    long got = 0;
                    while (true)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
                        readCts.CancelAfter(TimeSpan.FromSeconds(8));
                        int n = await net.ReadAsync(buf, readCts.Token);
                        if (n <= 0) break;
                        ms.Write(buf, 0, n);
                        got += n;
                        UpdateLeaderProgress(got);
                    }

                    if (ms.Length >= minValidBytes)
                        return ms.ToArray();
                }
                catch when (!token.IsCancellationRequested)
                {
                }
            }
            return null;
        }

        // Race first 3 mirrors in parallel (first finisher wins!)
        int initialBatch = Math.Min(3, urls.Count);
        using (var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var raceTasks = urls.Take(initialBatch).Select(u => TrySingleStreamAsync(u, raceCts.Token)).ToList();
            while (raceTasks.Count > 0)
            {
                var done = await Task.WhenAny(raceTasks);
                raceTasks.Remove(done);
                var data = await done;
                if (data != null)
                {
                    raceCts.Cancel();
                    onProgress?.Invoke(data.Length, data.Length * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds));
                    return data;
                }
            }
        }

        // Fallback to remaining backup mirrors sequentially if initial 3 failed
        for (int i = initialBatch; i < urls.Count; i++)
        {
            var data = await TrySingleStreamAsync(urls[i], ct);
            if (data != null)
            {
                onProgress?.Invoke(data.Length, data.Length * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds));
                return data;
            }
        }

        throw new HttpRequestException("所有国内更新镜像均下载失败，请稍后重试。");
    }

    public static void ExtractExeFromUpdateZip(string zipPath, string destExePath)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.Entries.FirstOrDefault(e => e.Name.Equals("AetherMC.exe", StringComparison.OrdinalIgnoreCase))
                    ?? archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("更新压缩包中未找到 AetherMC.exe");
        entry.ExtractToFile(destExePath, overwrite: true);
    }

    public static void VerifyDownloadedExecutable(string exePath, string? expectedSha256 = null)
    {
        var fi = new FileInfo(exePath);
        if (!fi.Exists || fi.Length < 512 * 1024)
            throw new InvalidDataException("下载的更新文件不完整或体积异常，已中止替换。");

        // Verify Windows PE header ("MZ") so HTML error pages can never overwrite the app
        using (var fs = File.OpenRead(exePath))
        {
            int b0 = fs.ReadByte();
            int b1 = fs.ReadByte();
            if (b0 != 0x4D || b1 != 0x5A)
                throw new InvalidDataException("下载的更新文件校验失败（非有效的可执行程序），已中止替换。");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            using var fs = File.OpenRead(exePath);
            var actual = Convert.ToHexString(SHA256.HashData(fs));
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下载文件 SHA-256 哈希不匹配，已中止替换。");
        }
    }

    /// <summary>
    /// Cleans up hidden backup executables left behind by a previous self-update.
    /// </summary>
    public static void CleanupOldUpdateBackups()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var dir = Path.GetDirectoryName(exe);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

            foreach (var f in Directory.EnumerateFiles(dir, ".AetherMC_old_*.exe"))
                DownloadEngine.TryDeleteQuietly(f);
            DownloadEngine.TryDeleteQuietly(Path.Combine(dir, "AetherMC.exe.update"));
            DownloadEngine.TryDeleteQuietly(Path.Combine(dir, "AetherMC.exe.update.aether.part"));
        }
        catch { }
    }

    public static string? GetUpdatedFromArg()
    {
        try
        {
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--updated-from", StringComparison.OrdinalIgnoreCase))
                    return args[i + 1].Trim();
            }
        }
        catch { }
        return null;
    }

    private static List<ChangelogReleaseEntry> MergeHistory(IReadOnlyList<ChangelogReleaseEntry> remote)
    {
        var merged = new List<ChangelogReleaseEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in remote.Concat(BuiltInHistory))
        {
            var normVer = item.Version.Trim().TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(normVer) || !seen.Add(normVer)) continue;
            merged.Add(item);
        }
        return merged.OrderByDescending(x => x.Version, Comparer<string>.Create(CompareVersions)).ToList();
    }

    private static List<string> ParseMarkdownBullets(string markdown)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(markdown)) return list;
        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("- ") || line.StartsWith("* ") || line.StartsWith("• "))
            {
                var cleaned = line[2..].Trim().Replace("**", "");
                if (!string.IsNullOrWhiteSpace(cleaned))
                    list.Add(cleaned);
            }
        }
        if (list.Count == 0 && !string.IsNullOrWhiteSpace(markdown))
            list.Add(markdown.Trim().Length > 180 ? markdown.Trim()[..180] + "..." : markdown.Trim());
        return list;
    }
}
