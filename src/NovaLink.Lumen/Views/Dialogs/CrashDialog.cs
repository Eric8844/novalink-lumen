using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Core;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Minecraft;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Windows.UI;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>一键修复的结果（UI 侧 DTO，避免弹窗直接依赖 Services 的类型）。</summary>
public sealed record RepairOutcome(bool Ok, string Summary, string Detail);

/// <summary>
/// 崩溃/启动失败弹窗：中文诊断 + 日志尾部 + 「一键尝试解决」。
/// 修复动作由调用方注入，弹窗只负责展示进度与结果，失败时必须明确告知用户。
/// </summary>
public static class CrashDialog
{
    private const int TailLines = 26;

    public static Task<bool> ShowAsync(XamlRoot root, string instanceName, GameState state, string? logFile,
        Func<Task<RepairOutcome>>? repair)
    {
        var subtitle = instanceName + " · 退出码 " + state.ExitCode;
        // 日志里没有已知特征时也要给出中文诊断，不能只留一个退出码让用户猜。
        var diagnosis = state.Reason ?? new CrashDiagnosis(
            state.ExitCode == -1 ? "游戏异常退出" : "游戏崩溃",
            "游戏进程以退出码 " + state.ExitCode + " 结束，日志里没有匹配到已知的崩溃特征。",
            "展开下面的日志尾部看 Caused by；刚启动就退出时，可以先点「一键尝试解决」清理原生库并校验文件。");
        return ShowCoreAsync(
            root,
            "游戏崩溃了",
            subtitle,
            null,
            diagnosis,
            state.PerformanceRolledBack,
            logFile,
            repair);
    }

    public static Task<bool> ShowLaunchFailureAsync(XamlRoot root, string instanceName, Exception ex, string? logFile,
        Func<Task<RepairOutcome>>? repair)
    {
        return ShowCoreAsync(
            root,
            "启动失败",
            instanceName,
            ErrorTranslator.Describe(ex),
            null,
            false,
            logFile,
            repair);
    }

