using System;
using System.Diagnostics;

namespace NovaLink.Lumen.Controls;

/// <summary>
/// 轻量帧率采样器：只保留最近若干帧的间隔，供 --perf-hud 使用。
/// 背景帧由 AuroraBackdrop 每次真正绘制时写入，窗口帧由 PerfHud 在
/// CompositionTarget.Rendering 回调里写入；HUD 隐藏时 Enabled=false，不产生采样开销。
/// </summary>
internal static class PerfMetrics
{
    public const int Capacity = 360;
    private const double MinFrameMs = 0.01;
    private const double MaxFrameMs = 2000.0;

    private static readonly double[] _background = new double[Capacity];
    private static readonly double[] _window = new double[Capacity];
    private static int _backgroundCount;
    private static int _backgroundHead;
    private static int _windowCount;
    private static int _windowHead;
    private static long _lastBackgroundTick;
    private static long _lastWindowTick;

    public static bool Enabled { get; set; }

    /// <summary>最近一次 Lens 折射实际提交的玻璃卡数量与耗时，供 HUD 排查掉帧来源。</summary>
    public static int LensPanes { get; private set; }
    public static double LensMs { get; private set; }
    public static double SnapshotMs { get; private set; }
    public static double DrawMs { get; private set; }

    /// <summary>最近 2 秒内最慢的一次 UI 操作（标签 + 毫秒），显示在 HUD 上做定位。</summary>
    public static string TraceLabel { get; private set; } = "";
    public static double TraceMs { get; private set; }

    private static long _traceWindowStart;

    public static void ReportTrace(string label, double milliseconds)
    {
        // 取窗口内的最大值而不是最后一次：滚动中真正慢的往往只有一两帧，抓屏时大概率已经过去。
        var now = Stopwatch.GetTimestamp();
        if (_traceWindowStart == 0
            || (now - _traceWindowStart) * 1000.0 / Stopwatch.Frequency > 2000)
        {
            _traceWindowStart = now;
            _traceMaxMs = 0;
        }
        if (milliseconds < _traceMaxMs) return;
        _traceMaxMs = milliseconds;
        TraceLabel = label;
        TraceMs = milliseconds;
    }

    private static double _traceMaxMs;

    public static void ReportLens(int panes, double milliseconds)
    {
        LensPanes = panes;
        LensMs = milliseconds;
    }

    /// <summary>登记在案的透镜候选卡数量；和实际上屏的块数一起看，能区分“没登记”和“被裁掉”。</summary>
    public static int LensCandidates { get; private set; }

    /// <summary>透镜剔除原因的一次性快照，只给 HUD 排查用。</summary>
    public static string LensDebug { get; private set; } = "";

    public static void ReportLensDebug(string text) => LensDebug = text;

    public static void ReportLensCandidates(int cards)
    {
        // 取窗口内最大值：候选表会被扫描/摘除清空再重建，只报瞬时值会常年显示 0，看不出真实登记量。
        var now = Stopwatch.GetTimestamp();
        if (_lensWindowStart == 0
            || (now - _lensWindowStart) * 1000.0 / Stopwatch.Frequency > 2000)
        {
            _lensWindowStart = now;
            LensCandidates = 0;
        }
        if (cards > LensCandidates) LensCandidates = cards;
    }

    private static long _lensWindowStart;

    /// <summary>诊断用：透镜登记入口被调用的次数（滚动掉玻璃时区分“没回调”和“回调被拒”）。</summary>
    public static int LensPrepareCalls { get; private set; }

    /// <summary>诊断用：登记时样式判据没通过、被丢弃的次数。</summary>
    public static int LensRejects { get; private set; }

    public static void ReportLensPrepare() => LensPrepareCalls++;

    public static void ReportLensReject() => LensRejects++;

    /// <summary>诊断用：因为已经在候选表里而跳过的次数。</summary>
    public static int LensSkipContains { get; private set; }

    /// <summary>诊断用：因为“祖先已经有玻璃”而跳过的次数。</summary>
    public static int LensSkipAncestor { get; private set; }

    public static void ReportLensSkipContains() => LensSkipContains++;

    public static void ReportLensSkipAncestor() => LensSkipAncestor++;

    public static void ReportDraw(double snapshotMs, double totalMs)
    {
        SnapshotMs = snapshotMs;
        DrawMs = totalMs;
    }

    public static void Reset()
    {
        _backgroundCount = 0;
        _backgroundHead = 0;
        _windowCount = 0;
        _windowHead = 0;
        _lastBackgroundTick = 0;
        _lastWindowTick = 0;
        LensPanes = 0;
        LensMs = 0;
        SnapshotMs = 0;
        DrawMs = 0;
    }

    public static void RecordBackgroundFrame()
    {
        if (!Enabled) return;
        Record(_background, ref _backgroundCount, ref _backgroundHead, ref _lastBackgroundTick);
    }

    public static void RecordWindowFrame()
    {
        if (!Enabled) return;
        Record(_window, ref _windowCount, ref _windowHead, ref _lastWindowTick);
    }

    public static PerfSnapshot Snapshot() => new(
        Summarize(_background, _backgroundCount),
        Summarize(_window, _windowCount));

    private static void Record(double[] buffer, ref int count, ref int head, ref long lastTick)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = lastTick;
        lastTick = now;
        if (previous == 0) return;

        var ms = (now - previous) * 1000.0 / Stopwatch.Frequency;
        if (ms < MinFrameMs || ms > MaxFrameMs) return;

        buffer[head] = ms;
        head = (head + 1) % Capacity;
        if (count < Capacity) count++;
    }

    private static PerfStat Summarize(double[] buffer, int count)
    {
        if (count < 2) return new PerfStat(0, 0, 0, count);

        var copy = new double[count];
        Array.Copy(buffer, copy, count);

        double sum = 0;
        for (var i = 0; i < count; i++) sum += copy[i];

        Array.Sort(copy);
        var lowCount = Math.Max(1, (int)Math.Ceiling(count * 0.01));
        double lowSum = 0;
        for (var i = count - lowCount; i < count; i++) lowSum += copy[i];

        var averageMs = sum / count;
        var lowAverageMs = lowSum / lowCount;
        return new PerfStat(
            averageMs > 0 ? 1000.0 / averageMs : 0,
            averageMs,
            lowAverageMs > 0 ? 1000.0 / lowAverageMs : 0,
            count);
    }
}

internal readonly struct PerfStat
{
    public PerfStat(double fps, double frameMs, double lowFps, int samples)
    {
        Fps = fps;
        FrameMs = frameMs;
        LowFps = lowFps;
        Samples = samples;
    }

    public double Fps { get; }
    public double FrameMs { get; }
    public double LowFps { get; }
    public int Samples { get; }
}

internal readonly struct PerfSnapshot
{
    public PerfSnapshot(PerfStat background, PerfStat window)
    {
        Background = background;
        Window = window;
    }

    public PerfStat Background { get; }
    public PerfStat Window { get; }
}
