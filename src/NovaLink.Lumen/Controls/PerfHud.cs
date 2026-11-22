using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using NovaLink.Lumen.Startup;

namespace NovaLink.Lumen.Controls;

/// <summary>
/// 性能 HUD：显示背景实时帧率、窗口帧率、帧时间与 1% Low。
/// 用代码构建而不是 XAML，避免给调试面板引入资源字典依赖；面板不参与命中测试。
/// </summary>
public sealed class PerfHud : ContentControl
{
    private readonly Border _panel;
    private readonly TextBlock _title;
    private readonly TextBlock _backgroundText;
    private readonly TextBlock _windowText;
    private readonly TextBlock _lensText;
    private readonly TextBlock _frameText;
    private readonly TextBlock _traceText;
    private readonly TextBlock _usageText;
    private readonly TextBlock _footerText;
    private bool _running;
    private int _frameTick;
    private long _lastCompositionTick;
    private long _lastStallLogTick;
    /// <summary>超过这个间隔就算一次窗口卡顿（两帧没出图）。</summary>
    private const double StallMs = 32.0;
    private long _stallWindowStart;
    private int _stallCount;
    private double _stallMaxMs;
    private long _usageTick;
    private TimeSpan _usageCpu;
    private double _cpuCores;
    private double _ramMb;
    private double _gcMb;

    public PerfHud()
    {
        MinWidth = 332;
        MaxWidth = 460;
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;

        _title = new TextBlock
        {
            Text = StartupOptions.Current.FpsLimit > 0
                ? "PERF HUD · 背景锁 " + StartupOptions.Current.FpsLimit
                : "PERF HUD",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 9,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            CharacterSpacing = 140,
            Margin = new Thickness(0, 0, 0, 2)
        };
        _backgroundText = MakeLine();
        _windowText = MakeLine();
        _lensText = MakeLine();
        _frameText = MakeLine();
        _traceText = MakeLine();
        _usageText = MakeLine();
        _footerText = new TextBlock
        {
            Text = $"采样窗口 {PerfMetrics.Capacity} 帧 · F9 隐藏",
            FontFamily = new FontFamily("Consolas"),
            FontSize = 9.5,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var panel = new StackPanel { Spacing = 1 };
        panel.Children.Add(_title);
        panel.Children.Add(_backgroundText);
        panel.Children.Add(_windowText);
        panel.Children.Add(_lensText);
        panel.Children.Add(_frameText);
        panel.Children.Add(_traceText);
        panel.Children.Add(_usageText);
        panel.Children.Add(_footerText);
        _panel = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 12, 9),
            Child = panel
        };
        Content = _panel;

