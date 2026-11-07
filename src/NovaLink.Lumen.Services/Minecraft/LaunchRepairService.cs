using NovaLink.Lumen.Core;
using NovaLink.Lumen.Core.Models;
using NovaLink.Lumen.Services.Http;
using NovaLink.Lumen.Services.Java;
using NovaLink.Lumen.Services.Storage;

namespace NovaLink.Lumen.Services.Minecraft;

/// <summary>一键修复结果。Ok 表示是否真的做了可能生效的修改；Summary 给弹窗标题，Detail 给逐条展示的动作说明。</summary>
public sealed record RepairResult(bool Ok, string Summary, string Detail);

/// <summary>
/// 崩溃后的一键修复：按 CrashDiagnosis 做尽量安全的自愈动作。
/// 安全边界：绝不删除 mods、世界存档、账户数据，只清理可再生成的原生库缓存，并调整内存/Java/高性能模式。
/// </summary>
public static class LaunchRepairService
{
    private const string LogArea = "repair";
    private const int DefaultMemoryMb = 4096;
    private const int MaxMemoryMb = 16384;

    /// <summary>崩溃后调用（游戏已经退出，state 里带诊断结果与退出码）。</summary>
    public static Task<RepairResult> TryRepairAsync(GameState state, InstanceSummary instance, string logFile,
        CancellationToken ct = default)
        // state 理论上不会为空，但调用方在竞态下可能传 null，这里按「未知」兜底而不是抛异常。
        => TryRepairCoreAsync(instance, logFile, state?.Reason, state?.ExitCode, ct);

    /// <summary>启动失败（进程还没起来）时调用：没有 GameState，直接用诊断结果，诊断为空按未知处理。</summary>
    public static Task<RepairResult> TryRepairAsync(InstanceSummary instance, string? logFile,
        CrashDiagnosis? diagnosis, CancellationToken ct = default)
        => TryRepairCoreAsync(instance, logFile, diagnosis, null, ct);

