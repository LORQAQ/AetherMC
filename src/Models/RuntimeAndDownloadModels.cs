namespace AetherMC.Models;

public class DownloadItem
{
    public string DisplayName { get; set; } = string.Empty;
    public List<string> CandidateUrls { get; set; } = new();
    public string DestinationPath { get; set; } = string.Empty;
    public string? ExpectedSha1 { get; set; }
    public string? ExpectedSha512 { get; set; }
    public long ExpectedSize { get; set; }
}

public class DownloadProgressSnapshot
{
    public string TaskName { get; set; } = string.Empty;
    public string CurrentStage { get; set; } = string.Empty;
    public int CompletedFiles { get; set; }
    public int TotalFiles { get; set; }
    public long DownloadedBytes { get; set; }
    public long TotalBytes { get; set; }
    public double BytesPerSecond { get; set; }
    public double Percent { get; set; }
    public bool IsIndeterminate { get; set; }

    public string SpeedText => BytesPerSecond switch
    {
        >= 1024 * 1024 => $"{BytesPerSecond / (1024.0 * 1024.0):F2} MB/s",
        >= 1024 => $"{BytesPerSecond / 1024.0:F1} KB/s",
        _ => $"{BytesPerSecond:F0} B/s"
    };

    public string CountText => TotalFiles > 0 ? $"{CompletedFiles}/{TotalFiles}" : "";
}

public class JavaRuntimeInfo
{
    public string JavaExePath { get; set; } = string.Empty;
    public string JavawExePath { get; set; } = string.Empty;
    public int MajorVersion { get; set; }
    public string FullVersion { get; set; } = string.Empty;
    public string Vendor { get; set; } = "Unknown";
    public bool Is64Bit { get; set; } = true;
    public string SourceTag { get; set; } = "系统检测";

    public string DisplayName => $"Java {MajorVersion} ({Vendor}, {(Is64Bit ? "64位" : "32位")}) - {FullVersion}";

    public override string ToString() => DisplayName;
}

public class MirrorPingResult
{
    public MirrorSourceMode Mode { get; set; }
    public string Name { get; set; } = string.Empty;
    public int LatencyMs { get; set; } = -1;
    public bool IsReachable => LatencyMs >= 0;
    public string DisplayText => IsReachable ? $"{Name} ({LatencyMs} ms)" : $"{Name} (超时)";
}

public class SystemMemorySnapshot
{
    public long TotalPhysicalMb { get; set; }
    public long AvailablePhysicalMb { get; set; }
    public long LauncherWorkingSetMb { get; set; }
    public double MemoryLoadPercent { get; set; }
}

public class CrashDiagnosis
{
    public string Title { get; set; } = string.Empty;
    public string Explanation { get; set; } = string.Empty;
    public string SuggestedFix { get; set; } = string.Empty;
    public int? RecommendedJavaVersion { get; set; }
    public bool SuggestMoreMemory { get; set; }
}
