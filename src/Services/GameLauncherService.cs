using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AetherMC.Models;

namespace AetherMC.Services;

public class GameLauncherService
{
    private readonly VersionService _versionService;
    private readonly GameInstallerService _installer;
    private readonly AuthService _authService;
    private readonly MirrorService _mirror;
    private readonly DownloadEngine _downloader;
    private readonly CryptoStorageService _storage;

    private Process? _runningProcess;
    private readonly Queue<string> _logRing = new(2048);
    private readonly object _logLock = new();
    private const int MaxLogLines = 2000;

    public bool IsGameRunning => _runningProcess != null && !_runningProcess.HasExited;

    public event Action<string, bool>? LogLineReceived; // (line, isError)
    public event Action<int, CrashDiagnosis?>? GameExited;

    public GameLauncherService(
        VersionService versionService,
        GameInstallerService installer,
        AuthService authService,
        MirrorService mirror,
        DownloadEngine downloader,
        CryptoStorageService storage)
    {
        _versionService = versionService;
        _installer = installer;
        _authService = authService;
        _mirror = mirror;
        _downloader = downloader;
        _storage = storage;
    }

    public IReadOnlyList<string> GetRecentLogs()
    {
        lock (_logLock) return _logRing.ToList();
    }

    public void ClearLogs()
    {
        lock (_logLock) _logRing.Clear();
    }

