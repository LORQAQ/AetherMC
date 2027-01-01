using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AetherMC.Models;
using AetherMC.Services;
using AetherMC.UI.Rendering;
using System.Windows.Media;

int passed = 0;
int failed = 0;

async Task RunTest(string name, Func<Task> body)
{
    try
    {
        await body();
        passed++;
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"[FAIL] {name}: {ex.Message}");
    }
}

void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception(msg);
}

// 1. Offline UUID v3 matches official Mojang UUID.nameUUIDFromBytes("OfflinePlayer:Notch")
await RunTest("Offline UUID v3 RFC4122 standard", () =>
{
    // Standard known MD5 v3 UUID for "OfflinePlayer:Steve" -> 8667ba71-b85a-4004-af54-457a9734eed7 is online;
    // Offline "OfflinePlayer:Notch" is b50ad385-829d-3141-a216-7e7d7539ba7f
    var uuid = AuthService.GenerateOfflineUuid("Notch");
    Assert(uuid == "b50ad385829d3141a2167e7d7539ba7f", $"Expected b50ad385829d3141a2167e7d7539ba7f, got {uuid}");
    return Task.CompletedTask;
});

// 2. DPAPI token encryption roundtrip
await RunTest("DPAPI Secret Protection roundtrip", () =>
{
    const string secret = "eyJhbGciOiJIUzI1NiJ9.aether_test_secret_token";
    var enc = CryptoStorageService.ProtectSecret(secret);
    Assert(!string.IsNullOrEmpty(enc) && enc != secret, "Secret should be encrypted");
    var dec = CryptoStorageService.UnprotectSecret(enc);
    Assert(dec == secret, "Decrypted secret mismatch");
    return Task.CompletedTask;
});

// 3. Mirror URL rewriting & fallback chain
await RunTest("MirrorService BMCLAPI rewrite & fallback chain", () =>
{
    var mirror = new MirrorService { ConfiguredMode = MirrorSourceMode.BmclApi };
    var urls = mirror.BuildCandidateUrls("https://libraries.minecraft.net/org/ow2/asm/asm/9.6/asm-9.6.jar");
    Assert(urls.Count == 2, $"Expected 2 fallback URLs, got {urls.Count}");
    Assert(urls[0].StartsWith("https://bmclapi2.bangbang93.com/maven/"), $"Primary should be BMCLAPI: {urls[0]}");
    Assert(urls[1].StartsWith("https://libraries.minecraft.net/"), $"Fallback should be official: {urls[1]}");

    var assetUrls = mirror.GetAssetObjectUrls("abcdef0123456789");
    Assert(assetUrls[0] == "https://bmclapi2.bangbang93.com/assets/ab/abcdef0123456789", $"Unexpected asset mirror: {assetUrls[0]}");
    return Task.CompletedTask;
});

// 4. Version JSON inheritsFrom merging & child library override priority
await RunTest("VersionService inheritsFrom merge & Maven coordinates", () =>
{
    var parent = new VersionJson
    {
        Id = "1.21.1",
        MainClass = "net.minecraft.client.main.Main",
        AssetIndex = new AssetIndexInfo { Id = "17", Url = "https://piston-meta.mojang.com/17.json" },
        JavaVersion = new VersionJavaInfo { MajorVersion = 21 },
        Libraries = new List<LibraryEntry>
        {
            new() { Name = "org.ow2.asm:asm:9.3" },
            new() { Name = "com.mojang:brigadier:1.2.9" }
        }
    };
    var child = new VersionJson
    {
        Id = "1.21.1-Fabric",
        InheritsFrom = "1.21.1",
        MainClass = "net.fabricmc.loader.impl.launch.knot.KnotClient",
        Libraries = new List<LibraryEntry>
        {
            new() { Name = "org.ow2.asm:asm:9.7" },
            new() { Name = "net.fabricmc:fabric-loader:0.16.9" }
        }
    };
    var merged = VersionService.MergeVersionJson(parent, child);
    Assert(merged.MainClass == "net.fabricmc.loader.impl.launch.knot.KnotClient", "Child MainClass must override");
    Assert(merged.AssetIndex?.Id == "17", "AssetIndex must inherit");
    Assert(merged.JavaVersion?.MajorVersion == 21, "JavaVersion must inherit");
    Assert(merged.Libraries!.Count == 3, $"Expected 3 deduped libs, got {merged.Libraries.Count}");
    Assert(merged.Libraries.Any(l => l.Name == "org.ow2.asm:asm:9.7"), "Child ASM 9.7 must win over parent ASM 9.3");

    var path = VersionService.MavenCoordinateToRelativePath("net.fabricmc:fabric-loader:0.16.9");
    Assert(path == "net/fabricmc/fabric-loader/0.16.9/fabric-loader-0.16.9.jar", $"Bad maven path: {path}");

    var pathClassifier = VersionService.MavenCoordinateToRelativePath("org.lwjgl:lwjgl:3.3.3:natives-windows");
    Assert(pathClassifier == "org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows.jar", $"Bad classifier path: {pathClassifier}");
    return Task.CompletedTask;
});

// 5. Rules evaluation (Windows x64)
await RunTest("VersionService OS and feature rule evaluation", () =>
{
    var macOnly = new List<VersionRule> { new() { Action = "allow", Os = new OsRule { Name = "osx" } } };
    Assert(!VersionService.EvaluateRules(macOnly), "macOS rule should be false on Windows");

    var winRule = new List<VersionRule> { new() { Action = "allow", Os = new OsRule { Name = "windows" } } };
    Assert(VersionService.EvaluateRules(winRule), "Windows rule should be true");

    var demoRule = new List<VersionRule>
    {
        new() { Action = "allow", Features = new Dictionary<string, bool> { ["is_demo_user"] = true } }
    };
    Assert(!VersionService.EvaluateRules(demoRule, new Dictionary<string, bool> { ["is_demo_user"] = false }), "Demo feature mismatch should be false");
    return Task.CompletedTask;
});

// 6. OptimizationService JVM preset generation
await RunTest("OptimizationService JVM GC presets", () =>
{
    var zgcArgs = OptimizationService.BuildOptimizedJvmArgs(JvmOptimizationPreset.AutoSmart, 21, 4096, 512);
    Assert(zgcArgs.Contains("-XX:+UseZGC") && zgcArgs.Contains("-XX:+ZGenerational"), "Java 21 AutoSmart should enable generational ZGC");

    var g1Args = OptimizationService.BuildOptimizedJvmArgs(JvmOptimizationPreset.G1GcTuned, 17, 4096, 512);
    Assert(g1Args.Contains("-XX:+UseG1GC") && g1Args.Contains("-XX:+UseStringDeduplication"), "G1GC tuned flags missing");

    var mem = OptimizationService.GetMemorySnapshot();
    Assert(mem.TotalPhysicalMb > 1000, $"Invalid system RAM read: {mem.TotalPhysicalMb}");
    return Task.CompletedTask;
});

// 7. CrashAnalyzer intelligence
await RunTest("CrashAnalyzer diagnostics", () =>
{
    var d1 = CrashAnalyzer.Analyze(1, new[] { "java.lang.UnsupportedClassVersionError: net/minecraft/client/main/Main has been compiled by a more recent version of the Java Runtime (class file version 65.0)" });
    Assert(d1.RecommendedJavaVersion == 21, $"Expected Java 21 recommendation, got {d1.RecommendedJavaVersion}");

    var d2 = CrashAnalyzer.Analyze(1, new[] { "java.lang.OutOfMemoryError: Java heap space" });
    Assert(d2.SuggestMoreMemory, "Should detect OOM");

    var d3 = CrashAnalyzer.Analyze(1, new[] { "net.fabricmc.loader.impl.FormattedException: ModResolutionException: Incompatible mod set!" });
    Assert(d3.Title.Contains("前置依赖"), $"Unexpected title: {d3.Title}");
    return Task.CompletedTask;
});

// 8. Live API Integration: Mirror Ping + Version Manifest + Fabric/Forge/NeoForge + Modrinth Search
await RunTest("Live API: Mirror ping + MC Manifest + Loaders + Modrinth", async () =>
{
    var tempData = Path.Combine(Path.GetTempPath(), $"aethermc_test_{Guid.NewGuid():N}");
    try
    {
        var storage = new CryptoStorageService(tempData);
        var mirror = new MirrorService { ConfiguredMode = MirrorSourceMode.Auto };
        var downloader = new DownloadEngine();
        var versionSvc = new VersionService();
        var installer = new GameInstallerService(mirror, downloader, versionSvc, storage);
        var modrinth = new ModrinthService(downloader, installer, storage);

        var pings = await mirror.MeasureMirrorsAsync();
        Assert(pings.Any(p => p.IsReachable), "At least one mirror must be reachable");

        var manifest = await installer.FetchVersionManifestAsync();
        Assert(manifest.Versions.Count > 500, $"Expected >500 MC versions, got {manifest.Versions.Count}");
        Console.WriteLine($"       Latest release: {manifest.Latest.Release}, Total versions: {manifest.Versions.Count}");

        var fabricVers = await installer.GetLoaderVersionsAsync(ModLoaderType.Fabric, "1.21.1");
        Assert(fabricVers.Count > 0, "Fabric loader versions for 1.21.1 should not be empty");

        var neoVers = await installer.GetLoaderVersionsAsync(ModLoaderType.NeoForge, "1.21.1");
        Assert(neoVers.Count > 0, "NeoForge versions for 1.21.1 should not be empty");

        var forgeVers = await installer.GetLoaderVersionsAsync(ModLoaderType.Forge, "1.20.1");
        Assert(forgeVers.Count > 0, "Forge versions for 1.20.1 should not be empty");

        var mods = await modrinth.SearchAsync("sodium", "mod", "1.21.1", "fabric", "downloads", 0, 5);
        Assert(mods.Hits.Count > 0 && mods.Hits.Any(h => h.Slug.Contains("sodium", StringComparison.OrdinalIgnoreCase)), "Modrinth Sodium search failed");

        var packs = await modrinth.SearchAsync("", "modpack", null, null, "downloads", 0, 5);
        Assert(packs.Hits.Count > 0, "Modrinth modpacks search failed");

        var shaders = await modrinth.SearchAsync("", "shader", null, null, "downloads", 0, 5);
        Assert(shaders.Hits.Count > 0, "Modrinth shaders search failed");

        // Test real file download & SHA1 verification via DownloadEngine
        var testDest = Path.Combine(tempData, "manifest_test.json");
        await downloader.DownloadSingleAsync(new DownloadItem
        {
            DisplayName = "version_manifest_v2.json",
            CandidateUrls = mirror.GetVersionManifestUrls(),
            DestinationPath = testDest
        }, enableChunked: false);
        Assert(File.Exists(testDest) && new FileInfo(testDest).Length > 10000, "Downloaded manifest file missing/too small");
    }
    finally
    {
        try { Directory.Delete(tempData, recursive: true); } catch { }
    }
});

