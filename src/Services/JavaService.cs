using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using AetherMC.Models;
using Microsoft.Win32;

namespace AetherMC.Services;

public class JavaService
{
    private readonly CryptoStorageService _storage;
    private readonly DownloadEngine _downloader;

    public JavaService(CryptoStorageService storage, DownloadEngine downloader)
    {
        _storage = storage;
        _downloader = downloader;
    }

    public static int GetRecommendedJavaMajorVersion(string mcVersion, int? jsonMajorVersion = null)
    {
        if (jsonMajorVersion is > 0)
            return jsonMajorVersion.Value;

        if (Regex.IsMatch(mcVersion, @"^2\d\."))
            return 25; // Modern year-based Minecraft (26.x+)

        var m = Regex.Match(mcVersion, @"^1\.(\d+)(?:\.(\d+))?");
        if (!m.Success)
            return 21;

        int minor = int.Parse(m.Groups[1].Value);
        int patch = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;

        if (minor <= 16) return 8;
        if (minor == 17) return 17;
        if (minor < 20 || (minor == 20 && patch <= 4)) return 17;
        return 21;
    }

    public async Task<List<JavaRuntimeInfo>> ScanInstalledJavasAsync(CancellationToken ct = default)
    {
        var candidateBinDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddJavaRoot(string? root, int maxDepth = 3)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return;
            try
            {
                // Direct bin check
                if (File.Exists(Path.Combine(root, "bin", "java.exe")))
                    candidateBinDirs.Add(Path.Combine(root, "bin"));
                else if (File.Exists(Path.Combine(root, "java.exe")))
                    candidateBinDirs.Add(root);

                if (maxDepth <= 0) return;
                foreach (var sub in Directory.EnumerateDirectories(root))
                {
                    TryAddJavaRoot(sub, maxDepth - 1);
                }
            }
            catch { }
        }

        // 1. Launcher's own portable runtimes
        TryAddJavaRoot(_storage.RuntimesDirectory, 3);