        ApplyTheme();
        Unloaded += (_, _) => Stop();
    }

    public void ShowHud()
    {
        if (_running)
        {
            Visibility = Visibility.Visible;
            UpdateText();
            return;
        }

        _running = true;
        _frameTick = 0;
        Visibility = Visibility.Visible;
        PerfMetrics.Reset();
        PerfMetrics.Enabled = true;
        UpdateText();
        CompositionTarget.Rendering += OnRendering;
    }

    public void HideHud()
    {
        if (!_running)
        {
            Visibility = Visibility.Collapsed;
            return;
        }
        Stop();
        Visibility = Visibility.Collapsed;
    }

    public void Toggle()
    {
        if (_running) HideHud();
        else ShowHud();
    }

    public void ApplyTheme()
    {
        // 调试面板要压住正文，不能像普通玻璃卡一样透出背后的列表。
        _panel.Background = new SolidColorBrush(ThemeManager.IsLight
            ? Color.FromArgb(0xF6, 0xF4, 0xF8, 0xFC)
            : Color.FromArgb(0xF2, 0x07, 0x0D, 0x17));
        _panel.BorderBrush = ThemeManager.Brush("BrushGlassRim",
            ThemeManager.IsLight ? Color.FromArgb(0x33, 0x0C, 0x1B, 0x2C) : Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF));
        _title.Foreground = ThemeManager.BrushAccent;
        _footerText.Foreground = ThemeManager.BrushTextTertiary;
        _backgroundText.Foreground = ThemeManager.BrushText;
        _windowText.Foreground = ThemeManager.BrushTextSecondary;
        _lensText.Foreground = ThemeManager.BrushTextSecondary;
        _frameText.Foreground = ThemeManager.BrushTextTertiary;
        _traceText.Foreground = ThemeManager.BrushTextTertiary;
        _usageText.Foreground = ThemeManager.BrushTextTertiary;
    }

    private void Stop()
    {
        if (!_running) return;
        CompositionTarget.Rendering -= OnRendering;
        _running = false;
        PerfMetrics.Enabled = false;
    }

    private void OnRendering(object? sender, object e)
    {
        if (!_running) return;
        // 合成回调本身被拖慢就是「窗口卡顿」的定义：这里记下每个超过 32 ms 的间隔，
        // 顺便带上当前页面，和 PerfTrace 打出的具体操作耗时对照即可定位来源。
        var tick = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_lastCompositionTick != 0)
        {
            var milliseconds = (tick - _lastCompositionTick) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // 两秒一个统计窗口：屏幕上直接看到「最近卡了几次、最长多久」，不依赖日志落盘。
            if (_stallWindowStart == 0
                || (tick - _stallWindowStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency > 2000)
            {
                _stallWindowStart = tick;
                _stallCount = 0;
                _stallMaxMs = 0;
            }
            if (milliseconds > StallMs)
            {
                _stallCount++;
                if (milliseconds > _stallMaxMs) _stallMaxMs = milliseconds;
            }
            if (milliseconds > 32 && Environment.TickCount64 - _lastStallLogTick > 250)
            {
                _lastStallLogTick = Environment.TickCount64;
                NovaLink.Lumen.Services.AppLog.Warn("perf",
                    "窗口帧间隔 " + milliseconds.ToString("0") + " ms，页面 " +
                    (NovaLink.Lumen.Views.ShellPage.Current?.ActiveTag ?? "?"));
            }
        }
        _lastCompositionTick = tick;
        if (tick - _usageTick > System.Diagnostics.Stopwatch.Frequency) SampleUsage();
        PerfMetrics.RecordWindowFrame();
        if (++_frameTick < 12) return;
        _frameTick = 0;
        UpdateText();
    }

    private void UpdateText()
    {
        var snapshot = PerfMetrics.Snapshot();
        _backgroundText.Text = "背景   " + Describe(snapshot.Background);
        _windowText.Text = "窗口   " + Describe(snapshot.Window);
        _lensText.Text = "玻璃   " + PerfMetrics.LensPanes + "/" + PerfMetrics.LensCandidates + " 块   " +
                         Format(PerfMetrics.LensMs) + " ms   登记 " + PerfMetrics.LensPrepareCalls + " 拒 " + PerfMetrics.LensRejects +
                         " 重 " + PerfMetrics.LensSkipContains + " 嵌 " + PerfMetrics.LensSkipAncestor +
                         (PerfMetrics.LensDebug.Length == 0 ? "" : "  " + PerfMetrics.LensDebug);
        _frameText.Text = "帧内   快照 " + Format(PerfMetrics.SnapshotMs) + " ms · 总计 " +
                          Format(PerfMetrics.DrawMs) + " ms";
        _traceText.Text = "慢操作 " + (PerfMetrics.TraceLabel.Length == 0
            ? "—"
            : PerfMetrics.TraceLabel + " " + Format(PerfMetrics.TraceMs) + " ms")
            + "  ·  卡顿 " + _stallCount + " 次 最长 " + Format(_stallMaxMs) + " ms";
        _usageText.Text = "占用   CPU " + _cpuCores.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                          " 核 · 内存 " + _ramMb.ToString("0") + " MB · GC " + _gcMb.ToString("0") + " MB";
    }

    /// <summary>每秒采一次进程 CPU 与内存，避免每帧读 Process 造成额外开销。</summary>
    private void SampleUsage()
    {
        try
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            var cpu = proc.TotalProcessorTime;
            if (_usageTick > 0 && _usageCpu > TimeSpan.Zero)
            {
                var elapsed = (now - _usageTick) / (double)System.Diagnostics.Stopwatch.Frequency;
                if (elapsed > 0.2) _cpuCores = (cpu - _usageCpu).TotalSeconds / elapsed;
            }
            _usageCpu = cpu;
            _usageTick = now;
            _ramMb = proc.WorkingSet64 / 1048576.0;
            _gcMb = GC.GetTotalMemory(false) / 1048576.0;
        }
        catch
        {
            // 取不到就保持上一次的值，不影响帧率统计。
        }
    }

    private static string Describe(PerfStat stat) =>
        Format(stat.Fps) + " FPS   " + Format(stat.FrameMs) + " ms   1% low " + Format(stat.LowFps);

    private static string Format(double value) =>
        value > 0 && !double.IsNaN(value) && !double.IsInfinity(value)
            ? value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
            : "--.-";

    private static TextBlock MakeLine() => new()
    {
        FontFamily = new FontFamily("Consolas"),
        FontSize = 11.5
    };
}