    public void KillRunningGame()
    {
        try
        {
            if (_runningProcess != null && !_runningProcess.HasExited)
                _runningProcess.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public async Task<Process> LaunchAsync(
        AppConfig config,
        LocalVersionInfo versionInfo,
        Account account,
        JavaRuntimeInfo javaRuntime,
        IProgress<DownloadProgressSnapshot>? progress = null,
        string? directServerAddress = null,
        CancellationToken ct = default)
    {
        if (IsGameRunning)
            throw new InvalidOperationException("当前已有 Minecraft 实例正在运行，请先关闭游戏或终止进程。");

        ClearLogs();

        // 1. Validate / Refresh Account token automatically
        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在验证账号会话...", Percent = 10 });
        string accessToken = "0";
        string userType = "legacy";

        if (account.Type == AccountType.Microsoft)
        {
            userType = "msa";
            if (account.TokenExpiresAtUtc == null || account.TokenExpiresAtUtc <= DateTimeOffset.UtcNow.AddMinutes(10))
            {
                progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在自动静默刷新微软正版令牌...", Percent = 15 });
                var refreshed = await _authService.RefreshMicrosoftAccountAsync(account, config.CustomMicrosoftClientId, ct);
                account.ProtectedAccessToken = refreshed.ProtectedAccessToken;
                account.ProtectedRefreshToken = refreshed.ProtectedRefreshToken;
                account.TokenExpiresAtUtc = refreshed.TokenExpiresAtUtc;
                account.Username = refreshed.Username;
                account.SkinUrl = refreshed.SkinUrl;
            }
            accessToken = CryptoStorageService.UnprotectSecret(account.ProtectedAccessToken)
                          ?? throw new InvalidOperationException("无法解密微软访问令牌，请重新登录账号。");
        }
        else if (account.Type == AccountType.AuthlibInjector)
        {
            userType = "mojang";
            bool ok = await _authService.RefreshYggdrasilIfNeededAsync(account, ct);
            if (!ok)
                throw new InvalidOperationException("外置登录令牌已失效，请在「账号与角色」重新登录。");
            accessToken = CryptoStorageService.UnprotectSecret(account.ProtectedAccessToken) ?? "0";
        }
        else
        {
            // Offline mode
            accessToken = account.Uuid;
            userType = "legacy";
        }

        // 2. Verify & auto-repair missing libraries / assets / client jar
        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在快速校验游戏文件与依赖库...", Percent = 25 });
        await _installer.CompleteVersionFilesAsync(
            config.MinecraftDirectory,
            versionInfo.Id,
            config.MaxDownloadConcurrency,
            config.EnableChunkedDownload,
            progress,
            ct);

        var merged = _versionService.ResolveMergedVersionJson(config.MinecraftDirectory, versionInfo.Id)
                     ?? throw new InvalidOperationException($"无法解析版本配置: {versionInfo.Id}");

        // 3. Ensure Authlib-Injector JAR if Yggdrasil account
        string? authlibInjectorPath = null;
        if (account.Type == AccountType.AuthlibInjector)
        {
            progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在准备 authlib-injector 外置认证模块...", Percent = 75 });
            authlibInjectorPath = await _authService.EnsureAuthlibInjectorJarAsync(_storage, _mirror, _downloader, ct);
        }

        // 4. Extract natives & assemble classpath
        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在解压原生动态库 (Natives)...", Percent = 82 });
        var nativesDir = Path.Combine(versionInfo.VersionDirectory, $"{versionInfo.Id}-natives");
        Directory.CreateDirectory(nativesDir);
        Directory.CreateDirectory(versionInfo.GameDirectory);
        EnsureDefaultChineseLanguageOption(versionInfo.GameDirectory, versionInfo.MinecraftVersion);

        var classpathEntries = new List<string>();
        var seenCp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (merged.Libraries != null)
        {
            foreach (var lib in merged.Libraries)
            {
                if (!VersionService.EvaluateRules(lib.Rules))
                    continue;

                // Regular library artifact
                string? libRel = lib.Downloads?.Artifact?.Path;
                if (string.IsNullOrWhiteSpace(libRel) && !string.IsNullOrWhiteSpace(lib.Name))
                {
                    if (!(lib.Downloads != null && lib.Downloads.Artifact == null && lib.Downloads.Classifiers != null))
                        libRel = VersionService.MavenCoordinateToRelativePath(lib.Name);
                }

                if (!string.IsNullOrWhiteSpace(libRel))
                {
                    var fullLib = Path.Combine(config.MinecraftDirectory, "libraries", libRel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(fullLib))
                    {
                        if (seenCp.Add(fullLib))
                            classpathEntries.Add(fullLib);

                        // Modern 1.19+ natives are packaged as regular libraries with "natives-windows"
                        if (fullLib.Contains("natives-windows", StringComparison.OrdinalIgnoreCase))
                        {
                            ExtractNativesFromJar(fullLib, nativesDir, lib.Extract?.Exclude);
                        }
                    }
                }

                // Legacy natives classifier
                var nativeKey = VersionService.GetWindowsNativeClassifierKey(lib);
                if (nativeKey != null && lib.Downloads?.Classifiers != null && lib.Downloads.Classifiers.TryGetValue(nativeKey, out var nativeArt))
                {
                    var nativeRel = !string.IsNullOrWhiteSpace(nativeArt.Path)
                        ? nativeArt.Path
                        : VersionService.MavenCoordinateToRelativePath($"{lib.Name}:{nativeKey}");
                    var nativeJar = Path.Combine(config.MinecraftDirectory, "libraries", nativeRel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(nativeJar))
                    {
                        ExtractNativesFromJar(nativeJar, nativesDir, lib.Extract?.Exclude);
                    }
                }
            }
        }

        // Add client JAR to classpath
        var jarId = merged.Jar ?? merged.InheritsFrom ?? versionInfo.Id;
        var clientJarPath = Path.Combine(config.MinecraftDirectory, "versions", jarId, $"{jarId}.jar");
        if (File.Exists(clientJarPath) && seenCp.Add(clientJarPath))
            classpathEntries.Add(clientJarPath);

        // 5. Build JVM & Game Arguments
        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = "正在构建优化后的启动参数...", Percent = 92 });

        var verCustom = VersionService.LoadVersionCustomConfig(versionInfo.VersionDirectory);
        int maxMemMb = verCustom.MaxMemoryMbOverride
                       ?? (config.AutoMemoryAllocation
                           ? OptimizationService.ComputeSmartMaxMemoryMb(versionInfo.LoaderType != ModLoaderType.Vanilla, versionInfo.ModCount)
                           : config.MaxMemoryMb);
        int winW = verCustom.WindowWidthOverride ?? config.WindowWidth;
        int winH = verCustom.WindowHeightOverride ?? config.WindowHeight;
        bool fullscreen = verCustom.FullscreenOverride ?? config.Fullscreen;

        var activeFeatures = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            ["is_demo_user"] = false,
            ["has_custom_resolution"] = !fullscreen && winW > 0 && winH > 0,
            ["has_quick_plays_support"] = false,
            ["is_quick_play_singleplayer"] = false,
            ["is_quick_play_multiplayer"] = false,
            ["is_quick_play_realms"] = false
        };

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = account.Username,
            ["version_name"] = versionInfo.Id,
            ["game_directory"] = versionInfo.GameDirectory,
            ["assets_root"] = Path.Combine(config.MinecraftDirectory, "assets"),
            ["assets_index_name"] = merged.AssetIndex?.Id ?? merged.Assets ?? "legacy",
            ["auth_uuid"] = account.Uuid,
            ["auth_access_token"] = accessToken,
            ["auth_session"] = $"token:{accessToken}:{account.Uuid}",
            ["user_type"] = userType,
            ["version_type"] = "AetherMC",
            ["user_properties"] = "{}",
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "AetherMC",
            ["launcher_version"] = "2.0.0",
            ["classpath"] = string.Join(Path.PathSeparator, classpathEntries),
            ["library_directory"] = Path.Combine(config.MinecraftDirectory, "libraries"),
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["resolution_width"] = winW.ToString(),
            ["resolution_height"] = winH.ToString(),
            ["clientid"] = "0",
            ["auth_xuid"] = "0"
        };

        var finalArgs = new List<string>();

        // 5a. Optimized GC & Heap flags
        finalArgs.AddRange(OptimizationService.BuildOptimizedJvmArgs(config.JvmPreset, javaRuntime.MajorVersion, maxMemMb, config.MinMemoryMb));
        finalArgs.Add("-XX:HeapDumpPath=MojangTricksIntelDriversForPerformance_javaw.exe_minecraft.exe.heapdump");

        // 5b. Authlib-Injector flags if Yggdrasil account
        if (account.Type == AccountType.AuthlibInjector && !string.IsNullOrWhiteSpace(authlibInjectorPath))
        {
            finalArgs.Add($"-javaagent:{authlibInjectorPath}={account.YggdrasilApiRoot}");
            finalArgs.Add("-Dauthlibinjector.side=client");
            if (!string.IsNullOrWhiteSpace(account.YggdrasilPrefetchedBase64))
                finalArgs.Add($"-Dauthlibinjector.yggdrasil.prefetched={account.YggdrasilPrefetchedBase64}");
        }

        // 5c. Extra user JVM args
        foreach (var extra in SplitCommandLineArgs(config.ExtraJvmArgs))
            finalArgs.Add(extra);
        foreach (var extra in SplitCommandLineArgs(verCustom.ExtraJvmArgsOverride))
            finalArgs.Add(extra);

        // 5d. Version JSON JVM args (or default -Djava.library.path + -cp for legacy versions)
        if (merged.Arguments?.Jvm != null && merged.Arguments.Jvm.Count > 0)
        {
            foreach (var rawArg in ExpandJsonArguments(merged.Arguments.Jvm, activeFeatures, tokens))
                finalArgs.Add(rawArg);
        }
        else
        {
            finalArgs.Add($"-Djava.library.path={nativesDir}");
            finalArgs.Add("-cp");
            finalArgs.Add(tokens["classpath"]);
        }

        // Ensure -cp was included (some custom loader jsons omit it in arguments.jvm)
        if (!finalArgs.Contains("-cp") && !finalArgs.Contains("-classpath"))
        {
            finalArgs.Add($"-Djava.library.path={nativesDir}");
            finalArgs.Add("-cp");
            finalArgs.Add(tokens["classpath"]);
        }

        // 5e. Main class
        var mainClass = merged.MainClass ?? "net.minecraft.client.main.Main";
        finalArgs.Add(mainClass);

        // 5f. Game arguments
        if (merged.Arguments?.Game != null && merged.Arguments.Game.Count > 0)
        {
            foreach (var rawArg in ExpandJsonArguments(merged.Arguments.Game, activeFeatures, tokens))
                finalArgs.Add(rawArg);
        }
        else if (!string.IsNullOrWhiteSpace(merged.MinecraftArguments))
        {
            foreach (var part in SplitCommandLineArgs(merged.MinecraftArguments))
                finalArgs.Add(ReplaceTokens(part, tokens));

            if (activeFeatures["has_custom_resolution"])
            {
                finalArgs.Add("--width");
                finalArgs.Add(winW.ToString());
                finalArgs.Add("--height");
                finalArgs.Add(winH.ToString());
            }
        }

        if (fullscreen && !finalArgs.Contains("--fullscreen"))
            finalArgs.Add("--fullscreen");

        // 5g. Quick Play / Direct Server Join
        if (!string.IsNullOrWhiteSpace(directServerAddress))
        {
            var (host, port) = ServerPingService.ParseAddress(directServerAddress);
            if (!string.IsNullOrWhiteSpace(host))
            {
                bool supportsQuickPlay = SupportsQuickPlayMultiplayer(versionInfo.MinecraftVersion);
                if (supportsQuickPlay)
                {
                    finalArgs.Add("--quickPlayMultiplayer");
                    finalArgs.Add($"{host}:{port}");
                }
                else
                {
                    finalArgs.Add("--server");
                    finalArgs.Add(host);
                    finalArgs.Add("--port");
                    finalArgs.Add(port.ToString());
                }
            }
        }

        foreach (var extraGame in SplitCommandLineArgs(config.ExtraGameArgs))
            finalArgs.Add(extraGame);

        // 6. Start JVM process
        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = $"正在拉起 Minecraft {versionInfo.Id}...", Percent = 98 });

        var psi = new ProcessStartInfo
        {
            FileName = javaRuntime.JavawExePath,
            WorkingDirectory = versionInfo.GameDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = false
        };
        foreach (var a in finalArgs)
            psi.ArgumentList.Add(a);

        AppendLog($"[AetherMC] 启动版本: {versionInfo.Id} ({versionInfo.LoaderLabel})", false);
        AppendLog($"[AetherMC] Java: {javaRuntime.DisplayName}", false);
        AppendLog($"[AetherMC] 内存分配: {maxMemMb} MB | 预设: {config.JvmPreset} | 隔离: {(versionInfo.IsIsolated ? "开启" : "关闭")}", false);
        AppendLog($"[AetherMC] 游戏目录: {versionInfo.GameDirectory}", false);

        var sessionStart = DateTimeOffset.UtcNow;
        var launchedVersionDir = versionInfo.VersionDirectory;

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null) AppendLog(e.Data, false);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) AppendLog(e.Data, true);
        };
        process.Exited += (_, _) =>
        {
            int code = 0;
            try { code = process.ExitCode; } catch { }
            try
            {
                double playedMin = (DateTimeOffset.UtcNow - sessionStart).TotalMinutes;
                if (playedMin >= 0.25 && Directory.Exists(launchedVersionDir))
                {
                    var vc = VersionService.LoadVersionCustomConfig(launchedVersionDir);
                    vc.TotalPlayMinutes += playedMin;
                    VersionService.SaveVersionCustomConfig(launchedVersionDir, vc);
                }
            }
            catch { }
            AppendLog($"[AetherMC] 游戏进程已退出 (退出码: {code})", code != 0);
            CrashDiagnosis? diagnosis = code != 0 ? CrashAnalyzer.Analyze(code, GetRecentLogs()) : null;
            _runningProcess = null;
            GameExited?.Invoke(code, diagnosis);
        };

        if (!process.Start())
            throw new InvalidOperationException("无法启动 Java 进程。");

        _runningProcess = process;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // Update LastPlayed timestamp
        verCustom.LastPlayedUtc = DateTime.UtcNow;
        VersionService.SaveVersionCustomConfig(versionInfo.VersionDirectory, verCustom);

        progress?.Report(new DownloadProgressSnapshot { TaskName = "启动游戏", CurrentStage = $"Minecraft {versionInfo.Id} 运行中！", Percent = 100 });
        return process;
    }

    public string ExportLaunchScript(
        AppConfig config,
        LocalVersionInfo versionInfo,
        Account account,
        JavaRuntimeInfo javaRuntime,
        string? directServerAddress = null)
    {
        var merged = _versionService.ResolveMergedVersionJson(config.MinecraftDirectory, versionInfo.Id)
                     ?? throw new InvalidOperationException($"无法解析版本配置: {versionInfo.Id}");
        var nativesDir = Path.Combine(versionInfo.VersionDirectory, $"{versionInfo.Id}-natives");
        var cp = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (merged.Libraries != null)
        {
            foreach (var lib in merged.Libraries)
            {
                if (!VersionService.EvaluateRules(lib.Rules)) continue;
                string? rel = lib.Downloads?.Artifact?.Path;
                if (string.IsNullOrWhiteSpace(rel) && !string.IsNullOrWhiteSpace(lib.Name) &&
                    !(lib.Downloads != null && lib.Downloads.Artifact == null && lib.Downloads.Classifiers != null))
                    rel = VersionService.MavenCoordinateToRelativePath(lib.Name);
                if (!string.IsNullOrWhiteSpace(rel))
                {
                    var full = Path.Combine(config.MinecraftDirectory, "libraries", rel.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(full) && seen.Add(full)) cp.Add(full);
                }
            }
        }
        var jarId = merged.Jar ?? merged.InheritsFrom ?? versionInfo.Id;
        var clientJar = Path.Combine(config.MinecraftDirectory, "versions", jarId, $"{jarId}.jar");
        if (File.Exists(clientJar) && seen.Add(clientJar)) cp.Add(clientJar);

        var verCustom = VersionService.LoadVersionCustomConfig(versionInfo.VersionDirectory);
        int maxMemMb = verCustom.MaxMemoryMbOverride
                       ?? (config.AutoMemoryAllocation
                           ? OptimizationService.ComputeSmartMaxMemoryMb(versionInfo.LoaderType != ModLoaderType.Vanilla, versionInfo.ModCount)
                           : config.MaxMemoryMb);
        int winW = verCustom.WindowWidthOverride ?? config.WindowWidth;
        int winH = verCustom.WindowHeightOverride ?? config.WindowHeight;
        bool fullscreen = verCustom.FullscreenOverride ?? config.Fullscreen;

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_player_name"] = account.Username,
            ["version_name"] = versionInfo.Id,
            ["game_directory"] = versionInfo.GameDirectory,
            ["assets_root"] = Path.Combine(config.MinecraftDirectory, "assets"),
            ["assets_index_name"] = merged.AssetIndex?.Id ?? merged.Assets ?? "legacy",
            ["auth_uuid"] = account.Uuid,
            ["auth_access_token"] = account.Type == AccountType.Offline ? account.Uuid : "0",
            ["auth_session"] = $"token:0:{account.Uuid}",
            ["user_type"] = account.Type == AccountType.Microsoft ? "msa" : "legacy",
            ["version_type"] = "AetherMC",
            ["user_properties"] = "{}",
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "AetherMC",
            ["launcher_version"] = "2.0.0",
            ["classpath"] = string.Join(Path.PathSeparator, cp),
            ["library_directory"] = Path.Combine(config.MinecraftDirectory, "libraries"),
            ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["resolution_width"] = winW.ToString(),
            ["resolution_height"] = winH.ToString(),
            ["clientid"] = "0",
            ["auth_xuid"] = "0"
        };

        var args = new List<string>();
        args.AddRange(OptimizationService.BuildOptimizedJvmArgs(config.JvmPreset, javaRuntime.MajorVersion, maxMemMb, config.MinMemoryMb));
        args.AddRange(SplitCommandLineArgs(config.ExtraJvmArgs));
        args.AddRange(SplitCommandLineArgs(verCustom.ExtraJvmArgsOverride));

        var activeFeatures = new Dictionary<string, bool> { ["has_custom_resolution"] = !fullscreen && winW > 0 && winH > 0 };
        if (merged.Arguments?.Jvm != null && merged.Arguments.Jvm.Count > 0)
            args.AddRange(ExpandJsonArguments(merged.Arguments.Jvm, activeFeatures, tokens));
        else
        {
            args.Add($"-Djava.library.path={nativesDir}");
            args.Add("-cp");
            args.Add(tokens["classpath"]);
        }
        if (!args.Contains("-cp") && !args.Contains("-classpath"))
        {
            args.Add($"-Djava.library.path={nativesDir}");
            args.Add("-cp");
            args.Add(tokens["classpath"]);
        }

        args.Add(merged.MainClass ?? "net.minecraft.client.main.Main");
        if (merged.Arguments?.Game != null && merged.Arguments.Game.Count > 0)
            args.AddRange(ExpandJsonArguments(merged.Arguments.Game, activeFeatures, tokens));
        else if (!string.IsNullOrWhiteSpace(merged.MinecraftArguments))
            args.AddRange(SplitCommandLineArgs(merged.MinecraftArguments).Select(p => ReplaceTokens(p, tokens)));

        if (fullscreen && !args.Contains("--fullscreen"))
            args.Add("--fullscreen");

        if (!string.IsNullOrWhiteSpace(directServerAddress))
        {
            var (host, port) = ServerPingService.ParseAddress(directServerAddress);
            if (!string.IsNullOrWhiteSpace(host))
            {
                if (SupportsQuickPlayMultiplayer(versionInfo.MinecraftVersion))
                {
                    args.Add("--quickPlayMultiplayer");
                    args.Add($"{host}:{port}");
                }
                else
                {
                    args.Add("--server");
                    args.Add(host);
                    args.Add("--port");
                    args.Add(port.ToString());
                }
            }
        }
        args.AddRange(SplitCommandLineArgs(config.ExtraGameArgs));

        return BuildStandaloneBatchScript(javaRuntime.JavaExePath, versionInfo.GameDirectory, args);
    }

    private void AppendLog(string line, bool isError)
    {
        lock (_logLock)
        {
            if (_logRing.Count >= MaxLogLines)
                _logRing.Dequeue();
            _logRing.Enqueue(line);
        }
        LogLineReceived?.Invoke(line, isError);
    }

    private static void ExtractNativesFromJar(string jarPath, string destDir, List<string>? excludes)
    {
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/'))
                    continue;
                if (entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (excludes != null && excludes.Any(ex => entry.FullName.StartsWith(ex, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.EndsWith(".so", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                    continue;

                var dest = Path.Combine(destDir, entry.Name);
                if (!File.Exists(dest) || new FileInfo(dest).Length != entry.Length)
                {
                    try { entry.ExtractToFile(dest, overwrite: true); } catch { }
                }
            }
        }
        catch { }
    }

    public static List<string> ExpandJsonArguments(
        List<JsonElement> rawList,
        Dictionary<string, bool> activeFeatures,
        Dictionary<string, string> tokens)
    {
        var output = new List<string>();
        foreach (var el in rawList)
        {
            if (el.ValueKind == JsonValueKind.String)
            {
                output.Add(ReplaceTokens(el.GetString()!, tokens));
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                List<VersionRule>? rules = null;
                if (el.TryGetProperty("rules", out var rulesEl))
                    rules = JsonSerializer.Deserialize<List<VersionRule>>(rulesEl.GetRawText(), CryptoStorageService.JsonOptions);

                if (!VersionService.EvaluateRules(rules, activeFeatures))
                    continue;

                if (el.TryGetProperty("value", out var valEl))
                {
                    if (valEl.ValueKind == JsonValueKind.String)
                    {
                        output.Add(ReplaceTokens(valEl.GetString()!, tokens));
                    }
                    else if (valEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in valEl.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.String)
                                output.Add(ReplaceTokens(item.GetString()!, tokens));
                        }
                    }
                }
            }
        }
        return output;
    }

    public static string ReplaceTokens(string input, Dictionary<string, string> tokens)
    {
        var result = input;
        foreach (var kv in tokens)
        {
            if (result.Contains("${" + kv.Key + "}", StringComparison.Ordinal))
                result = result.Replace("${" + kv.Key + "}", kv.Value, StringComparison.Ordinal);
        }
        return result;
    }

    public static bool SupportsQuickPlayMultiplayer(string mcVersion)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(mcVersion, @"^2\d\."))
            return true;
        var m = System.Text.RegularExpressions.Regex.Match(mcVersion, @"^1\.(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out int minor) && minor >= 20;
    }

    /// <summary>
    /// Returns the proper Minecraft Simplified Chinese language code for a given MC version:
    /// "zh_cn" for 1.11+ & year-based 26.x+, "zh_CN" for legacy 1.10.2 and older.
    /// </summary>
    public static string GetDefaultChineseLanguageCode(string? mcVersion)
    {
        if (string.IsNullOrWhiteSpace(mcVersion)) return "zh_cn";
        var v = mcVersion.Trim();
        var m = System.Text.RegularExpressions.Regex.Match(v, @"^1\.(\d+)");
        if (m.Success && int.TryParse(m.Groups[1].Value, out int minor) && minor <= 10)
            return "zh_CN";
        return "zh_cn";
    }

    /// <summary>
    /// On first launch of a new game directory (when options.txt does not exist yet or is empty),
    /// pre-populates Simplified Chinese language so players enter the game directly in Chinese.
    /// Never overwrites an existing options.txt configured by the player.
    /// </summary>
    public static void EnsureDefaultChineseLanguageOption(string gameDirectory, string? mcVersion)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gameDirectory)) return;
            Directory.CreateDirectory(gameDirectory);
            var optionsPath = Path.Combine(gameDirectory, "options.txt");
            if (File.Exists(optionsPath) && new FileInfo(optionsPath).Length > 0)
                return;

            var langCode = GetDefaultChineseLanguageCode(mcVersion);
            File.WriteAllText(optionsPath, $"lang:{langCode}\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { }
    }

    public static string BuildStandaloneBatchScript(string javaExePath, string gameDir, IReadOnlyList<string> args)
    {
        static string Quote(string s)
        {
            if (string.IsNullOrEmpty(s)) return "\"\"";
            bool needsQuote = s.IndexOfAny([' ', ';', '&', '^', '(', ')', '|', '<', '>', '=', ',']) >= 0;
            return needsQuote ? $"\"{s.Replace("\"", "\\\"")}\"" : s;
        }
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine($"cd /d \"{gameDir}\"");
        sb.Append(Quote(javaExePath));
        foreach (var a in args)
        {
            sb.Append(' ');
            sb.Append(Quote(a));
        }
        sb.AppendLine();
        sb.AppendLine("pause");
        return sb.ToString();
    }

    public static List<string> SplitCommandLineArgs(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;

        var current = new StringBuilder();
        bool inQuotes = false;
        foreach (char c in raw)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }
        if (current.Length > 0)
            list.Add(current.ToString());
        return list;
    }
}