    private static async Task<bool> ShowCoreAsync(
        XamlRoot root,
        string title,
        string subtitle,
        string? message,
        CrashDiagnosis? diagnosis,
        bool performanceRolledBack,
        string? logFile,
        Func<Task<RepairOutcome>>? repair)
    {
        RepairOutcome? outcome = null;
        GlassModal modal;
        try
        {
            // 崩溃信息必须让用户看到：进度弹窗通常还开着，这里直接抢占，不再静默降级。
            modal = GlassModal.Show(title, subtitle, 560, takeover: true);
        }
        catch (InvalidOperationException)
        {
            // 主窗口还没准备好（极早期崩溃）：留一条错误日志，进度中心里已有失败记录。
            AppLog.Error("crash", "主窗口未就绪，无法展示崩溃详情：" + (diagnosis?.Title ?? message ?? ""));
            return false;
        }

        if (performanceRolledBack)
            modal.Body.Children.Add(Banner("已自动关闭「游戏内高性能优化」并恢复原来的启动参数，避免继续以可能不稳定的配置启动。"));

        if (diagnosis is not null)
        {
            if (!string.IsNullOrWhiteSpace(diagnosis.Title))
                modal.Body.Children.Add(Text(diagnosis.Title, 15, true, ThemeManager.Text));
            modal.Body.Children.Add(Text(diagnosis.Detail, 12.5, false, ThemeManager.TextSecondary));
            if (!string.IsNullOrWhiteSpace(diagnosis.Suggestion))
                modal.Body.Children.Add(Text("建议：" + diagnosis.Suggestion, 12.5, false, ThemeManager.TextSecondary));
        }
        else if (!string.IsNullOrWhiteSpace(message))
        {
            modal.Body.Children.Add(Text(message, 12.5, false, ThemeManager.TextSecondary));
        }

        var tail = ReadTail(logFile);
        if (tail.Count > 0)
        {
            var log = Text(string.Join(Environment.NewLine, tail), 10.8, false, ThemeManager.TextSecondary);
            log.FontFamily = new FontFamily("Consolas");
            log.TextWrapping = TextWrapping.NoWrap;
            log.IsTextSelectionEnabled = true;

            var scroll = new ScrollViewer
            {
                Content = log,
                Height = 168,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(10, 8, 10, 8),
                Background = ThemeManager.Brush("BrushControlFill", ThemeManager.ControlFill),
                CornerRadius = new CornerRadius(10)
            };
            var toggle = new Button
            {
                Content = "查看日志尾部（" + tail.Count + " 行）",
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(9),
                Background = ThemeManager.Brush("BrushControlFill", ThemeManager.ControlFill),
                Foreground = ThemeManager.Brush("BrushTextSecondary", ThemeManager.TextSecondary),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            scroll.Visibility = Visibility.Collapsed;
            toggle.Click += (_, _) =>
            {
                var show = scroll.Visibility == Visibility.Collapsed;
                scroll.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (show) toggle.Content = "收起日志";
                else toggle.Content = "查看日志尾部（" + tail.Count + " 行）";
            };
            modal.Body.Children.Add(toggle);
            modal.Body.Children.Add(scroll);
        }

        if (!string.IsNullOrWhiteSpace(logFile) && File.Exists(logFile))
        {
            var open = new Button
            {
                Content = "打开完整日志",
                Height = 32,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(9),
                Background = ThemeManager.Brush("BrushControlFill", ThemeManager.ControlFill),
                Foreground = ThemeManager.Brush("BrushTextSecondary", ThemeManager.TextSecondary),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            open.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + logFile + "\"")
                    {
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    AppLog.Error("crash", "打开日志失败", ex);
                }
            };
            modal.Body.Children.Add(open);
        }

        if (repair is null)
        {
            modal.PrimaryText = "知道了";
        }
        else
        {
            modal.PrimaryText = "一键尝试解决";
            modal.PrimaryInvoked = async () =>
            {
                modal.SetBusy(true);
                var busy = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
                busy.Children.Add(new ProgressRing { IsActive = true, Width = 18, Height = 18 });
                busy.Children.Add(Text("正在尝试修复，最多等 90 秒…", 12, false, ThemeManager.TextSecondary));
                modal.Body.Children.Add(busy);
                try
                {
                    var work = repair();
                    var finished = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(90)));
                    outcome = finished == work
                        ? await work
                        : new RepairOutcome(false, "自动修复超时", "修复步骤超过 90 秒仍未结束，可能是文件被占用或网络卡住。请关闭游戏后重试，或手动打开日志排查。");
                }
                catch (Exception ex)
                {
                    AppLog.Error("crash", "一键修复异常", ex);
                    outcome = new RepairOutcome(false, "自动修复出错", ErrorTranslator.Describe(ex));
                }
                finally
                {
                    modal.Close();
                }
            };
        }
        modal.SecondaryText = "关闭";

        var clicked = await modal.WaitAsync();
        if (!clicked || outcome is null) return clicked;

        await ShowResultAsync(outcome, diagnosis, logFile);
        return true;
    }

    private static async Task ShowResultAsync(RepairOutcome outcome, CrashDiagnosis? diagnosis, string? logFile)
    {
        AppLog.Info("crash", "展示修复结果：" + (outcome.Ok ? "成功" : "失败") + " · " + outcome.Summary);
        GlassModal modal;
        try
        {
            modal = GlassModal.Show(outcome.Ok ? "已尝试修复" : "自动修复没能解决", null, 520, takeover: true);
        }
        catch (Exception ex)
        {
            AppLog.Error("crash", "修复结果弹窗打开失败", ex);
            return;
        }

        modal.Body.Children.Add(Text(outcome.Summary, 14, true, ThemeManager.Text));
        if (!string.IsNullOrWhiteSpace(outcome.Detail))
            modal.Body.Children.Add(Text(outcome.Detail, 12.5, false, ThemeManager.TextSecondary));

        if (outcome.Ok)
        {
            modal.Body.Children.Add(Text("请重新启动游戏验证。如果仍然崩溃，说明问题不在启动参数或文件完整性上，建议把日志发给我们。", 12.5, false, ThemeManager.TextSecondary));
        }
        else
        {
            if (diagnosis is not null && !string.IsNullOrWhiteSpace(diagnosis.Suggestion))
                modal.Body.Children.Add(Text("还可以试试：" + diagnosis.Suggestion, 12.5, false, ThemeManager.TextSecondary));
            if (!string.IsNullOrWhiteSpace(logFile))
                modal.Body.Children.Add(Text("日志：", 12, false, ThemeManager.TextSecondary));
        }

        modal.PrimaryText = "知道了";
        modal.HideSecondary();
        await modal.WaitAsync();
    }

    private static List<string> ReadTail(string? logFile)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(logFile) || !File.Exists(logFile)) return lines;
        try
        {
            using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var queue = new Queue<string>();
            while (reader.ReadLine() is { } line)
            {
                queue.Enqueue(line);
                if (queue.Count > TailLines) queue.Dequeue();
            }
            lines.AddRange(queue);
        }
        catch (Exception ex)
        {
            AppLog.Error("crash", "读取日志尾部失败", ex);
        }
        return lines;
    }

    private static Border Banner(string message) => new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xB0, 0x4A)),
        BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xB0, 0x4A)),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(12, 10, 12, 10),
        Child = Text(message, 12.5, false, ThemeManager.Text)
    };

    private static TextBlock Text(string value, double size, bool semibold, Color color) => new()
    {
        Text = value,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        LineHeight = size * 1.6,
        Foreground = new SolidColorBrush(color),
        FontWeight = semibold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
    };
}
