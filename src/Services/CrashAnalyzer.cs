using System.Text.RegularExpressions;
using AetherMC.Models;

namespace AetherMC.Services;

public static class CrashAnalyzer
{
    public static CrashDiagnosis Analyze(int exitCode, IReadOnlyList<string> logLines)
    {
        var fullLog = string.Join("\n", logLines);

        // 1. Java version mismatch
        var classVerMatch = Regex.Match(fullLog, @"UnsupportedClassVersionError.*class file version (\d+)\.0");
        if (classVerMatch.Success)
        {
            int classMajor = int.Parse(classVerMatch.Groups[1].Value);
            int neededJava = classMajor - 44; // 65->21, 61->17, 52->8
            return new CrashDiagnosis
            {
                Title = $"Java 版本过低（需要 Java {neededJava}+）",
                Explanation = $"游戏核心或模组使用 Java {neededJava} 编译（class version {classMajor}），当前使用的 Java 版本无法加载它。",
                SuggestedFix = $"请在「设置 → Java 与内存」中一键安装或切换为 Java {neededJava}。",
                RecommendedJavaVersion = neededJava
            };
        }

        // 2. Out of memory
        if (fullLog.Contains("java.lang.OutOfMemoryError", StringComparison.OrdinalIgnoreCase) || exitCode == -805306369)
        {
            return new CrashDiagnosis
            {
                Title = "游戏分配内存不足 (OutOfMemoryError)",
                Explanation = "Minecraft 在加载世界、纹理或大量模组时耗尽了分配的 JVM 堆内存。",
                SuggestedFix = "请调高最大内存分配（原版建议 2048~4096 MB，模组/整合包建议 4096~6144 MB），或在设置中开启「自动智能分配内存」。",
                SuggestMoreMemory = true
            };
        }

        // 3. Mod dependency missing (Fabric / Forge / NeoForge)
        if (fullLog.Contains("ModResolutionException", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("Incompatible mod set", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("Missing or unsupported mandatory dependencies", StringComparison.OrdinalIgnoreCase))
        {
            var modLine = logLines.FirstOrDefault(l =>
                l.Contains("requires", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("Missing", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("Mod ID:", StringComparison.OrdinalIgnoreCase)) ?? "";
            return new CrashDiagnosis
            {
                Title = "模组缺少前置依赖或版本不兼容",
                Explanation = string.IsNullOrWhiteSpace(modLine)
                    ? "已安装的某些 Mod 缺少前置库（如 Fabric API、GeckoLib、Architectury 等）或版本与当前 MC 版本不匹配。"
                    : $"检测到依赖报错：{modLine.Trim()}",
                SuggestedFix = "请在「下载 → 模组」中搜索补装缺失的前置模组，或在「版本 → 模组」中临时禁用冲突模组。"
            };
        }

        // 4. Mixin crash
        if (fullLog.Contains("MixinApplyError", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("MixinTransformerError", StringComparison.OrdinalIgnoreCase))
        {
            return new CrashDiagnosis
            {
                Title = "模组 Mixin 注入冲突",
                Explanation = "两个或多个模组修改了相同的游戏底层类，或某个模组与当前 Minecraft 小版本不兼容。",
                SuggestedFix = "请查看上方日志中报错的 .mixins.json 所属模组，尝试更新或在「版本」中禁用它。"
            };
        }

        // 5. OpenGL / Graphics driver
        if (fullLog.Contains("GLFW error 65542", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("Pixel format not accelerated", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("atio6axx.dll", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("nvoglv64.dll", StringComparison.OrdinalIgnoreCase))
        {
            return new CrashDiagnosis
            {
                Title = "显卡驱动或 OpenGL 环境异常",
                Explanation = "显卡驱动未能正确创建 OpenGL 渲染上下文，常见于显卡驱动过旧或双显卡切换异常。",
                SuggestedFix = "请更新 NVIDIA / AMD / Intel 显卡驱动，并在 Windows 图形设置中将 javaw.exe 设为「高性能」独立显卡。"
            };
        }

        // 6. Corrupted JAR / ClassNotFound
        if (fullLog.Contains("ZipException", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("NoClassDefFoundError", StringComparison.OrdinalIgnoreCase) ||
            fullLog.Contains("Could not find or load main class", StringComparison.OrdinalIgnoreCase))
        {
            return new CrashDiagnosis
            {
                Title = "游戏核心文件或依赖库不完整",
                Explanation = "部分依赖库可能下载中断或损坏。",
                SuggestedFix = "点击「启动游戏」启动器会自动重新校验并补全缺失文件；如仍失败请尝试切换下载镜像源后重试。"
            };
        }

        return new CrashDiagnosis
        {
            Title = $"游戏异常退出（退出码: {exitCode}）",
            Explanation = "未匹配到特定已知崩溃模式，请查看完整日志或 crash-reports 目录中的最新崩溃报告。",
            SuggestedFix = "可点击「复制日志」或前往版本目录查看详细报错信息。"
        };
    }
}
