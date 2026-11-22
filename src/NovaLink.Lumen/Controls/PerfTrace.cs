using System;
using System.Diagnostics;

namespace NovaLink.Lumen.Controls;

/// <summary>
/// 只在 PerfMetrics.Enabled（--perf-hud 或 F9）时生效的耗时探针：把 UI 线程上超过阈值的
/// 操作写进 [perf] 日志，用来把「窗口帧间隔尖峰」对上具体操作。关闭时只剩一次取时间戳。
/// 正式使用不开 HUD 时不会产生任何日志，也不做 Stopwatch 读取。
/// </summary>
internal static class PerfTrace
{
    /// <summary>默认落盘阈值：低于 2.5 ms 的操作即使每次都跑也不会被当成卡顿来源。</summary>
    public const double DefaultThresholdMs = 2.5;

    public static bool On => PerfMetrics.Enabled;

    public static long Begin() => PerfMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;

    public static void End(string label, long startTimestamp, double thresholdMs = DefaultThresholdMs)
    {
        if (startTimestamp == 0) return;
        var milliseconds = (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;
        if (milliseconds < thresholdMs) return;
        // 同时喂给 HUD：日志不可用时（本机启动器不落盘）也能直接在屏幕上看到最近的慢操作。
        PerfMetrics.ReportTrace(label, milliseconds);
        Services.AppLog.Warn("perf",
            "UI 耗时 " + label + " " + milliseconds.ToString("0.0") + " ms（页面 " +
            (Views.ShellPage.Current?.ActiveTag ?? "?") + "）");
    }
}