    private static async Task<RepairResult> TryRepairCoreAsync(InstanceSummary? instance, string? logFile,
        CrashDiagnosis? diagnosis, int? exitCode, CancellationToken ct)
    {
        if (instance is null || string.IsNullOrWhiteSpace(instance.Id))
            return new RepairResult(false, "无法修复", "没有拿到实例信息，请回到版本页重新启动一次。");

        var actions = new List<string>();
        try
        {
            ct.ThrowIfCancellationRequested();
            var diag = diagnosis;
            if (diag is null && !string.IsNullOrWhiteSpace(logFile) && File.Exists(logFile))
            {
                try
                {
                    diag = CrashAnalyzer.Analyze(await File.ReadAllTextAsync(logFile, ct), exitCode);
                }
                catch (Exception ex)
                {
                    AppLog.Warn(LogArea, "读取崩溃日志失败：" + ex.Message);
                }
            }

            var title = diag?.Title ?? "";
            var env = CreateEnvironment();
            AppLog.Info(LogArea, "开始一键修复：实例 " + instance.Id + "，诊断 " + (string.IsNullOrWhiteSpace(title) ? "未知" : title));

            if (title.Contains("内存"))
            {
                var settings = env.Settings.Settings;
                var old = settings.Memory > 0 ? settings.Memory : DefaultMemoryMb;
                if (old >= MaxMemoryMb)
                {
                    actions.Add("当前已分配 " + old + " MB，已到上限，无法继续翻倍。");
                    actions.Add("建议：移出占用内存较多的模组或降低渲染距离。");
                    return Result(false, "内存已是上限", actions);
                }
                var next = Math.Min(MaxMemoryMb, old * 2);
                settings.Memory = next;
                env.Settings.Save();
                actions.Add("已把游戏内存从 " + old + " MB 提高到 " + next + " MB。");
                if (diag is not null) actions.Add(diag.Suggestion);
                return Result(true, "已提高游戏内存", actions);
            }

            if (title.Contains("Java 版本"))
            {
                var runtimes = await env.Java.DetectAsync(true, ct);
                var best = runtimes
                    .OrderByDescending(r => r.Major)
                    .ThenByDescending(r => r.Version, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (best is null)
                {
                    actions.Add("没有检测到任何可用的 Java 运行时。");
                    actions.Add("请在设置里安装 Java 21 或更高版本后再试。");
                    return Result(false, "没有找到可用的 Java", actions);
                }
                var before = string.IsNullOrWhiteSpace(env.Settings.Settings.JavaPath)
                    ? "自动选择"
                    : env.Settings.Settings.JavaPath;
                env.Settings.Settings.JavaPath = best.Path;
                env.Settings.Save();
                actions.Add("已把默认 Java 从「" + before + "」切换为 Java " + best.Major + "（" + best.Path + "）。");
                return Result(true, "已切换到 Java " + best.Major, actions);
            }

            if (title.Contains("本地运行库") || title.Contains("文件读写"))
            {
                var changed = await CleanNativesAsync(env, instance, actions, ct);
                if (diag is not null) actions.Add(diag.Suggestion);
                return Result(changed, changed ? "已清理并重新校验文件" : "文件清理未完成", actions);
            }

            if (title.Contains("磁盘"))
            {
                actions.Add("清理系统盘或游戏所在磁盘的空间后再启动。");
                if (diag is not null)
                {
                    actions.Add(diag.Detail);
                    actions.Add(diag.Suggestion);
                }
                return Result(false, "磁盘空间不足", actions);
            }

            if (title.Contains("显卡") || title.Contains("OpenGL"))
            {
                var changed = DisablePerformanceMode(env.Settings, "显卡或 OpenGL 不可用（" + title + "）", actions);
                actions.Add(diag?.Suggestion ?? "更新显卡驱动后再试。");
                return Result(changed, changed ? "已关闭高性能模式" : "需要更新显卡驱动", actions);
            }

            if (title.Contains("模组"))
            {
                // 绝不自动删除模组：模组冲突往往需要玩家自己判断，这里只给建议。
                actions.Add("没有删除任何模组或存档。");
                if (diag is not null)
                {
                    actions.Add(diag.Detail);
                    actions.Add(diag.Suggestion);
                }
                return Result(false, "需要手动调整模组", actions);
            }

            if (title.Contains("网络") || title.Contains("登录") || title.Contains("强制结束") || title.Contains("栈溢出"))
            {
                actions.Add("这类问题不需要改动游戏文件。");
                if (diag is not null)
                {
                    actions.Add(diag.Detail);
                    actions.Add(diag.Suggestion);
                }
                return Result(false, "需要手动处理", actions);
            }

            // 未知原因：最保守的自愈组合——清理可再生成的原生库、重新校验文件、关闭高性能模式。
            var repaired = await CleanNativesAsync(env, instance, actions, ct);
            repaired |= DisablePerformanceMode(env.Settings,
                "上次崩溃原因未知（" + (string.IsNullOrWhiteSpace(title) ? "无诊断" : title) + "）", actions);
            actions.Add("建议：更新显卡驱动；仍崩溃时逐个移出最近添加的模组。");
            return Result(repaired, "已清理并重新校验", actions);
        }
        catch (OperationCanceledException)
        {
            return new RepairResult(false, "修复已取消", "修复操作被取消，游戏文件没有变化。");
        }
        catch (Exception ex)
        {
            AppLog.Error(LogArea, "一键修复失败：", ex);
            actions.Add("修复过程中出错：" + ex.Message);
            return new RepairResult(false, "修复失败", string.Join(Environment.NewLine, actions));
        }
    }

    /// <summary>删除实例的 natives 缓存并重新校验/补齐游戏文件（可再生成，不会碰 mods 与存档）。</summary>
    private static async Task<bool> CleanNativesAsync(RepairEnv env, InstanceSummary instance, List<string> actions,
        CancellationToken ct)
    {
        var changed = false;
        var natives = Path.Combine(env.Settings.Settings.GameRoot, "versions", instance.Id, "natives");
        try
        {
            if (Directory.Exists(natives))
            {
                Directory.Delete(natives, true);
                actions.Add("已清理原生库缓存：" + natives);
                changed = true;
            }
        }
        catch (Exception ex)
        {
            actions.Add("清理原生库缓存失败（可能被游戏或杀毒软件占用）：" + ex.Message);
            AppLog.Warn(LogArea, "清理原生库缓存失败：" + ex.Message);
        }

        try
        {
            await env.Launch.EnsureInstallAsync(instance.Id, null, ct);
            actions.Add("已重新校验并补齐游戏文件。");
            changed = true;
        }
        catch (Exception ex)
        {
            actions.Add("重新校验游戏文件失败：" + ex.Message);
            AppLog.Warn(LogArea, "重新校验游戏文件失败：" + ex.Message);
        }
        return changed;
    }

    /// <summary>关闭高性能模式；返回是否真的改了设置（本来就没开则返回 false）。</summary>
    private static bool DisablePerformanceMode(SettingsService settings, string reason, List<string> actions)
    {
        var current = settings.Settings;
        if (!current.InGamePerformance)
        {
            actions.Add("高性能模式原本未开启，未做修改。");
            return false;
        }
        try
        {
            current.InGamePerformance = false;
            current.InGamePerformanceRollbacks++;
            current.InGamePerformanceRollbackReason = reason;
            settings.Save();
            actions.Add("已关闭高性能模式（原因：" + reason + "）。");
            return true;
        }
        catch (Exception ex)
        {
            actions.Add("关闭高性能模式失败：" + ex.Message);
            AppLog.Warn(LogArea, "关闭高性能模式失败：" + ex.Message);
            return false;
        }
    }

    private static RepairResult Result(bool ok, string summary, List<string> actions)
        => new(ok, summary, string.Join(Environment.NewLine, actions));

    private sealed record RepairEnv(SettingsService Settings, JavaService Java, LaunchService Launch);

    /// <summary>
    /// 修复服务是静态入口，Services 层没有服务定位器，因此这里按当前数据目录自建一套最小依赖。
    /// 只用到设置、Java 检测与 EnsureInstallAsync，不需要账号/登录服务（见 LaunchService.CreateForMaintenance）。
    /// </summary>
    private static RepairEnv CreateEnvironment()
    {
        var paths = new AppPaths();
        var settings = new SettingsService(paths);
        var java = new JavaService(paths, settings);
        var installer = new JavaInstallerService(paths, settings, java, new HttpService());
        var launch = LaunchService.CreateForMaintenance(paths, settings, java, installer);
        return new RepairEnv(settings, java, launch);
    }
}
