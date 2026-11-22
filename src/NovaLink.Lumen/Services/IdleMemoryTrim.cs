using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace NovaLink.Lumen.Services;

/// <summary>
/// 空闲内存回收：应用长时间无输入或切到后台后，把工作集交还给系统。
/// 这是纯工作集裁剪，不销毁页面、纹理或视觉效果，恢复交互时由系统按需换页。
/// </summary>
internal static class IdleMemoryTrim
{
    // 8 秒就开始压工作集太激进：用户只是停下来看一页，下一帧交互就要等缺页中断。
    // 60 秒没有输入才算「真空闲」，之后每 60 秒压一次，而不是每 10 秒。
    private static readonly TimeSpan IdleBeforeTrim = TimeSpan.FromSeconds(60);
    private const long RepeatIntervalMs = 60_000;
    private static DispatcherQueueTimer? _timer;
    private static Window? _window;
    private static long _lastActivityTicks;
    private static int _trimming;

    public static void Start(DispatcherQueue queue, Window? window)
    {
        if (_timer is not null) return;
        _window = window;
        _lastActivityTicks = Environment.TickCount64;
        _timer = queue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(4);
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        if (window is not null) window.Activated += OnWindowActivated;
    }

    public static void Stop()
    {
        if (_timer is { } timer)
        {
            timer.Stop();
            _timer = null;
        }
        if (_window is { } window) window.Activated -= OnWindowActivated;
        _window = null;
    }

    /// <summary>任何鼠标、键盘或窗口激活都算活动，重置空闲计时。</summary>
    public static void NoteActivity() => _lastActivityTicks = Environment.TickCount64;

    private static void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            // 失焦（点一下别的窗口）不等于空闲：只记时间，裁剪交给 60 秒判据，
            // 否则来回切窗口每次都会压一次工作集，回来第一帧就要等换页。
            _lastActivityTicks = Environment.TickCount64;
        }
        else
        {
            NoteActivity();
        }
    }

    private static void Tick()
    {
        if (Environment.TickCount64 - _lastActivityTicks < (long)IdleBeforeTrim.TotalMilliseconds) return;
        Trim();
        // 持续空闲时每 60 秒再压一次；有输入就重新计时。
        _lastActivityTicks = Environment.TickCount64 - (long)IdleBeforeTrim.TotalMilliseconds + RepeatIntervalMs;
    }

    private static void Trim()
    {
        if (Interlocked.Exchange(ref _trimming, 1) != 0) return;
        var startedAt = Stopwatch.GetTimestamp();
        _ = Task.Run(() =>
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                // 这里曾经跑一次阻塞式全量 GC（blocking: true）。实测每次把 UI 线程按住
                // 140 ms 左右，于是每 12 秒出现一次肉眼可见的掉帧（日志里「窗口帧间隔 33–54 ms」
                // 与「工作集裁剪 2 次 14x ms」总是成对出现）。改回非阻塞请求，让 GC 自己挑时机。
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
                // 两轮：第一轮交还大部分页，第二轮把刚被换入的少量页也交还。原来跑五轮、
                // 每轮间隔 100ms，空闲时每 10 秒就在后台制造半秒的换页 IO，反而让下一次
                // 交互要先等缺页中断——压缩次数比次数本身重要。
                for (var i = 0; i < 2; i++)
                {
                    EmptyWorkingSet(process.Handle);
                    Thread.Sleep(60);
                }
            }
            catch
            {
                // 工作集裁剪只是优化，失败不影响功能。
            }
            finally
            {
                Interlocked.Exchange(ref _trimming, 0);
                // 只在 HUD 打开（排查卡顿）时记账：裁完之后紧跟着的换页尖峰需要这个时间点对照。
                if (Controls.PerfTrace.On)
                {
                    var milliseconds = (Stopwatch.GetTimestamp() - startedAt) * 1000.0 / Stopwatch.Frequency;
                    AppLog.Info("perf", "空闲裁剪 2 次 " + milliseconds.ToString("0") + " ms");
                }
            }
        });
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);
}