        // 2. Environment variables
        TryAddJavaRoot(Environment.GetEnvironmentVariable("JAVA_HOME"), 1);
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var part in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (File.Exists(Path.Combine(part.Trim(), "java.exe")))
                candidateBinDirs.Add(part.Trim());
        }

        // 3. Common installation directories
        var commonRoots = new[]
        {
            @"C:\Program Files\Java",
            @"C:\Program Files\Eclipse Adoptium",
            @"C:\Program Files\Microsoft",
            @"C:\Program Files\Zulu",
            @"C:\Program Files\BellSoft",
            @"C:\Program Files\Amazon Corretto",
            @"C:\Program Files (x86)\Java",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft", "runtime"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages")
        };
        foreach (var r in commonRoots)
        {
            if (r.EndsWith("Packages", StringComparison.OrdinalIgnoreCase) && Directory.Exists(r))
            {
                try
                {
                    foreach (var pkg in Directory.EnumerateDirectories(r, "Microsoft.4297127D64EC6*"))
                        TryAddJavaRoot(Path.Combine(pkg, "LocalCache", "Local", "runtime"), 4);
                }
                catch { }
            }
            else
            {
                TryAddJavaRoot(r, 3);
            }
        }

        // 4. Windows Registry
        string[] regPaths =
        {
            @"SOFTWARE\JavaSoft\Java Runtime Environment",
            @"SOFTWARE\JavaSoft\Java Development Kit",
            @"SOFTWARE\JavaSoft\JDK",
            @"SOFTWARE\Eclipse Adoptium\JDK",
            @"SOFTWARE\Eclipse Adoptium\JRE",
            @"SOFTWARE\Azul Systems\Zulu"
        };
        foreach (var rp in regPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(rp);
                if (key == null) continue;
                foreach (var subName in key.GetSubKeyNames())
                {
                    using var sub = key.OpenSubKey(subName);
                    var javaHome = sub?.GetValue("JavaHome")?.ToString() ?? sub?.GetValue("InstallationPath")?.ToString();
                    if (!string.IsNullOrWhiteSpace(javaHome))
                        TryAddJavaRoot(javaHome, 2);
                }
            }
            catch { }
        }

        var results = new List<JavaRuntimeInfo>();
        var gate = new object();

        await Parallel.ForEachAsync(candidateBinDirs, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (binDir, token) =>
            {
                var javaExe = Path.Combine(binDir, "java.exe");
                var info = await ProbeJavaExecutableAsync(javaExe, token);
                if (info != null)
                {
                    if (javaExe.StartsWith(_storage.RuntimesDirectory, StringComparison.OrdinalIgnoreCase))
                        info.SourceTag = "启动器内置便携版";
                    lock (gate)
                    {
                        if (!results.Any(r => string.Equals(r.JavaExePath, info.JavaExePath, StringComparison.OrdinalIgnoreCase)))
                            results.Add(info);
                    }
                }
            });

        return results
            .OrderByDescending(j => j.Is64Bit)
            .ThenByDescending(j => j.MajorVersion)
            .ToList();
    }

    public async Task<JavaRuntimeInfo?> ProbeJavaExecutableAsync(string javaExePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(javaExePath) || !File.Exists(javaExePath))
            return null;

        // Avoid Windows Store stub or invalid shims
        var dir = Path.GetDirectoryName(javaExePath)!;
        var javawExe = Path.Combine(dir, "javaw.exe");
        if (!File.Exists(javawExe))
            javawExe = javaExePath;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = javaExePath,
                Arguments = "-version",
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return null;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(4));

            var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
            var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token);

            var text = (await errTask) + "\n" + (await outTask);
            var verMatch = Regex.Match(text, @"version\s+""([^""]+)""");
            if (!verMatch.Success) return null;

            var fullVer = verMatch.Groups[1].Value;
            int major = ParseJavaMajorVersion(fullVer);
            if (major <= 0) return null;

            bool is64 = text.Contains("64-Bit", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("amd64", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("x86_64", StringComparison.OrdinalIgnoreCase);

            string vendor = "OpenJDK";
            if (text.Contains("Temurin", StringComparison.OrdinalIgnoreCase) || text.Contains("Adopt", StringComparison.OrdinalIgnoreCase))
                vendor = "Eclipse Temurin";
            else if (text.Contains("Zulu", StringComparison.OrdinalIgnoreCase))
                vendor = "Azul Zulu";
            else if (text.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                vendor = "Microsoft OpenJDK";
            else if (text.Contains("Graal", StringComparison.OrdinalIgnoreCase))
                vendor = "GraalVM";
            else if (text.Contains("Java(TM)", StringComparison.OrdinalIgnoreCase))
                vendor = "Oracle Java";

            return new JavaRuntimeInfo
            {
                JavaExePath = javaExePath,
                JavawExePath = javawExe,
                MajorVersion = major,
                FullVersion = fullVer,
                Vendor = vendor,
                Is64Bit = is64
            };
        }
        catch
        {
            return null;
        }
    }

    public static int ParseJavaMajorVersion(string versionString)
    {
        if (string.IsNullOrWhiteSpace(versionString)) return 0;
        if (versionString.StartsWith("1."))
        {
            var m = Regex.Match(versionString, @"^1\.(\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }
        var m2 = Regex.Match(versionString, @"^(\d+)");
        return m2.Success ? int.Parse(m2.Groups[1].Value) : 0;
    }

    public static bool IsStrictlyCompatible(JavaRuntimeInfo java, int requiredMajor)
    {
        if (requiredMajor <= 8) return java.MajorVersion == 8;
        return java.MajorVersion >= requiredMajor;
    }

    public static JavaRuntimeInfo? SelectBestJavaForVersion(IReadOnlyList<JavaRuntimeInfo> available, int requiredMajor)
    {
        var x64 = available.Where(j => j.Is64Bit).ToList();
        var pool = x64.Count > 0 ? x64 : available.ToList();
        if (pool.Count == 0) return null;

        // 1. Exact major match
        var exact = pool.FirstOrDefault(j => j.MajorVersion == requiredMajor);
        if (exact != null) return exact;

        // 2. For Java 8 (MC <= 1.16.5), prefer Java 8 strongly; otherwise pick smallest >= required
        if (requiredMajor == 8)
            return pool.OrderBy(j => Math.Abs(j.MajorVersion - 8)).FirstOrDefault();

        var newer = pool.Where(j => j.MajorVersion >= requiredMajor).OrderBy(j => j.MajorVersion).FirstOrDefault();
        if (newer != null) return newer;

        return pool.OrderByDescending(j => j.MajorVersion).FirstOrDefault();
    }

    /// <summary>
    /// One-click downloads & extracts a portable Eclipse Temurin JRE (8, 17, 21, or 25) into AetherMC_Data/runtimes/.
    /// Prefers Tsinghua TUNA & USTC domestic China Adoptium mirrors before falling back to official Adoptium API!
    /// </summary>
    public async Task<JavaRuntimeInfo> DownloadPortableJavaAsync(
        int featureVersion,
        IProgress<DownloadProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        string targetDir = Path.Combine(_storage.RuntimesDirectory, $"temurin-{featureVersion}");
        string zipPath = Path.Combine(_storage.CacheDirectory, $"temurin-{featureVersion}-win-x64.zip");
        bool targetDirExistedBefore = Directory.Exists(targetDir);

        try
        {
            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装便携版 Java {featureVersion}",
                CurrentStage = $"正在匹配国内镜像下载 Java {featureVersion} (x64 JRE)...",
                Percent = 4
            });

            var candidateUrls = new List<string>();
            bool isZh = System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

            if (isZh)
            {
                // Discover latest zip directly from Tsinghua TUNA / USTC domestic Adoptium mirrors (~10-50 MB/s in China!)
                string[] mirrorDirs =
                [
                    $"https://mirrors.tuna.tsinghua.edu.cn/Adoptium/{featureVersion}/jre/x64/windows/",
                    $"https://mirrors.ustc.edu.cn/adoptium/releases/temurin{featureVersion}-binaries/jre/x64/windows/"
                ];
                foreach (var dirUrl in mirrorDirs)
                {
                    try
                    {
                        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        cts.CancelAfter(TimeSpan.FromSeconds(5));
                        var html = await HttpClientFactory.Client.GetStringAsync(dirUrl, cts.Token);
                        var matches = Regex.Matches(html, @"href=""([^""]*hotspot[^""]*\.zip)""", RegexOptions.IgnoreCase);
                        if (matches.Count > 0)
                        {
                            var fileHref = matches[^1].Groups[1].Value;
                            var fullUrl = fileHref.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                ? fileHref
                                : dirUrl.TrimEnd('/') + "/" + fileHref.TrimStart('/');
                            candidateUrls.Add(fullUrl);
                        }
                    }
                    catch { }
                }
            }

            // Official Adoptium v3 API fallback
            candidateUrls.Add($"https://api.adoptium.net/v3/binary/latest/{featureVersion}/ga/windows/x64/jre/hotspot/normal/eclipse?project=jdk");

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装便携版 Java {featureVersion}",
                CurrentStage = candidateUrls.Count > 1
                    ? $"正在通过国内清华镜像高速下载 Java {featureVersion}..."
                    : $"正在高速下载 Eclipse Temurin Java {featureVersion}...",
                Percent = 8
            });

            var item = new DownloadItem
            {
                DisplayName = $"Eclipse Temurin Java {featureVersion}",
                CandidateUrls = candidateUrls,
                DestinationPath = zipPath
            };

            long received = 0;
            var sw = Stopwatch.StartNew();
            await _downloader.DownloadSingleAsync(item, enableChunked: true, delta =>
            {
                long cur = Interlocked.Add(ref received, delta);
                double speed = cur * 1000.0 / Math.Max(1, sw.ElapsedMilliseconds);
                progress?.Report(new DownloadProgressSnapshot
                {
                    TaskName = $"安装便携版 Java {featureVersion}",
                    CurrentStage = $"正在下载 Java {featureVersion} ({cur / (1024.0 * 1024.0):F1} MB)...",
                    DownloadedBytes = cur,
                    BytesPerSecond = speed,
                    Percent = Math.Min(85, 5 + (cur / (1024.0 * 1024.0)) * 1.4)
                });
            }, ct);

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装便携版 Java {featureVersion}",
                CurrentStage = $"正在解压 Java {featureVersion} 到便携目录...",
                Percent = 90
            });

            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);
            Directory.CreateDirectory(targetDir);

            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, targetDir, overwriteFiles: true), ct);
            DownloadEngine.TryDeleteQuietly(zipPath);

            // Locate extracted java.exe
            var javaExe = Directory.EnumerateFiles(targetDir, "java.exe", SearchOption.AllDirectories).FirstOrDefault()
                          ?? throw new FileNotFoundException($"解压后未找到 java.exe: {targetDir}");

            var runtime = await ProbeJavaExecutableAsync(javaExe, ct)
                          ?? throw new InvalidOperationException("已解压的 Java 无法正常运行。");
            runtime.SourceTag = "启动器内置便携版";

            progress?.Report(new DownloadProgressSnapshot
            {
                TaskName = $"安装便携版 Java {featureVersion}",
                CurrentStage = $"Java {runtime.FullVersion} 安装完成！",
                Percent = 100
            });

            return runtime;
        }
        catch (OperationCanceledException)
        {
            DownloadEngine.TryDeleteQuietly(zipPath);
            DownloadEngine.TryDeleteQuietly(zipPath + ".aether.part");
            if (!targetDirExistedBefore)
                DownloadEngine.TryDeleteDirectoryQuietly(targetDir);
            throw;
        }
    }
}