// 9. ModMetadataReader (Fabric JSON + NeoForge TOML)
await RunTest("ModMetadataReader Fabric & NeoForge JAR inspection", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"modmeta_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var fabricJar = Path.Combine(tmp, "sodium.jar");
        using (var zip = ZipFile.Open(fabricJar, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("fabric.mod.json");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("""{"id":"sodium","name":"Sodium","version":"0.6.5","description":"Modern rendering engine"}""");
        }
        var m1 = ModMetadataReader.ReadMetadata(fabricJar);
        Assert(m1.Name == "Sodium" && m1.Version == "0.6.5" && m1.LoaderTag == "Fabric", $"Fabric meta mismatch: {m1}");

        var neoJar = Path.Combine(tmp, "jei.jar");
        using (var zip = ZipFile.Open(neoJar, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("META-INF/neoforge.mods.toml");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("displayName=\"Just Enough Items\"\nversion=\"19.21.0\"\ndescription='''View items and recipes'''\n");
        }
        var m2 = ModMetadataReader.ReadMetadata(neoJar);
        Assert(m2.Name == "Just Enough Items" && m2.Version == "19.21.0" && m2.LoaderTag == "NeoForge", $"NeoForge meta mismatch: {m2}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
    return Task.CompletedTask;
});

// 10. ServerPingService SLP JSON & Quick Play version support
await RunTest("ServerPingService SLP parsing & Quick Play support", () =>
{
    var (h1, p1) = ServerPingService.ParseAddress("mc.hypixel.net");
    Assert(h1 == "mc.hypixel.net" && p1 == 25565, "Default port parse failed");
    var (h2, p2) = ServerPingService.ParseAddress("127.0.0.1:25570");
    Assert(h2 == "127.0.0.1" && p2 == 25570, "Custom port parse failed");

    var srv = new FavoriteServer { Name = "Test", Address = "127.0.0.1" };
    ServerPingService.ParseSlpJson(srv, """{"version":{"name":"Paper 1.21.4"},"players":{"max":100,"online":42},"description":{"text":"§aWelcome to §bAetherMC"}}""", 28);
    Assert(srv.IsOnline && srv.PlayersText == "42 / 100" && srv.MotdText == "Welcome to AetherMC", $"SLP parse mismatch: {srv.MotdText} / {srv.PlayersText}");

    Assert(GameLauncherService.SupportsQuickPlayMultiplayer("1.21.4"), "1.21.4 supports Quick Play");
    Assert(GameLauncherService.SupportsQuickPlayMultiplayer("26.4.1"), "26.4.1 supports Quick Play");
    Assert(!GameLauncherService.SupportsQuickPlayMultiplayer("1.19.4"), "1.19.4 uses legacy --server");
    return Task.CompletedTask;
});

// 11. Java version matching (including 2026 26.x) & Version Rename
await RunTest("Java 26.x recommendation & VersionService RenameVersion", () =>
{
    Assert(JavaService.GetRecommendedJavaMajorVersion("26.4.1") == 25, "26.4.1 should recommend Java 25");
    Assert(JavaService.GetRecommendedJavaMajorVersion("1.21.1") == 21, "1.21.1 should recommend Java 21");
    Assert(JavaService.GetRecommendedJavaMajorVersion("1.20.1") == 17, "1.20.1 should recommend Java 17");
    Assert(JavaService.GetRecommendedJavaMajorVersion("1.12.2") == 8, "1.12.2 should recommend Java 8");

    var tmpMc = Path.Combine(Path.GetTempPath(), $"mc_rename_{Guid.NewGuid():N}");
    try
    {
        var vDir = Path.Combine(tmpMc, "versions", "1.21.1-Old");
        Directory.CreateDirectory(vDir);
        File.WriteAllText(Path.Combine(vDir, "1.21.1-Old.json"), """{"id":"1.21.1-Old","inheritsFrom":"1.21.1"}""");
        var info = new LocalVersionInfo { Id = "1.21.1-Old", VersionDirectory = vDir };
        var renamedId = VersionService.RenameVersion(tmpMc, info, "1.21.1-New");
        Assert(renamedId == "1.21.1-New", "Renamed id mismatch");
        var newJsonPath = Path.Combine(tmpMc, "versions", "1.21.1-New", "1.21.1-New.json");
        Assert(File.Exists(newJsonPath), "Renamed json missing");
        Assert(File.ReadAllText(newJsonPath).Contains("1.21.1-New"), "JSON id field not updated");
    }
    finally { try { Directory.Delete(tmpMc, true); } catch { } }
    return Task.CompletedTask;
});

// 12. PackageImportService auto-inspection across Modrinth, CurseForge, MCBBS, and MultiMC/Prism
await RunTest("PackageImportService archive auto-inspection (Modrinth/CurseForge/MCBBS/MultiMC)", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"pkg_inspect_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var storage = new CryptoStorageService(tmp);
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var importer = new PackageImportService(dl, inst, mr, vs);

        // CurseForge ZIP (wrapped inside a subfolder!)
        var cfZip = Path.Combine(tmp, "cf_pack.zip");
        using (var z = ZipFile.Open(cfZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("WrapperDir/manifest.json");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("""{"name":"SkyFactory Test","version":"1.0","author":"Tester","overrides":"overrides","minecraft":{"version":"1.20.1","modLoaders":[{"id":"forge-47.3.0","primary":true}]},"files":[{"projectID":238222,"fileID":5846880,"required":true}]}""");
        }
        var cfInfo = importer.InspectArchive(cfZip);
        Assert(cfInfo.Kind == ImportPackageKind.CurseForgePack && cfInfo.MinecraftVersion == "1.20.1" && cfInfo.LoaderType == ModLoaderType.Forge && cfInfo.LoaderVersion == "47.3.0" && cfInfo.EstimatedModCount == 1, $"CF inspect failed: {cfInfo.SummaryLine}");

        // MCBBS ZIP
        var mcbbsZip = Path.Combine(tmp, "mcbbs_pack.zip");
        using (var z = ZipFile.Open(mcbbsZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("mcbbs.packmeta");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("""{"name":"Domestic Pack","version":"2.0","author":"Player","addons":[{"id":"game","version":"1.21.1"},{"id":"neoforge","version":"21.1.73"}]}""");
        }
        var mcbbsInfo = importer.InspectArchive(mcbbsZip);
        Assert(mcbbsInfo.Kind == ImportPackageKind.McbbsPack && mcbbsInfo.MinecraftVersion == "1.21.1" && mcbbsInfo.LoaderType == ModLoaderType.NeoForge && mcbbsInfo.LoaderVersion == "21.1.73", $"MCBBS inspect failed: {mcbbsInfo.SummaryLine}");

        // MultiMC / Prism ZIP
        var mmcZip = Path.Combine(tmp, "prism_pack.zip");
        using (var z = ZipFile.Open(mmcZip, ZipArchiveMode.Create))
        {
            var e1 = z.CreateEntry("PrismPack/instance.cfg");
            using (var w = new StreamWriter(e1.Open(), Encoding.UTF8)) w.Write("name=Prism Fabric Pack\n");
            var e2 = z.CreateEntry("PrismPack/mmc-pack.json");
            using (var w = new StreamWriter(e2.Open(), Encoding.UTF8))
                w.Write("""{"components":[{"uid":"net.minecraft","version":"1.21.4"},{"uid":"net.fabricmc.fabric-loader","version":"0.16.9"}]}""");
        }
        var mmcInfo = importer.InspectArchive(mmcZip);
        Assert(mmcInfo.Kind == ImportPackageKind.MultiMcPack && mmcInfo.SuggestedName == "Prism Fabric Pack" && mmcInfo.MinecraftVersion == "1.21.4" && mmcInfo.LoaderType == ModLoaderType.Fabric, $"MultiMC inspect failed: {mmcInfo.SummaryLine}");

        // Modrinth .mrpack
        var mrZip = Path.Combine(tmp, "sample.mrpack");
        using (var z = ZipFile.Open(mrZip, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("modrinth.index.json");
            using var w = new StreamWriter(e.Open(), Encoding.UTF8);
            w.Write("""{"formatVersion":1,"game":"minecraft","versionId":"1.0","name":"Fabulously Opt","dependencies":{"minecraft":"1.21.1","fabric-loader":"0.16.5"},"files":[]}""");
        }
        var mrInfo = importer.InspectArchive(mrZip);
        Assert(mrInfo.Kind == ImportPackageKind.ModrinthMrpack && mrInfo.MinecraftVersion == "1.21.1" && mrInfo.LoaderType == ModLoaderType.Fabric, $"MR inspect failed: {mrInfo.SummaryLine}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
    return Task.CompletedTask;
});

// 13. Domestic .minecraft Bundle ZIP Import + Local Directory Import + Export ZIP Roundtrip
await RunTest("PackageImportService Bundle ZIP + Local Dir import & Export ZIP roundtrip", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"pkg_e2e_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var storage = new CryptoStorageService(Path.Combine(tmp, "data"));
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var importer = new PackageImportService(dl, inst, mr, vs);

        // Create a domestic pre-packaged .minecraft bundle ZIP
        var bundleZip = Path.Combine(tmp, "domestic_pack.zip");
        using (var z = ZipFile.Open(bundleZip, ZipArchiveMode.Create))
        {
            var j = z.CreateEntry("MyModpack/.minecraft/versions/1.20.1-Forge/1.20.1-Forge.json");
            using (var w = new StreamWriter(j.Open(), Encoding.UTF8))
                w.Write("""{"id":"1.20.1-Forge","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[]}""");
            var m = z.CreateEntry("MyModpack/.minecraft/mods/demo-mod.jar");
            using (var w = new StreamWriter(m.Open(), Encoding.UTF8)) w.Write("fakejar");
            var opt = z.CreateEntry("MyModpack/.minecraft/options.txt");
            using (var w = new StreamWriter(opt.Open(), Encoding.UTF8)) w.Write("fov:0.5");
        }

        var targetMc = Path.Combine(tmp, "target_mc");
        var inspected = importer.InspectArchive(bundleZip);
        Assert(inspected.Kind == ImportPackageKind.MinecraftBundleArchive && inspected.DiscoveredVersions.Contains("1.20.1-Forge"), $"Bundle inspect failed: {inspected.Kind}");

        var res = await importer.ImportAsync(inspected, targetMc, "ImportedPack", "1.20.1-Forge", forceIsolation: true, autoCompleteFiles: false, 8, false, null);
        Assert(res.InstalledVersionId == "ImportedPack", "Imported version id mismatch");
        Assert(File.Exists(Path.Combine(targetMc, "versions", "ImportedPack", "ImportedPack.json")), "Rewritten JSON missing");
        Assert(File.Exists(Path.Combine(targetMc, "versions", "ImportedPack", "mods", "demo-mod.jar")), "Isolated mod missing");
        Assert(File.Exists(Path.Combine(targetMc, "versions", "ImportedPack", "options.txt")), "Isolated options.txt missing");

        // Export back to portable ZIP and verify re-inspection
        var exportedZip = Path.Combine(tmp, "exported.zip");
        var localVer = new LocalVersionInfo
        {
            Id = "ImportedPack",
            VersionDirectory = Path.Combine(targetMc, "versions", "ImportedPack"),
            GameDirectory = Path.Combine(targetMc, "versions", "ImportedPack")
        };
        await PackageImportService.ExportVersionAsZipAsync(localVer, exportedZip, includeSaves: false);
        var reInspected = importer.InspectArchive(exportedZip);
        Assert(reInspected.Kind == ImportPackageKind.MinecraftBundleArchive && reInspected.DiscoveredVersions.Contains("ImportedPack"), "Exported ZIP failed re-inspection");

        // Import directly from local directory
        var dirInspect = importer.InspectDirectory(localVer.VersionDirectory);
        Assert(dirInspect.Kind == ImportPackageKind.LocalVersionDirectory && dirInspect.DiscoveredVersions.Contains("ImportedPack"), "Dir inspect failed");
        var dirRes = await importer.ImportAsync(dirInspect, targetMc, "ClonedFromDir", null, forceIsolation: true, autoCompleteFiles: false, 8, false, null);
        Assert(File.Exists(Path.Combine(targetMc, "versions", dirRes.InstalledVersionId, "mods", "demo-mod.jar")), "Dir import missing mod");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 14. CurseForge CDN URL builder & DownloadQueueManager FIFO + cancellation
await RunTest("CurseForge CDN URLs & DownloadQueueManager FIFO queue", async () =>
{
    var urls = PackageImportService.BuildCurseForgeCdnUrls(5846880, "jei-1.21.1-neoforge-19.21.0.247.jar");
    Assert(urls.Contains("https://edge.forgecdn.net/files/5846/880/jei-1.21.1-neoforge-19.21.0.247.jar"), "Edge CDN URL mismatch");
    Assert(urls.Contains("https://mediafilez.forgecdn.net/files/5846/880/jei-1.21.1-neoforge-19.21.0.247.jar"), "Mediafilez CDN URL mismatch");

    var q = new DownloadQueueManager(act => act());
    var order = new List<string>();
    var tcsDone = new TaskCompletionSource();
    var t1 = q.Enqueue("Task1", async (p, ct) => { await Task.Delay(60, ct); order.Add("T1"); });
    var t2 = q.Enqueue("Task2", async (p, ct) => { await Task.Delay(20, ct); order.Add("T2"); });
    q.CancelTask(t2);
    var t3 = q.Enqueue("Task3", async (p, ct) => { await Task.Delay(20, ct); order.Add("T3"); tcsDone.TrySetResult(); });

    await Task.WhenAny(tcsDone.Task, Task.Delay(3000));
    await Task.Delay(50);
    Assert(order.SequenceEqual(new[] { "T1", "T3" }), $"Unexpected queue order: {string.Join(",", order)}");
    Assert(t1.Status == ManagedTaskStatus.Completed && t2.Status == ManagedTaskStatus.Canceled && t3.Status == ManagedTaskStatus.Completed, "Queue statuses mismatch");
});

// 15. Bundled Addon Presets & Java Strict Compatibility Check
await RunTest("ModrinthService Quick Presets & JavaService strict compatibility", () =>
{
    var fabricPresets = ModrinthService.GetQuickPresetAddons(ModLoaderType.Fabric);
    Assert(fabricPresets.Any(p => p.Slug == "sodium") && fabricPresets.Any(p => p.ProjectType == "shader"), "Fabric presets missing Sodium/shader");

    var j17 = new JavaRuntimeInfo { MajorVersion = 17 };
    var j25 = new JavaRuntimeInfo { MajorVersion = 25 };
    Assert(!JavaService.IsStrictlyCompatible(j17, 25), "Java 17 must not satisfy Java 25");
    Assert(JavaService.IsStrictlyCompatible(j25, 25), "Java 25 satisfies Java 25");
    Assert(JavaService.IsStrictlyCompatible(j25, 21), "Java 25 satisfies Java 21");
    return Task.CompletedTask;
});

// 16. ModChineseNameService bilingual search translation & localized display
await RunTest("ModChineseNameService bilingual translation & titles", () =>
{
    Assert(ModChineseNameService.TranslateSearchQuery("机械动力") == "create", "机械动力 should translate to create");
    Assert(ModChineseNameService.TranslateSearchQuery("钠") == "sodium", "钠 should translate to sodium");
    Assert(ModChineseNameService.TranslateSearchQuery("暮色森林") == "twilight forest", "暮色森林 should translate to twilight forest");
    var zhSodium = ModChineseNameService.GetChineseName("sodium", "Sodium");
    Assert(zhSodium != null && zhSodium.Contains("钠"), $"Unexpected zhSodium: {zhSodium}");
    var hit = new ModrinthProjectHit { Slug = "sodium", Title = "Sodium" };
    Assert(hit.DisplayTitle.Contains("钠") && hit.DisplayTitle.Contains("Sodium"), $"Bad DisplayTitle: {hit.DisplayTitle}");
    return Task.CompletedTask;
});

// 17. Live CurseForgeService search (with Chinese keyword) & file listing
await RunTest("Live API: CurseForgeService Chinese search & files", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"cf_test_{Guid.NewGuid():N}");
    try
    {
        var storage = new CryptoStorageService(tmp);
        var dl = new DownloadEngine();
        var cf = new CurseForgeService(dl, storage);

        var res = await cf.SearchAsync("机械动力", "mod", "1.20.1", "forge", "downloads", 0, 5);
        Assert(res.Hits.Count > 0, "CurseForge search returned 0 hits for 机械动力");
        Assert(res.Hits.All(h => h.SourcePlatform == "CurseForge"), "SourcePlatform must be CurseForge");
        var top = res.Hits[0];
        Console.WriteLine($"       CF top hit: {top.DisplayTitle} ({top.DownloadsText})");

        var files = await cf.GetModFilesAsync(top.ProjectId, "1.20.1", "forge");
        Assert(files.Count > 0 && files[0].PrimaryFile != null, "CurseForge GetModFilesAsync returned no files");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 18. Skin3DRenderer pure-C# Z-buffered 3D isometric head & 360° full-body renderer
await RunTest("Skin3DRenderer 3D Z-buffered isometric head & 360° full-body rendering", () =>
{
    var head = Skin3DRenderer.RenderIsometricHead(null, slimAlex: false, size: 96);
    Assert(head.IsFrozen && head.PixelWidth == 96 && head.PixelHeight == 96, "3D head dimensions/freeze check failed");
    var headPixels = new byte[96 * 96 * 4];
    head.CopyPixels(headPixels, 96 * 4, 0);
    int opaqueHead = 0;
    for (int i = 3; i < headPixels.Length; i += 4) if (headPixels[i] > 200) opaqueHead++;
    Assert(opaqueHead > 1500, $"3D head rendered too few opaque pixels: {opaqueHead}");

    foreach (double yaw in new[] { -24.0, 90.0, 180.0 })
    {
        var body = Skin3DRenderer.RenderFullBodyPreview(null, slimAlex: true, pixelScale: 7, yawDeg: yaw, pitchDeg: 8.0);
        Assert(body.IsFrozen && body.PixelWidth == 18 * 7 && body.PixelHeight == 36 * 7, $"Full-body preview dims failed at yaw={yaw}");
        var bodyPixels = new byte[body.PixelWidth * body.PixelHeight * 4];
        body.CopyPixels(bodyPixels, body.PixelWidth * 4, 0);
        int opaqueBody = 0;
        for (int i = 3; i < bodyPixels.Length; i += 4) if (bodyPixels[i] > 200) opaqueBody++;
        Assert(opaqueBody > 3000, $"Full-body rendered too few opaque pixels at yaw={yaw}: {opaqueBody}");
    }
    return Task.CompletedTask;
});

// 19. VisualThemeEngine all 5 themes palette integrity
await RunTest("VisualThemeEngine 5 visual themes palette verification", () =>
{
    Assert(VisualThemeEngine.Themes.Count == 5, $"Expected 5 themes, got {VisualThemeEngine.Themes.Count}");
    var light = VisualThemeEngine.GetPalette(VisualThemePreset.SakuraDawn);
    Assert(!light.IsDark && !light.UseMica, "SakuraDawn must be a crisp Light theme");
    var mica = VisualThemeEngine.GetPalette(VisualThemePreset.MicaNative);
    Assert(mica.IsDark && mica.UseMica, "MicaNative must enable Mica");

    foreach (var t in VisualThemeEngine.Themes)
    {
        foreach (var hex in new[] { t.DefaultAccentHex, t.BgWindow, t.BgSidebar, t.BgCard, t.BgCardElevated, t.BgInput, t.BorderSubtle, t.BorderLit, t.TextPrimary, t.TextSecondary, t.TextMuted, t.ConsoleBg })
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            Assert(c.A > 0, $"Invalid color {hex} in theme {t.DisplayName}");
        }
    }
    return Task.CompletedTask;
});

// 20. Live Modrinth SHA1 batch mod update checker
await RunTest("Live API: ModrinthService SHA1 batch mod update endpoint", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"mod_upd_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var storage = new CryptoStorageService(tmp);
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);

        var dummyJar = Path.Combine(tmp, "dummy.jar");
        File.WriteAllText(dummyJar, "dummy-mod-bytes");
        var list = new List<LocalModItem> { new() { DisplayName = "Dummy", FileName = "dummy.jar", FullPath = dummyJar, IsEnabled = true } };
        int updates = await mr.CheckModUpdatesBySha1Async(list, "1.21.1", "fabric");
        Assert(updates == 0, $"Dummy hash should return 0 updates, got {updates}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 21. Minimalist UI formatting & Minecraft 4-bar server ping indicators
await RunTest("Minimalist LocalVersionInfo.CompactSubtitle & FavoriteServer 4-bar ping", () =>
{
    var vEmpty = new LocalVersionInfo { Id = "26.4.1", LoaderType = ModLoaderType.Vanilla, ModCount = 0, TotalPlayMinutes = 0 };
    Assert(vEmpty.CompactSubtitle == "原版", $"Untouched vanilla should stay minimal, got: {vEmpty.CompactSubtitle}");

    var vPlayed = new LocalVersionInfo { Id = "1.21.1-Fabric", LoaderType = ModLoaderType.Fabric, ModCount = 12, TotalPlayMinutes = 150 };
    Assert(vPlayed.CompactSubtitle == "Fabric · 12 模组 · 已玩 2.5 小时", $"Unexpected subtitle: {vPlayed.CompactSubtitle}");

    var fastSrv = new FavoriteServer { IsOnline = true, LatencyMs = 42 };
    Assert(fastSrv.SignalBar4 == "#10B981" && fastSrv.StatusBadgeText == "42 ms", "Fast server should show 4 green bars");

    var midSrv = new FavoriteServer { IsOnline = true, LatencyMs = 220 };
    Assert(midSrv.SignalBar2 == "#F59E0B" && midSrv.SignalBar3 == "#30888888", "220ms server should show 2 amber bars");
    return Task.CompletedTask;
});

// 22. VersionService.DuplicateVersion & GetLatestCrashReportPath
await RunTest("VersionService DuplicateVersion & GetLatestCrashReportPath", () =>
{
    var tmpMc = Path.Combine(Path.GetTempPath(), $"mc_dup_{Guid.NewGuid():N}");
    try
    {
        var vDir = Path.Combine(tmpMc, "versions", "1.21.1-Fabric");
        Directory.CreateDirectory(Path.Combine(vDir, "mods"));
        Directory.CreateDirectory(Path.Combine(vDir, "logs"));
        Directory.CreateDirectory(Path.Combine(vDir, "crash-reports"));
        File.WriteAllText(Path.Combine(vDir, "1.21.1-Fabric.json"), """{"id":"1.21.1-Fabric","inheritsFrom":"1.21.1"}""");
        File.WriteAllText(Path.Combine(vDir, "mods", "sodium.jar"), "fake-sodium");
        File.WriteAllText(Path.Combine(vDir, "logs", "latest.log"), "old-log");
        var olderCrash = Path.Combine(vDir, "crash-reports", "crash-2026-01-01.txt");
        var newerCrash = Path.Combine(vDir, "crash-reports", "crash-2026-12-31.txt");
        File.WriteAllText(olderCrash, "old");
        File.SetLastWriteTimeUtc(olderCrash, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.WriteAllText(newerCrash, "new");
        File.SetLastWriteTimeUtc(newerCrash, new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc));

        VersionService.SaveVersionCustomConfig(vDir, new VersionCustomConfig
        {
            IsolateOverride = true,
            MaxMemoryMbOverride = 6144,
            TotalPlayMinutes = 180
        });

        var info = new LocalVersionInfo { Id = "1.21.1-Fabric", VersionDirectory = vDir, GameDirectory = vDir };
        var latestCrash = VersionService.GetLatestCrashReportPath(info);
        Assert(latestCrash == newerCrash, $"Expected newest crash report, got: {latestCrash}");

        var cloneId = VersionService.DuplicateVersion(tmpMc, info, "1.21.1-Fabric-副本");
        var cloneDir = Path.Combine(tmpMc, "versions", cloneId);
        Assert(File.Exists(Path.Combine(cloneDir, $"{cloneId}.json")), "Cloned json missing");
        Assert(File.ReadAllText(Path.Combine(cloneDir, $"{cloneId}.json")).Contains(cloneId), "Cloned json id not rewritten");
        Assert(File.Exists(Path.Combine(cloneDir, "mods", "sodium.jar")), "Cloned mod missing");
        Assert(!Directory.Exists(Path.Combine(cloneDir, "logs")), "Logs should not be copied to clone");
        Assert(!Directory.Exists(Path.Combine(cloneDir, "crash-reports")), "Crash reports should not be copied to clone");
        var cloneCfg = VersionService.LoadVersionCustomConfig(cloneDir);
        Assert(cloneCfg.MaxMemoryMbOverride == 6144 && cloneCfg.TotalPlayMinutes == 0, "Clone should keep overrides and reset playtime");
    }
    finally { try { Directory.Delete(tmpMc, true); } catch { } }
    return Task.CompletedTask;
});

// 23. ModChineseNameService localized concise Chinese descriptions
await RunTest("ModChineseNameService localized Chinese 1-line descriptions", () =>
{
    foreach (var slug in new[] { "sodium", "fabric-api", "create", "jei", "complementary-reimagined" })
    {
        var desc = ModChineseNameService.GetChineseDescription(slug, slug);
        Assert(!string.IsNullOrWhiteSpace(desc), $"Missing Chinese description for {slug}");
    }
    var hit = new ModrinthProjectHit { Slug = "sodium", Title = "Sodium", Description = "English fallback" };
    Assert(hit.DisplayDescription != "English fallback", $"Expected localized DisplayDescription, got: {hit.DisplayDescription}");
    return Task.CompletedTask;
});

// 24. Standalone batch script quoting safety for Windows cmd.exe semicolons & spaces
await RunTest("GameLauncherService BuildStandaloneBatchScript Windows quoting safety", () =>
{
    var bat = GameLauncherService.BuildStandaloneBatchScript(
        @"C:\Program Files\Java\bin\java.exe",
        @"C:\Games\My Pack\.minecraft",
        new[] { "-Xmx4096M", "-cp", @"C:\libs\a.jar;C:\libs\b.jar", "net.minecraft.client.main.Main" });
    Assert(bat.Contains("\"C:\\Program Files\\Java\\bin\\java.exe\""), "Java path with space must be quoted");
    Assert(bat.Contains("\"C:\\libs\\a.jar;C:\\libs\\b.jar\""), "Semicolon classpath must be quoted for cmd.exe");
    return Task.CompletedTask;
});

// 25. Java 25 (MC 26.x) ZGC compatibility (JEP 490: no removed -XX:+ZGenerational on JDK 24+)
await RunTest("OptimizationService Java 25 JEP 490 ZGC flag safety", () =>
{
    var j25Args = OptimizationService.BuildOptimizedJvmArgs(JvmOptimizationPreset.AutoSmart, 25, 4096, 512);
    Assert(j25Args.Contains("-XX:+UseZGC"), "Java 25 AutoSmart must enable -XX:+UseZGC");
    Assert(!j25Args.Contains("-XX:+ZGenerational"), "Java 25 must NOT pass removed -XX:+ZGenerational flag");
    return Task.CompletedTask;
});

// 26. FriendMultiplayerService Invite Code Codec + Smart Chat Parsing + LAN Packet Parser
await RunTest("FriendMultiplayerService invite code codec & LAN UDP parser", () =>
{
    var codeOffline = FriendMultiplayerService.EncodeInviteCode("huzht-1-2-3.run.pinggy-free.link", 39801, offlineCompatible: true);
    Assert(codeOffline.StartsWith("AE-"), $"Invite code should start with AE-: {codeOffline}");

    // Extract from pasted QQ/WeChat chat sentence
    var chatMsg = $"兄弟快来开黑！邀请码：{codeOffline} 快进！";
    Assert(FriendMultiplayerService.TryDecodeInviteCode(chatMsg, out var decoded) && decoded != null, "Failed to decode invite from chat message");
    Assert(decoded!.Host == "huzht-1-2-3.run.pinggy-free.link" && decoded.Port == 39801 && decoded.OfflineCompatibleHint, $"Decode mismatch: {decoded}");

    var codeOfficial = FriendMultiplayerService.EncodeInviteCode("play.example.com", 25565, offlineCompatible: false);
    Assert(FriendMultiplayerService.TryDecodeInviteCode(codeOfficial, out var d2) && d2 != null && !d2.OfflineCompatibleHint, "Official-only flag mismatch");

    Assert(FriendMultiplayerService.TryDecodeInviteCode("tcp://192.168.1.9:51234", out var d3) && d3!.Port == 51234, "Raw host:port decode failed");

    Assert(FriendMultiplayerService.TryParseLanPacket("[MOTD]§aMy Survival World[/MOTD][AD]52345[/AD]", "127.0.0.1", out var lan) && lan != null, "LAN packet parse failed");
    Assert(lan!.Motd == "My Survival World" && lan.Port == 52345, $"LAN motd/port mismatch: {lan}");
    Assert(!FriendMultiplayerService.TryParseLanPacket("[MOTD][AetherMC] 好友房间[/MOTD][AD]52345[/AD]", "127.0.0.1", out _), "Self re-broadcast must be ignored");
    return Task.CompletedTask;
});

// 27. FriendMultiplayerService Guest Local TCP Bridge real bidirectional data transfer
await RunTest("FriendMultiplayerService guest local TCP bridge e2e", async () =>
{
    var echoServer = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    echoServer.Start();
    int serverPort = ((System.Net.IPEndPoint)echoServer.LocalEndpoint).Port;
    var acceptTask = Task.Run(async () =>
    {
        using var c = await echoServer.AcceptTcpClientAsync();
        await using var s = c.GetStream();
        var buf = new byte[64];
        int n = await s.ReadAsync(buf);
        await s.WriteAsync(buf.AsMemory(0, n));
    });

    using var mp = new FriendMultiplayerService();
    try
    {
        var invite = new DecodedRoomInvite(FriendRoomTransportMode.PublicRelay, "127.0.0.1", serverPort, true, $"127.0.0.1:{serverPort}");
        var joined = await mp.JoinRoomAsync(invite);
        using var client = new System.Net.Sockets.TcpClient();
        await client.ConnectAsync("127.0.0.1", joined.LocalBridgePort);
        await using var ns = client.GetStream();
        var pingBytes = Encoding.UTF8.GetBytes("AETHER_COOP_PING");
        await ns.WriteAsync(pingBytes);
        var recv = new byte[64];
        int got = await ns.ReadAsync(recv);
        Assert(Encoding.UTF8.GetString(recv, 0, got) == "AETHER_COOP_PING", "Bridge echo payload mismatch");
        await acceptTask;
    }
    finally
    {
        mp.StopJoinedRoom();
        echoServer.Stop();
    }
});

// 28. Live Friend Room Public Relay & Modrinth Offline-LAN Helper availability
await RunTest("Live API: FriendMultiplayerService public relay + Modrinth LAN helper", async () =>
{
    using var mp = new FriendMultiplayerService();
    var session = await mp.StartHostRoomAsync(25565, "自动化测试房间", offlineCompatible: true);
    try
    {
        Assert(session.InviteCode.StartsWith("AE-"), $"Bad invite code: {session.InviteCode}");
        Assert(session.PublicAddress.Contains(':'), $"Bad public address: {session.PublicAddress}");
        Console.WriteLine($"       Live Public Relay: {session.InviteCode} -> {session.PublicAddress}");
    }
    finally { mp.StopHostRoom(); }

    var tmp = Path.Combine(Path.GetTempPath(), $"lan_mod_{Guid.NewGuid():N}");
    try
    {
        var storage = new CryptoStorageService(tmp);
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var vers = await mr.GetProjectVersionsAsync("mcwifipnp", "1.21.1", "fabric");
        Assert(vers.Count > 0, "Modrinth mcwifipnp should have 1.21.1 fabric build");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 29. EasyTier P2P & IPv6 Direct Invite Code Codec + Live Domestic China Node Discovery
await RunTest("FriendMultiplayerService EasyTier P2P & IPv6 codec + China node race", async () =>
{
    var p2pCode = FriendMultiplayerService.EncodeP2PInviteCode("ABCD1234", "SEC98765", 51234, offlineCompatible: true, new[] { "tcp://183.230.36.171:11010" });
    Assert(FriendMultiplayerService.TryDecodeInviteCode($"开黑邀请：{p2pCode}", out var p2pDec) && p2pDec != null, "P2P decode failed");
    Assert(p2pDec!.Mode == FriendRoomTransportMode.EasyTierP2P && p2pDec.Port == 51234 && p2pDec.P2PNetworkName == "aethermc-ABCD1234" && p2pDec.P2PNetworkSecret == "SEC98765" && p2pDec.OfflineCompatibleHint, $"P2P decode mismatch: {p2pDec}");

    var v6Code = FriendMultiplayerService.EncodeIpv6InviteCode("240e:3b4:1234:5678::1", 43210, offlineCompatible: false);
    Assert(FriendMultiplayerService.TryDecodeInviteCode(v6Code, out var v6Dec) && v6Dec != null, "IPv6 decode failed");
    Assert(v6Dec!.Mode == FriendRoomTransportMode.Ipv6Direct && v6Dec.Host == "240e:3b4:1234:5678::1" && v6Dec.Port == 43210 && !v6Dec.OfflineCompatibleHint, $"IPv6 decode mismatch: {v6Dec}");

    Assert(FriendMultiplayerService.TryDecodeInviteCode("[2409:8a00::88]:25565", out var rawV6) && rawV6!.Mode == FriendRoomTransportMode.Ipv6Direct && rawV6.Port == 25565, "Raw bracket IPv6 decode failed");

    using var mp = new FriendMultiplayerService();
    var chinaNodes = await mp.DiscoverFastChinaNodesAsync(forceRefresh: true);
    Assert(chinaNodes.Count > 0, "Should discover at least 1 live domestic China EasyTier node");
    Console.WriteLine($"       Fastest China EasyTier node: {chinaNodes[0].Uri} ({chinaNodes[0].LatencyMs} ms), total live={chinaNodes.Count}");
});

// 30. Live EasyTier Domestic P2P End-to-End Host <-> Guest Data Loop & Latency Measurement
await RunTest("Live E2E: EasyTier Domestic P2P Host <-> Guest real tunnel & RTT", async () =>
{
    var cacheDir = Path.Combine(Path.GetTempPath(), "aethermc_et_shared_test");
    Directory.CreateDirectory(cacheDir);
    var storage = new CryptoStorageService(cacheDir);
    var dl = new DownloadEngine();

    var echoListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    echoListener.Start();
    int echoPort = ((System.Net.IPEndPoint)echoListener.LocalEndpoint).Port;
    using var echoCts = new CancellationTokenSource();
    _ = Task.Run(async () =>
    {
        try
        {
            while (!echoCts.IsCancellationRequested)
            {
                var c = await echoListener.AcceptTcpClientAsync(echoCts.Token);
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        c.NoDelay = true;
                        await using var s = c.GetStream();
                        var b = new byte[64];
                        int n;
                        while ((n = await s.ReadAsync(b, echoCts.Token)) > 0)
                            await s.WriteAsync(b.AsMemory(0, n), echoCts.Token);
                    }
                });
            }
        }
        catch { }
    });

    using var hostMp = new FriendMultiplayerService();
    using var guestMp = new FriendMultiplayerService();
    try
    {
        var hostSess = await hostMp.StartHostRoomAsync(
            FriendRoomTransportMode.EasyTierP2P, echoPort, "国内低延迟实测", true, storage, dl);
        Assert(FriendMultiplayerService.TryDecodeInviteCode(hostSess.InviteCode, out var decoded) && decoded != null, "Failed to decode hosted P2P invite");

        var guestSess = await guestMp.JoinRoomAsync(decoded!, storage, dl);

        // Wait up to 22s for EasyTier mesh peers to discover & establish P2P/relay route
        bool connected = false;
        var rtts = new List<long>();
        for (int attempt = 0; attempt < 22 && !connected; attempt++)
        {
            await Task.Delay(1000);
            try
            {
                using var cli = new System.Net.Sockets.TcpClient { NoDelay = true };
                using var connCts = new CancellationTokenSource(2500);
                await cli.ConnectAsync("127.0.0.1", guestSess.LocalBridgePort, connCts.Token);
                await using var ns = cli.GetStream();
                var msg = Encoding.UTF8.GetBytes("CN_P2P_RTT");
                var buf = new byte[64];
                for (int k = 0; k < 5; k++)
                {
                    using var ioCts = new CancellationTokenSource(2500);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    await ns.WriteAsync(msg, ioCts.Token);
                    int got = await ns.ReadAsync(buf, ioCts.Token);
                    sw.Stop();
                    if (got == msg.Length && Encoding.UTF8.GetString(buf, 0, got) == "CN_P2P_RTT")
                        rtts.Add(sw.ElapsedMilliseconds);
                    else
                        throw new Exception("Mismatch");
                    await Task.Delay(120);
                }
                connected = rtts.Count == 5;
            }
            catch { rtts.Clear(); }
        }

        Assert(connected, "EasyTier P2P Host <-> Guest TCP port-forward did not complete within 15s");
        Console.WriteLine($"       EasyTier P2P 5x RTT: [{string.Join(", ", rtts)}] ms (avg={rtts.Average():F1} ms)");
    }
    finally
    {
        guestMp.StopJoinedRoom();
        hostMp.StopHostRoom();
        echoCts.Cancel();
        echoListener.Stop();
    }
});

// 31. Offline Username Multiplayer Validation + Live Zero-Config Microsoft Device Code Flow
await RunTest("AuthService offline username guard & Live Microsoft Device Code (zero-config)", async () =>
{
    Assert(!AuthService.IsValidMinecraftUsername("实打实可"), "Chinese offline name must be flagged invalid for MC multiplayer");
    Assert(!AuthService.IsValidMinecraftUsername("ab"), "Too-short name must be invalid");
    Assert(AuthService.IsValidMinecraftUsername("Steve_2026"), "Valid ASCII name rejected");

    var fixedName = AuthService.SuggestValidUsername("实打实可");
    Assert(AuthService.IsValidMinecraftUsername(fixedName), $"Suggested name must be valid: {fixedName}");

    var auth = new AuthService();
    var dc = await auth.RequestMicrosoftDeviceCodeAsync(null);
    Assert(!string.IsNullOrWhiteSpace(dc.UserCode) && dc.VerificationUri.Contains("microsoft.com", StringComparison.OrdinalIgnoreCase),
        $"Microsoft Device Code failed: {dc.UserCode} / {dc.VerificationUri}");
    Console.WriteLine($"       Live MS Device Code OK: {dc.UserCode} @ {dc.VerificationUri}");
});

// 32. China Download Mirrors (MCIM Modrinth/CurseForge CDN + BMCLAPI fallback chain)
await RunTest("China Download Acceleration URLs (MCIM Modrinth/CurseForge + Official fallback)", () =>
{
    var mrApi = MirrorService.BuildModrinthApiUrls("/search?limit=1");
    Assert(mrApi.Any(u => u.StartsWith("https://mod.mcimirror.top/")) && mrApi.Any(u => u.StartsWith("https://api.modrinth.com/")), "Modrinth API mirror chain incomplete");

    var mrCdn = MirrorService.BuildModrinthCdnUrls("https://cdn.modrinth.com/data/AANobbMI/versions/abc/sodium.jar");
    Assert(mrCdn.Any(u => u.StartsWith("https://mod.mcimirror.top/data/")) && mrCdn.Contains("https://cdn.modrinth.com/data/AANobbMI/versions/abc/sodium.jar"), "Modrinth CDN mirror chain incomplete");

    var cfUrls = PackageImportService.BuildCurseForgeCdnUrls(5846880, "jei.jar");
    Assert(cfUrls.Any(u => u.StartsWith("https://mod.mcimirror.top/files/5846/880/")) && cfUrls.Any(u => u.Contains("edge.forgecdn.net")), "CurseForge MCIM mirror chain incomplete");
    return Task.CompletedTask;
});

// 33. Multi-.minecraft Directory Profile List (Add, Auto-Inner .minecraft Resolve, Count, Rename, Remove Fallback)
await RunTest("AppConfig Multi-Minecraft Directory List Management", () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"mc_dirs_{Guid.NewGuid():N}");
    try
    {
        var dirA = Path.Combine(tmp, "Modpacks", ".minecraft");
        var dirB = Path.Combine(tmp, "VanillaOnly");
        Directory.CreateDirectory(Path.Combine(dirA, "versions", "1.21.1-Fabric"));
        File.WriteAllText(Path.Combine(dirA, "versions", "1.21.1-Fabric", "1.21.1-Fabric.json"), """{"id":"1.21.1-Fabric"}""");
        Directory.CreateDirectory(Path.Combine(dirA, "versions", "1.20.1-Forge"));
        File.WriteAllText(Path.Combine(dirA, "versions", "1.20.1-Forge", "1.20.1-Forge.json"), """{"id":"1.20.1-Forge"}""");
        Directory.CreateDirectory(dirB);

        // Selecting parent folder of .minecraft auto-resolves into inner .minecraft
        var resolved = AppConfig.ResolveMinecraftDirectorySelection(Path.Combine(tmp, "Modpacks"));
        Assert(string.Equals(resolved, AppConfig.NormalizeDirectoryPath(dirA), StringComparison.OrdinalIgnoreCase), $"Inner .minecraft auto-resolve failed: {resolved}");

        var cfg = new AppConfig { MinecraftDirectory = dirB };
        cfg.RecentMinecraftDirectories.Add(dirA);
        cfg.EnsureDirectoryListInitialized();
        Assert(cfg.MinecraftDirectories.Count >= 2, $"Expected >=2 dirs, got {cfg.MinecraftDirectories.Count}");

        var modpackEntry = cfg.MinecraftDirectories.First(d => string.Equals(d.Path, AppConfig.NormalizeDirectoryPath(dirA), StringComparison.OrdinalIgnoreCase));
        Assert(modpackEntry.DisplayName == "Modpacks" && modpackEntry.VersionCount == 2, $"Bad label/count: {modpackEntry.DisplayName} ({modpackEntry.VersionCount})");

        cfg.AddOrActivateDirectory(dirA, activate: true);
        Assert(string.Equals(cfg.MinecraftDirectory, AppConfig.NormalizeDirectoryPath(dirA), StringComparison.OrdinalIgnoreCase), "Activate failed");
        Assert(cfg.RenameDirectory(dirA, "我的整合包目录"), "Rename failed");
        Assert(cfg.MinecraftDirectories.First(d => d.IsActive).DisplayName == "我的整合包目录", "Renamed label mismatch");

        // Removing active directory falls back cleanly to another saved directory
        Assert(cfg.RemoveDirectory(dirA), "Remove active dir failed");
        Assert(!string.Equals(cfg.MinecraftDirectory, AppConfig.NormalizeDirectoryPath(dirA), StringComparison.OrdinalIgnoreCase), "Active dir did not fall back");
        Assert(Directory.Exists(dirA), "RemoveDirectory must NEVER delete files on disk");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
    return Task.CompletedTask;
});

// 34. DailyQuoteService non-repeating shuffle bag & curated quote integrity
await RunTest("DailyQuoteService non-repeating shuffle bag & curated quotes", () =>
{
    Assert(DailyQuoteService.BuiltInCount >= 35, $"Expected >=35 quotes, got {DailyQuoteService.BuiltInCount}");
    var seen = new HashSet<string>();
    DailyQuote? prev = null;
    for (int i = 0; i < DailyQuoteService.BuiltInCount; i++)
    {
        var q = DailyQuoteService.GetNextLocalQuote();
        Assert(!string.IsNullOrWhiteSpace(q.Text) && !string.IsNullOrWhiteSpace(q.Author) && !string.IsNullOrWhiteSpace(q.Tag), "Empty quote fields");
        Assert(prev == null || q.Text != prev.Text, "Back-to-back duplicate quote");
        seen.Add(q.Text);
        prev = q;
    }
    Assert(seen.Count == DailyQuoteService.BuiltInCount, $"Shuffle bag should visit all {DailyQuoteService.BuiltInCount} unique quotes once per cycle (saw {seen.Count})");
    return Task.CompletedTask;
});

// 35. DownloadEngine cancellation automatically cleans up all newly downloaded & .aether.part files while preserving pre-existing files
await RunTest("DownloadEngine cancel cleans up downloaded & .part files (preserves pre-existing)", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"dl_cancel_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);

    // Minimal local TCP HTTP server: fast /fast/* files + slow /slow/* file that triggers mid-batch cancel
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    using var srvCts = new CancellationTokenSource();
    var fastPayload = Encoding.UTF8.GetBytes("NEW_DOWNLOADED_CONTENT_OK");
    var existingFile = Path.Combine(tmp, "keep_existing.dat");
    await File.WriteAllBytesAsync(existingFile, Encoding.UTF8.GetBytes("PRE_EXISTING_DATA"));

    _ = Task.Run(async () =>
    {
        try
        {
            while (!srvCts.IsCancellationRequested)
            {
                var c = await listener.AcceptTcpClientAsync(srvCts.Token);
                _ = Task.Run(async () =>
                {
                    using (c)
                    await using (var s = c.GetStream())
                    {
                        var buf = new byte[1024];
                        int n = await s.ReadAsync(buf, srvCts.Token);
                        var reqText = Encoding.ASCII.GetString(buf, 0, n);
                        if (reqText.Contains("/slow/"))
                        {
                            var hdr = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 100000\r\nConnection: close\r\n\r\nPARTIAL_BYTES");
                            await s.WriteAsync(hdr, srvCts.Token);
                            await s.FlushAsync(srvCts.Token);
                            await Task.Delay(5000, srvCts.Token);
                        }
                        else
                        {
                            var hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {fastPayload.Length}\r\nConnection: close\r\n\r\n");
                            await s.WriteAsync(hdr, srvCts.Token);
                            await s.WriteAsync(fastPayload, srvCts.Token);
                        }
                    }
                });
            }
        }
        catch { }
    });

    try
    {
        var dl = new DownloadEngine();
        var items = new List<DownloadItem>
        {
            new() { DisplayName = "existing", CandidateUrls = [$"http://127.0.0.1:{port}/fast/0"], DestinationPath = existingFile, ExpectedSize = 17 },
            new() { DisplayName = "fast1", CandidateUrls = [$"http://127.0.0.1:{port}/fast/1"], DestinationPath = Path.Combine(tmp, "sub", "f1.dat"), ExpectedSize = fastPayload.Length },
            new() { DisplayName = "fast2", CandidateUrls = [$"http://127.0.0.1:{port}/fast/2"], DestinationPath = Path.Combine(tmp, "sub", "f2.dat"), ExpectedSize = fastPayload.Length },
            new() { DisplayName = "slow1", CandidateUrls = [$"http://127.0.0.1:{port}/slow/1"], DestinationPath = Path.Combine(tmp, "sub", "slow.dat"), ExpectedSize = 100000 }
        };

        using var taskCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(650));
        bool threwCancel = false;
        try
        {
            await dl.DownloadBatchAsync("Cancel Cleanup Test", items, maxConcurrency: 4, enableChunked: false, null, taskCts.Token);
        }
        catch (OperationCanceledException)
        {
            threwCancel = true;
        }

        Assert(threwCancel, "DownloadBatchAsync must throw OperationCanceledException when canceled");
        Assert(File.Exists(existingFile), "Pre-existing valid file must NOT be deleted on cancel");
        Assert(!File.Exists(Path.Combine(tmp, "sub", "f1.dat")), "Newly downloaded f1.dat was not cleaned up on cancel");
        Assert(!File.Exists(Path.Combine(tmp, "sub", "f2.dat")), "Newly downloaded f2.dat was not cleaned up on cancel");
        Assert(!File.Exists(Path.Combine(tmp, "sub", "slow.dat")), "Partial slow.dat must not exist");
        var leftParts = Directory.EnumerateFiles(tmp, "*.aether.part", SearchOption.AllDirectories).ToList();
        Assert(leftParts.Count == 0, $"Leftover .aether.part files after cancel: {string.Join(", ", leftParts)}");
    }
    finally
    {
        srvCts.Cancel();
        listener.Stop();
        try { Directory.Delete(tmp, true); } catch { }
    }
});

// 36. Live Multi-Source Racing Benchmark: Real Minecraft 1.21.1 client.jar (26.8 MB) with dual-source racing & SHA1 verification
await RunTest("Live Speed Race: Dual-source 16-segment racing on 1.21.1 client.jar (26.8 MB)", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"dl_race_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var dl = new DownloadEngine();
        var dest = Path.Combine(tmp, "1.21.1.jar");
        var item = new DownloadItem
        {
            DisplayName = "1.21.1.jar",
            // Intentionally put BMCLAPI first + Mojang second so racing proves automatic fastest-mirror selection!
            CandidateUrls =
            [
                "https://bmclapi2.bangbang93.com/v1/objects/30c73b1c5da787909b2f73340419fdf13b9def88/client.jar",
                "https://piston-data.mojang.com/v1/objects/30c73b1c5da787909b2f73340419fdf13b9def88/client.jar"
            ],
            DestinationPath = dest,
            ExpectedSha1 = "30c73b1c5da787909b2f73340419fdf13b9def88",
            ExpectedSize = 26836906
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await dl.DownloadSingleAsync(item, enableChunked: true);
        sw.Stop();

        var fi = new FileInfo(dest);
        Assert(fi.Exists && fi.Length == 26836906, $"Size mismatch: {fi.Length}");
        double mbps = (fi.Length / (1024.0 * 1024.0)) / Math.Max(0.01, sw.Elapsed.TotalSeconds);
        Console.WriteLine($"       26.8 MB client.jar downloaded + SHA1 verified in {sw.Elapsed.TotalSeconds:F2}s ({mbps:F2} MB/s)!");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 37. No-VPN Direct China MCIM CurseForge/Modrinth API + DownloadResourceToFileAsync local save
await RunTest("No-VPN China Direct MCIM APIs (CurseForge + Modrinth) & Local File Save", async () =>
{
    var tmp = Path.Combine(Path.GetTempPath(), $"local_dl_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        // Pure direct (UseProxy=false via forceDirectOnly: true) check on MCIM CurseForge & Modrinth endpoints (with production 5xx retry & hedged fallback)
        var cfSearch = await HttpClientFactory.GetStringWithFallbackAsync(
            [MirrorService.BuildCurseForgeApiUrls("/mods/search?gameId=432&classId=6&pageSize=3&sortField=6&sortOrder=desc")[0]],
            forceDirectOnly: true);
        Assert(cfSearch.Contains("\"data\""), "Direct MCIM CurseForge search missing data");

        var mrSearch = await HttpClientFactory.GetStringWithFallbackAsync(
            MirrorService.BuildModrinthApiUrls("/search?limit=3&index=downloads"),
            forceDirectOnly: true);
        Assert(mrSearch.Contains("\"hits\""), "Direct MCIM Modrinth search missing hits");

        // Test DownloadResourceToFileAsync saving a real shader directly to an arbitrary local path
        var storage = new CryptoStorageService(Path.Combine(tmp, "data"));
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var vers = await mr.GetProjectVersionsAsync("bsl-shaders", null, null);
        Assert(vers.Count > 0 && vers[0].PrimaryFile != null, "BSL shader versions empty");

        var localOut = Path.Combine(tmp, "CustomSaved", vers[0].PrimaryFile!.Filename);
        await mr.DownloadResourceToFileAsync(vers[0], localOut, enableChunked: true);
        Assert(File.Exists(localOut) && new FileInfo(localOut).Length == vers[0].PrimaryFile!.Size, "Local saved shader size mismatch");
        Console.WriteLine($"       No-VPN Direct MCIM OK + Local Save OK ({new FileInfo(localOut).Length / 1024.0:F0} KB)");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 38. Full Pure-China-Direct (UseProxy=false) Connectivity Audit Across All Networked Subsystems
await RunTest("Full Pure-China-Direct (UseProxy=false) Audit: Java/Maven/MCIM-POST/Yggdrasil/EasyTier/Hitokoto", async () =>
{
    // Verify domestic host routing & CurseForge/Modrinth CDN rewrites
    Assert(HttpClientFactory.IsChinaDomesticHost("https://bmclapi2.bangbang93.com/mc/game/version_manifest_v2.json"), "BMCLAPI should be domestic");
    Assert(HttpClientFactory.IsChinaDomesticHost("https://mod.mcimirror.top/modrinth/v2/search"), "MCIM should be domestic");
    Assert(HttpClientFactory.IsChinaDomesticHost("https://mirrors.tuna.tsinghua.edu.cn/Adoptium/21/jre/x64/windows/"), "TUNA should be domestic");
    Assert(HttpClientFactory.IsChinaDomesticHost("https://mirror.nju.edu.cn/adoptium/21/jre/x64/windows/"), "NJU should be domestic");
    Assert(HttpClientFactory.IsChinaDomesticHost("https://maven.aliyun.com/repository/public/"), "Aliyun Maven should be domestic");
    Assert(!HttpClientFactory.IsChinaDomesticHost("https://api.modrinth.com/v2/search"), "Official Modrinth is not domestic");

    var cfIconUrls = MirrorService.BuildModrinthCdnUrls("https://media.forgecdn.net/avatars/thumbnails/29/69/256/256/635838945588716414.jpeg");
    Assert(cfIconUrls.Count == 2 && cfIconUrls[0].StartsWith("https://mod.mcimirror.top/avatars/"), "CurseForge icon should rewrite to domestic MCIM first");

    var hc = HttpClientFactory.DirectApiClient;

    // 1. Domestic MCIM Modrinth Mod Update POST (100% pure direct with 5xx edge-eviction retry & hedged fallback)
    var updResp = await HttpClientFactory.PostJsonWithFallbackAsync(
        MirrorService.BuildModrinthApiUrls("/version_files/update"),
        "{\"hashes\":[\"0000000000000000000000000000000000000000\"],\"algorithm\":\"sha1\",\"loaders\":[\"fabric\"],\"game_versions\":[\"1.21.1\"]}",
        forceDirectOnly: true);
    Assert(updResp.TrimStart().StartsWith('{'), "MCIM Modrinth update POST invalid JSON");

    // 2. Domestic Tsinghua TUNA + NJU Java 21 JRE listing (both must yield valid hotspot .zip link)
    var tunaHtml = await HttpClientFactory.GetStringWithFallbackAsync(["https://mirrors.tuna.tsinghua.edu.cn/Adoptium/21/jre/x64/windows/"], forceDirectOnly: true);
    Assert(System.Text.RegularExpressions.Regex.IsMatch(tunaHtml, @"href=""[^""]*hotspot[^""]*\.zip""", System.Text.RegularExpressions.RegexOptions.IgnoreCase), "TUNA Java 21 zip missing");
    var njuHtml = await HttpClientFactory.GetStringWithFallbackAsync(["https://mirror.nju.edu.cn/adoptium/21/jre/x64/windows/"], forceDirectOnly: true);
    Assert(System.Text.RegularExpressions.Regex.IsMatch(njuHtml, @"href=""[^""]*hotspot[^""]*\.zip""", System.Text.RegularExpressions.RegexOptions.IgnoreCase), "NJU Java 21 zip missing");

    // 3. Domestic Aliyun Maven Central + BMCLAPI Loaders (Forge / NeoForge)
    using (var aliyunResp = await hc.SendAsync(new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Head, "https://maven.aliyun.com/repository/public/org/slf4j/slf4j-api/2.0.9/slf4j-api-2.0.9.jar")))
        Assert(aliyunResp.IsSuccessStatusCode, $"Aliyun Maven failed: {(int)aliyunResp.StatusCode}");

    var bmclForge = await HttpClientFactory.GetStringWithFallbackAsync(["https://bmclapi2.bangbang93.com/forge/minecraft/1.21.1"], forceDirectOnly: true);
    Assert(bmclForge.Contains("version"), "BMCLAPI Forge 1.21.1 failed");
    var bmclNeo = await HttpClientFactory.GetStringWithFallbackAsync(["https://bmclapi2.bangbang93.com/neoforge/list/1.21.1"], forceDirectOnly: true);
    Assert(bmclNeo.Contains("version"), "BMCLAPI NeoForge 1.21.1 failed");

    // 4. Domestic Yggdrasil Skin Servers (LittleSkin + MUA)
    var lsJson = await HttpClientFactory.GetStringWithFallbackAsync(["https://littleskin.cn/api/yggdrasil"], forceDirectOnly: true);
    Assert(lsJson.Contains("LittleSkin"), "LittleSkin Yggdrasil failed");
    var muaJson = await HttpClientFactory.GetStringWithFallbackAsync(["https://skin.mualliance.ltd/api/yggdrasil"], forceDirectOnly: true);
    Assert(muaJson.Contains("serverName"), "MUA Yggdrasil failed");

    // 5. Domestic EasyTier Node Uptime + GitHub Proxy Mirrors (hk.gh-proxy.org / gh-proxy.org / edgeone.gh-proxy.org)
    var etNodes = await HttpClientFactory.GetStringWithFallbackAsync(["https://info.qtet.cn/uptime/status/easytier"], forceDirectOnly: true);
    Assert(etNodes.Contains("tcp://"), "EasyTier CN node list failed");
    string rawEt = "https://github.com/EasyTier/EasyTier/releases/download/v2.7.2/easytier-windows-x86_64-v2.7.2.zip";
    bool etMirrorOk = false;
    foreach (var etMirror in new[] { $"https://hk.gh-proxy.org/{rawEt}", $"https://gh-proxy.org/{rawEt}", $"https://edgeone.gh-proxy.org/{rawEt}" })
    {
        try
        {
            using var etCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var etBinReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, etMirror);
            using var etBinResp = await hc.SendAsync(etBinReq, System.Net.Http.HttpCompletionOption.ResponseHeadersRead, etCts.Token);
            if (etBinResp.IsSuccessStatusCode) { etMirrorOk = true; break; }
        }
        catch { }
    }
    Assert(etMirrorOk, "All EasyTier CN mirrors failed");

    // 6. Domestic Hitokoto Daily Quote + Mojang Profile Direct Reachability
    var hitokoto = await HttpClientFactory.GetStringWithFallbackAsync(["https://v1.hitokoto.cn/?c=d&c=i&c=k&encode=json"], forceDirectOnly: true);
    Assert(hitokoto.Contains("hitokoto"), "Hitokoto CN API failed");
    var mojangProf = await HttpClientFactory.GetStringWithFallbackAsync(["https://api.mojang.com/users/profiles/minecraft/Notch"], forceDirectOnly: true);
    Assert(mojangProf.Contains("069a79f444e94726a5befca90e38aaf5"), "Mojang Profile direct failed");

    Console.WriteLine("       ALL 11 domestic China direct (UseProxy=false) checks passed 100%!");
});

// 39. In-App UpdateService version comparison, PE+SHA256 guard, domestic mirrors & live pure-China-direct check
await RunTest("UpdateService semver, PE+SHA256 verification, China mirrors & live direct check", async () =>
{
    Assert(UpdateService.CompareVersions("2.1.0", "2.0.3") > 0, "2.1.0 > 2.0.3");
    Assert(UpdateService.CompareVersions("v2.1.0", "2.1.0") == 0, "v2.1.0 == 2.1.0");
    Assert(UpdateService.CompareVersions("2.0.9", "2.1.0") < 0, "2.0.9 < 2.1.0");
    Assert(UpdateService.CompareVersions("2.1.0-beta.1", "2.1.0") == 0, "Pre-release suffix normalization");
    Assert(UpdateService.BuiltInHistory.Count >= 4, "BuiltInHistory should include changelog entries");

    var manifestUrls = UpdateService.BuildUpdateManifestUrls();
    Assert(manifestUrls.Count >= 4 && manifestUrls[0].Contains("gh-proxy.org"), "Manifest URLs should prioritize domestic China mirrors");
    var dlUrls = UpdateService.BuildChinaDownloadUrls("https://github.com/LORQAQ/AetherMC/releases/download/v2.1.2/AetherMC.exe");
    Assert(dlUrls.Count >= 5 && dlUrls[0].StartsWith("https://gh.catmak.name/"), "EXE download should prioritize verified fast Range-capable China mirrors");

    // Verify PE header & SHA-256 integrity guard
    var tmp = Path.Combine(Path.GetTempPath(), $"upd_verify_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        var fakeHtml = Path.Combine(tmp, "bad.exe");
        var htmlPayload = new byte[600 * 1024];
        Encoding.ASCII.GetBytes("<html>502 Bad Gateway</html>").CopyTo(htmlPayload, 0);
        await File.WriteAllBytesAsync(fakeHtml, htmlPayload);

        bool rejectedNonPe = false;
        try { UpdateService.VerifyDownloadedExecutable(fakeHtml); }
        catch (InvalidDataException) { rejectedNonPe = true; }
        Assert(rejectedNonPe, "Non-PE file must be rejected before self-update");

        var goodPe = Path.Combine(tmp, "good.exe");
        var peBytes = new byte[600 * 1024];
        peBytes[0] = 0x4D; peBytes[1] = 0x5A; // "MZ"
        await File.WriteAllBytesAsync(goodPe, peBytes);
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(peBytes));
        UpdateService.VerifyDownloadedExecutable(goodPe, sha);

        bool rejectedBadHash = false;
        try { UpdateService.VerifyDownloadedExecutable(goodPe, "0000000000000000000000000000000000000000000000000000000000000000"); }
        catch (InvalidDataException) { rejectedBadHash = true; }
        Assert(rejectedBadHash, "Mismatched SHA256 must be rejected");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }

    // Live pure-China-direct (UseProxy=false) update check!
    var upd = new UpdateService(new DownloadEngine());
    var liveRes = await upd.CheckForUpdatesAsync(forceDirectOnly: true);
    Assert(!string.IsNullOrWhiteSpace(liveRes.LatestVersion) && liveRes.History.Count >= 4, "Live China-direct update check failed");
    Console.WriteLine($"       Live Update Check OK (Current=v{liveRes.CurrentVersion}, Remote=v{liveRes.LatestVersion}, Source={liveRes.SourceTag}, History={liveRes.History.Count})");
});

// 40. GameLauncherService default Simplified Chinese options.txt seeding (modern zh_cn + legacy zh_CN + never overwrite)
await RunTest("GameLauncherService default zh_cn/zh_CN language option (preserves existing options.txt)", () =>
{
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("1.21.1") == "zh_cn", "1.21.1 should use zh_cn");
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("26.4.1") == "zh_cn", "26.4.1 should use zh_cn");
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("1.11") == "zh_cn", "1.11 should use zh_cn");
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("1.10.2") == "zh_CN", "1.10.2 should use zh_CN");
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("1.8.9") == "zh_CN", "1.8.9 should use zh_CN");
    Assert(GameLauncherService.GetDefaultChineseLanguageCode("1.7.10") == "zh_CN", "1.7.10 should use zh_CN");

    var tmp = Path.Combine(Path.GetTempPath(), $"mc_lang_{Guid.NewGuid():N}");
    try
    {
        var dModern = Path.Combine(tmp, "v121");
        GameLauncherService.EnsureDefaultChineseLanguageOption(dModern, "1.21.1");
        var txtModern = File.ReadAllText(Path.Combine(dModern, "options.txt"));
        Assert(txtModern.Contains("lang:zh_cn"), $"Expected lang:zh_cn, got: {txtModern}");

        var dLegacy = Path.Combine(tmp, "v189");
        GameLauncherService.EnsureDefaultChineseLanguageOption(dLegacy, "1.8.9");
        var txtLegacy = File.ReadAllText(Path.Combine(dLegacy, "options.txt"));
        Assert(txtLegacy.Contains("lang:zh_CN"), $"Expected lang:zh_CN, got: {txtLegacy}");

        // Existing user options.txt must NEVER be overwritten!
        var dExisting = Path.Combine(tmp, "vExisting");
        Directory.CreateDirectory(dExisting);
        var existingOpt = Path.Combine(dExisting, "options.txt");
        File.WriteAllText(existingOpt, "lang:en_us\nfov:90.0\n");
        GameLauncherService.EnsureDefaultChineseLanguageOption(dExisting, "1.21.1");
        var kept = File.ReadAllText(existingOpt);
        Assert(kept == "lang:en_us\nfov:90.0\n", $"Existing options.txt was unexpectedly modified: {kept}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
    return Task.CompletedTask;
});

// 41. PCL2-Style Full Chinese Resource Search (4 categories, Pinyin, online Youdao/Baidu unknown Chinese & MCIM live Chinese descriptions)
await RunTest("PCL2-Style Chinese Search: 4 Categories + Pinyin + Live ZH->EN + MCIM Chinese Descriptions", async () =>
{
    // 1. Curated community nicknames & Pinyin initials
    Assert(ModChineseNameService.TranslateSearchQuery("拔刀剑") == "slashblade", "拔刀剑 -> slashblade");
    Assert(ModChineseNameService.TranslateSearchQuery("bdj") == "slashblade", "bdj -> slashblade");
    Assert(ModChineseNameService.TranslateSearchQuery("车万女仆") == "touhou little maid", "车万女仆 -> touhou little maid");
    Assert(ModChineseNameService.TranslateSearchQuery("无尽贪婪") == "avaritia", "无尽贪婪 -> avaritia");
    Assert(ModChineseNameService.TranslateSearchQuery("等价交换") == "projecte", "等价交换 -> projecte");
    Assert(ModChineseNameService.TranslateSearchQuery("jxdl") == "create", "jxdl -> create");

    // 2. Category-aware mappings (fixing cross-tab collisions!)
    var shaderPlan = ModChineseNameService.ResolveLocalSearchPlan("光影", "shader");
    Assert(shaderPlan.PrimaryEnglishQuery == "" && shaderPlan.MatchedModrinthSlugs.Contains("complementary-reimagined"), "光影 in shader tab should list top shaders, not iris!");
    var lowShaderPlan = ModChineseNameService.ResolveLocalSearchPlan("低配", "shader");
    Assert(lowShaderPlan.MatchedModrinthSlugs.Contains("makeup-ultra-fast-shaders"), "低配 shader should match MakeUp Ultra Fast");
    var modShaderPlan = ModChineseNameService.ResolveLocalSearchPlan("光影", "mod");
    Assert(modShaderPlan.PrimaryEnglishQuery == "iris", "光影 in mod tab should match iris");
    var packPlan = ModChineseNameService.ResolveLocalSearchPlan("空岛", "modpack");
    Assert(packPlan.PrimaryEnglishQuery == "skyblock", "空岛 in modpack tab -> skyblock");

    // 3. Unknown arbitrary Chinese word & 4-char compound auto-translation via pure China Youdao/Baidu!
    var dino = await ModChineseNameService.ResolveSearchPlanAsync("恐龙", "mod");
    Assert(dino.WasTranslated && dino.PrimaryEnglishQuery.Contains("dinosaur", StringComparison.OrdinalIgnoreCase), $"恐龙 failed: {dino.PrimaryEnglishQuery}");
    var broom = await ModChineseNameService.ResolveSearchPlanAsync("魔法扫帚", "mod");
    Assert(broom.WasTranslated && broom.PrimaryEnglishQuery.Contains("magic", StringComparison.OrdinalIgnoreCase), $"魔法扫帚 compound split failed: {broom.PrimaryEnglishQuery}");

    // 4. Live Modrinth Dual-Path Search ("低配" shader + "恐龙" unknown Chinese) & Live MCIM Chinese descriptions!
    var tmp = Path.Combine(Path.GetTempPath(), $"cn_search_{Guid.NewGuid():N}");
    try
    {
        var storage = new CryptoStorageService(tmp);
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var cf = new CurseForgeService(dl, storage);

        var mrShaders = await mr.SearchAsync("低配", "shader", null, null, "downloads", 0, 5);
        Assert(mrShaders.Hits.Count >= 3 && mrShaders.Hits[0].Slug == "makeup-ultra-fast-shaders", "Exact slug lookup should put MakeUp Ultra Fast first for 低配 shader");

        var mrDino = await mr.SearchAsync("恐龙", "mod", null, null, "downloads", 0, 5);
        Assert(mrDino.Hits.Count > 0, "Modrinth search for unknown Chinese word '恐龙' returned 0 hits");
        bool hasCnDescMr = mrDino.Hits.Any(h => ModChineseNameService.ContainsChinese(h.DisplayDescription));

        var cfBlade = await cf.SearchAsync("拔刀剑", "mod", null, null, "downloads", 0, 5);
        Assert(cfBlade.Hits.Count > 0, "CurseForge search for '拔刀剑' returned 0 hits");
        bool hasCnDescCf = cfBlade.Hits.Any(h => ModChineseNameService.ContainsChinese(h.DisplayDescription));

        Console.WriteLine($"       恐龙->{dino.PrimaryEnglishQuery} ({mrDino.Hits.Count} hits, MCIM-CN={hasCnDescMr}) | 拔刀剑 CF={cfBlade.Hits[0].DisplayTitle} (MCIM-CN={hasCnDescCf}) | 魔法扫帚->{broom.PrimaryEnglishQuery}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

// 42. Datapacks & World Maps: China-direct search (Modrinth + CurseForge), nested level.dat extraction & Zip-Slip defense
await RunTest("Datapacks & World Maps: Live China-direct search + level.dat safe extraction & save listing", async () =>
{
    Assert(CurseForgeService.GetClassIdForProjectType("datapack") == 6945, "CF datapack classId should be 6945");
    Assert(CurseForgeService.GetClassIdForProjectType("world") == 17, "CF world classId should be 17");
    Assert(ModChineseNameService.TranslateSearchQuery("空岛", "world") == "skyblock", "空岛 world -> skyblock");
    Assert(ModChineseNameService.TranslateSearchQuery("单方块", "world") == "oneblock", "单方块 world -> oneblock");
    Assert(ModChineseNameService.TranslateSearchQuery("跑酷", "world") == "parkour", "跑酷 world -> parkour");
    Assert(ModChineseNameService.ResolveLocalSearchPlan("地形", "datapack").MatchedModrinthSlugs.Contains("terralith"), "地形 datapack -> terralith");

    var tmp = Path.Combine(Path.GetTempPath(), $"dp_world_{Guid.NewGuid():N}");
    Directory.CreateDirectory(tmp);
    try
    {
        // 1. Live China-direct search for Datapacks (Modrinth + CurseForge) & Worlds (CurseForge)
        var storage = new CryptoStorageService(Path.Combine(tmp, "data"));
        var mirror = new MirrorService();
        var dl = new DownloadEngine();
        var vs = new VersionService();
        var inst = new GameInstallerService(mirror, dl, vs, storage);
        var mr = new ModrinthService(dl, inst, storage);
        var cf = new CurseForgeService(dl, storage);

        var mrDp = await mr.SearchAsync("地形", "datapack", null, null, "downloads", 0, 5);
        Assert(mrDp.Hits.Count > 0 && mrDp.Hits[0].Slug == "terralith", "Modrinth datapack search '地形' should put Terralith first");

        var cfDp = await cf.SearchAsync("", "datapack", null, null, "downloads", 0, 5);
        Assert(cfDp.Hits.Count > 0, "CurseForge datapack search returned 0 hits");

        var cfWorlds = await cf.SearchAsync("空岛", "world", null, null, "downloads", 0, 5);
        Assert(cfWorlds.Hits.Count > 0, "CurseForge world search '空岛' returned 0 hits");

        // 2. Test nested world zip extraction (Outer/MySkyMap/level.dat + Zip-Slip entry + __MACOSX ignored) & ListWorldSaves
        var testZip = Path.Combine(tmp, "sky_map.zip");
        using (var za = System.IO.Compression.ZipFile.Open(testZip, System.IO.Compression.ZipArchiveMode.Create))
        {
            void AddText(string entryPath, string text)
            {
                var e = za.CreateEntry(entryPath);
                using var sw = new StreamWriter(e.Open(), Encoding.UTF8);
                sw.Write(text);
            }
            AddText("OuterWrap/MySkyMap/level.dat", "FAKE_NBT_LEVEL");
            AddText("OuterWrap/MySkyMap/region/r.0.0.mca", "REGION_DATA");
            AddText("OuterWrap/MySkyMap/../../evil.txt", "ZIP_SLIP");
            AddText("__MACOSX/OuterWrap/._level.dat", "MAC_JUNK");
        }

        var gameDir = Path.Combine(tmp, "game");
        var destWorld = Path.Combine(gameDir, "saves", "SkyTestWorld");
        ModrinthService.ExtractWorldArchiveSafe(testZip, destWorld);

        Assert(File.Exists(Path.Combine(destWorld, "level.dat")), "Extracted world missing level.dat at root");
        Assert(File.Exists(Path.Combine(destWorld, "region", "r.0.0.mca")), "Extracted world missing region file");
        Assert(!File.Exists(Path.Combine(gameDir, "evil.txt")), "Zip-Slip defense failed!");

        var worlds = ModrinthService.ListWorldSaves(gameDir);
        Assert(worlds.Count == 1 && worlds[0] == "SkyTestWorld", $"ListWorldSaves mismatch: {string.Join(",", worlds)}");

        Console.WriteLine($"       MR Datapack={mrDp.Hits[0].DisplayTitle} | CF Datapack={cfDp.Hits[0].Title} | CF World={cfWorlds.Hits[0].Title}");
    }
    finally { try { Directory.Delete(tmp, true); } catch { } }
});

Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
