using AetherMC.Models;
using AetherMC.Native;

namespace AetherMC.Services;

public class OptimizationService
{
    public static SystemMemorySnapshot GetMemorySnapshot()
    {
        var (total, avail, load) = DwmHelper.GetSystemMemory();
        return new SystemMemorySnapshot
        {
            TotalPhysicalMb = total,
            AvailablePhysicalMb = avail,
            LauncherWorkingSetMb = DwmHelper.GetCurrentProcessWorkingSetMb(),
            MemoryLoadPercent = load
        };
    }

    public static int ComputeSmartMaxMemoryMb(bool isModded, int modCount)
    {
        var mem = GetMemorySnapshot();
        long total = mem.TotalPhysicalMb;
        long avail = mem.AvailablePhysicalMb;

        int desired;
        if (isModded && modCount >= 60)
            desired = 6144;
        else if (isModded && modCount >= 15)
            desired = 4096;
        else if (isModded)
            desired = 3072;
        else
            desired = 2048;

        // Never starve OS: keep at least 2GB for Windows (or cap at 60% of total RAM)
        long safeCap = Math.Min((long)(total * 0.65), Math.Max(1536, avail - 1024));
        safeCap = Math.Max(safeCap, 1024);

        int result = (int)Math.Min(desired, safeCap);
        // Round to nearest 256MB
        result = Math.Max(1024, (result / 256) * 256);
        return result;
    }

    public static List<string> BuildOptimizedJvmArgs(JvmOptimizationPreset preset, int javaMajorVersion, int maxMemoryMb, int minMemoryMb)
    {
        var args = new List<string>();
        int clampedMin = Math.Clamp(minMemoryMb, 256, maxMemoryMb);

        args.Add($"-Xms{clampedMin}M");
        args.Add($"-Xmx{maxMemoryMb}M");
        args.Add("-Dfile.encoding=UTF-8");
        args.Add("-Dsun.stdout.encoding=UTF-8");
        args.Add("-Dsun.stderr.encoding=UTF-8");

        var effective = preset;
        if (preset == JvmOptimizationPreset.AutoSmart)
        {
            if (javaMajorVersion >= 21 && maxMemoryMb >= 3072)
                effective = JvmOptimizationPreset.ZgcLowLatency;
            else if (maxMemoryMb <= 2048)
                effective = JvmOptimizationPreset.LowMemoryCompact;
            else
                effective = JvmOptimizationPreset.G1GcTuned;
        }

        switch (effective)
        {
            case JvmOptimizationPreset.ZgcLowLatency:
                if (javaMajorVersion >= 24)
                {
                    // JDK 24/25+ (JEP 490): Generational ZGC is the default and -XX:+ZGenerational was removed
                    args.Add("-XX:+UseZGC");
                    args.Add("-XX:+AlwaysPreTouch");
                    args.Add("-XX:+DisableExplicitGC");
                }
                else if (javaMajorVersion >= 21)
                {
                    args.Add("-XX:+UseZGC");
                    args.Add("-XX:+ZGenerational");
                    args.Add("-XX:+UnlockExperimentalVMOptions");
                    args.Add("-XX:+AlwaysPreTouch");
                    args.Add("-XX:+DisableExplicitGC");
                }
                else if (javaMajorVersion >= 17)
                {
                    args.Add("-XX:+UseZGC");
                    args.Add("-XX:+AlwaysPreTouch");
                    args.Add("-XX:+DisableExplicitGC");
                }
                else
                {
                    // Java 8 fallback to tuned G1GC
                    AddG1TunedFlags(args, javaMajorVersion);
                }
                break;

            case JvmOptimizationPreset.G1GcTuned:
                AddG1TunedFlags(args, javaMajorVersion);
                break;

            case JvmOptimizationPreset.LowMemoryCompact:
                args.Add("-XX:+UseG1GC");
                args.Add("-XX:MaxGCPauseMillis=100");
                args.Add("-XX:MinHeapFreeRatio=15");
                args.Add("-XX:MaxHeapFreeRatio=30");
                args.Add("-XX:+DisableExplicitGC");
                break;

            case JvmOptimizationPreset.VanillaDefault:
            default:
                break;
        }

        return args;
    }

    private static void AddG1TunedFlags(List<string> args, int javaMajorVersion)
    {
        args.Add("-XX:+UseG1GC");
        args.Add("-XX:+ParallelRefProcEnabled");
        args.Add("-XX:MaxGCPauseMillis=150");
        args.Add("-XX:+UnlockExperimentalVMOptions");
        args.Add("-XX:+DisableExplicitGC");
        args.Add("-XX:+AlwaysPreTouch");
        args.Add("-XX:G1NewSizePercent=30");
        args.Add("-XX:G1MaxNewSizePercent=40");
        args.Add("-XX:G1HeapRegionSize=8M");
        args.Add("-XX:G1ReservePercent=20");
        args.Add("-XX:G1HeapWastePercent=5");
        args.Add("-XX:G1MixedGCCountTarget=4");
        args.Add("-XX:InitiatingHeapOccupancyPercent=15");
        args.Add("-XX:G1MixedGCLiveThresholdPercent=90");
        args.Add("-XX:G1RSetUpdatingPauseTimePercent=5");
        args.Add("-XX:SurvivorRatio=32");
        args.Add("-XX:+PerfDisableSharedMem");
        args.Add("-XX:MaxTenuringThreshold=1");
        if (javaMajorVersion >= 17)
            args.Add("-XX:+UseStringDeduplication");
    }

    public static string GetPresetDescription(JvmOptimizationPreset preset) => preset switch
    {
        JvmOptimizationPreset.AutoSmart => "根据 Java 版本与内存自动选择最佳方案 (Java 21 启用分代 ZGC，其余启用调优 G1GC)",
        JvmOptimizationPreset.G1GcTuned => "Aikar 风格深度调优 G1GC，兼顾吞吐量与流畅帧率，适合大型整合包",
        JvmOptimizationPreset.ZgcLowLatency => "超低延迟分代 ZGC (Java 21+)，几乎彻底消除 GC 停顿卡顿",
        JvmOptimizationPreset.LowMemoryCompact => "及时归还空闲堆内存，适合 8GB 或低配轻薄本",
        JvmOptimizationPreset.VanillaDefault => "不附加额外 GC 参数，完全使用 JVM 默认配置",
        _ => ""
    };

    public static void TrimLauncherMemory()
    {
        DwmHelper.TrimWorkingSet();
    }
}
