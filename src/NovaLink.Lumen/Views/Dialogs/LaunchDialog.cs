using Microsoft.UI.Xaml;
using NovaLink.Lumen.Controls;
using NovaLink.Lumen.Core;
using NovaLink.Lumen.Core.Models;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Minecraft;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>Starts a game session and feeds the shared activity stream, mirroring the Electron progress flow.</summary>
public static class LaunchDialog
{
    public static async Task ShowAsync(XamlRoot root, InstanceSummary instance)
    {
        if (LumenRuntime.Launch.State.Phase is GamePhase.Preparing or GamePhase.Starting or GamePhase.Running)
        {
            if (string.Equals(LumenRuntime.Launch.State.InstanceId, instance.Id, StringComparison.OrdinalIgnoreCase)
                && LumenRuntime.Launch.State.Phase == GamePhase.Running)
                LumenRuntime.Launch.Kill();
            else
                await MessageDialog.ShowAsync(root, "游戏正在运行", "请先关闭当前游戏，再启动另一个实例。");
            return;
        }

        var account = LumenRuntime.Accounts.Selected;
        if (account is null)
        {
            var name = await OfflineAccountDialog.ShowAsync(root);
            if (string.IsNullOrWhiteSpace(name)) return;
            try
            {
                await LumenRuntime.Accounts.CreateOfflineAsync(name);
                account = LumenRuntime.Accounts.Selected;
            }
            catch (Exception ex)
            {
                await MessageDialog.ShowAsync(root, "创建账户失败", ErrorTranslator.Describe(ex));
                return;
            }
        }
        if (account is null) return;

        var taskId = "launch:" + instance.Id;
        // StateChanged 由启动线程广播，回调整理发生在后台线程；弹窗/进度都只能在 UI 线程碰。
        var uiQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        using var cts = new CancellationTokenSource();
        var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Progress<T> 的回调是异步投递到 UI 线程的：进程已经 Running(100%) 之后，队列里可能还压着
        // 一堆「校验文件 30%~58%」的旧回调。这里做单调钳制，只允许进度往前，避免把 100% 覆盖回 58%。
        var lastPercent = 0d;
        ProgressCenter.Start(taskId, "启动 " + instance.Name, instance.Loader + " · " + instance.Kernel,
            "launch", "准备启动", "正在检查 Java 与启动参数", true, () => cts.Cancel());

        void Stage(string phase, double percent, string message)
        {
            if (percent < lastPercent) return;
            lastPercent = percent;
            ProgressCenter.Update(taskId, phase, percent, message);
        }
        void Output(string line) => ProgressCenter.Log(taskId, line);
        async void State(GameState state)
        {
            if (!string.Equals(state.InstanceId, instance.Id, StringComparison.OrdinalIgnoreCase)) return;
            switch (state.Phase)
            {
                case GamePhase.Preparing:
                    ProgressCenter.Update(taskId, "准备启动", null, state.Message);
                    break;
                case GamePhase.Starting:
                    // 这里原来写死 76，而阶段表里「构建参数」是 80、「启动进程」是 92，
                    // 于是每次切到 Starting 都会把进度从 92 拉回 76——这就是进度条来回跳的来源之一。
                    lastPercent = Math.Max(lastPercent, 92);
                    ProgressCenter.Update(taskId, "启动进程", lastPercent, state.Message);
                    break;
                case GamePhase.Running:
                    // 进程起来不等于启动完成：先显示「等待游戏窗口」，窗口真的出现（MainWindowReady）
                    // 才算启动完毕，然后收起进度浮层。崩溃仍然由下面的 Crashed 分支弹原因。
                    lastPercent = Math.Max(lastPercent, 85);
                    ProgressCenter.Update(taskId, "等待游戏窗口", lastPercent,
                        "游戏进程已启动，等待游戏窗口出现…");
                    ProgressCenter.BindStop(taskId, LumenRuntime.Launch.Kill);
                    _ = WaitWindowThenFinishAsync(taskId, state.Pid);
                    break;
                case GamePhase.Exited:
                    // 实例关闭后不再把「运行中/已完成」留在进度列表里，日志先写进 logs/progress 历史。
                    ProgressCenter.Finish(taskId, "游戏进程已退出", remove: true);
                    exited.TrySetResult(true);
                    break;
                case GamePhase.Crashed:
                    ProgressCenter.Finish(taskId, state.Message, failed: true, remove: true);
                    exited.TrySetResult(true);
                    ShowCrashOnUi(state);
                    break;
            }
        }

        // 等「游戏窗口出现」再收尾：PCL 也是以窗口出现作为启动完毕，
        // 这样进度条不会在游戏还在加载模组时就显示 100%。
        async Task WaitWindowThenFinishAsync(string taskId, int pid)
        {
            try
            {
                for (var i = 0; i < 900; i++)
                {
                    if (LumenRuntime.Launch.MainWindowReady) break;
                    if (LumenRuntime.Launch.State.Phase is GamePhase.Exited or GamePhase.Crashed) return;
                    await Task.Delay(200);
                }
                ProgressCenter.Update(taskId, "启动完毕", 100,
                    "启动完毕 · PID " + pid + " · 游戏运行中，崩溃时会自动提示");
                ProgressCenter.Finish(taskId, "启动完毕", remove: false);
                CloseOverlaySoon();
            }
            catch (Exception ex)
            {
                AppLog.Warn("launch", "启动收尾失败：" + ex.Message);
            }
        }

        // 启动成功后再停留一小会儿让用户看到「启动完毕」，然后收起进度显示。
        // 进度弹窗是常驻浮层，若不收起会一直盖在游戏窗口上。
        async void CloseOverlaySoon()
        {
            try
            {
                await Task.Delay(900);
                ProgressCenter.CloseOverlay();
            }
            catch (Exception ex)
            {
                AppLog.Warn("launch", "收起进度显示失败：" + ex.Message);
            }
        }

        void ShowCrashOnUi(GameState state)        {
            if (uiQueue is null || uiQueue.HasThreadAccess)
            {
                _ = ShowCrashAsync(state);
                return;
            }
            uiQueue.TryEnqueue(() => _ = ShowCrashAsync(state));
        }

        async Task ShowCrashAsync(GameState state)
        {
            try
            {
                var logFile = LumenRuntime.Launch.LastLogFile;
                await CrashDialog.ShowAsync(root, instance.Name, state, logFile, async () =>
                {
                    // 修复和本次启动的取消令牌无关：cts 在启动流程结束时已经释放。
                    var result = await LaunchRepairService.TryRepairAsync(state, instance, logFile ?? "", CancellationToken.None);
                    return new RepairOutcome(result.Ok, result.Summary, result.Detail);
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("launch", "崩溃弹窗失败", ex);
            }
        }

        LumenRuntime.Launch.Stage += Stage;
        LumenRuntime.Launch.Output += Output;
        LumenRuntime.Launch.StateChanged += State;
        try
        {
            AppLog.Info("launch", "打开进度显示 " + taskId);
            ProgressCenter.OpenOverlay();
            AppLog.Info("launch", "进度显示已打开 " + taskId);
        }
        catch (Exception ex)
        {
            AppLog.Error("launch", "进度显示打开失败", ex);
        }
        try
        {
            await LumenRuntime.Launch.LaunchAsync(instance, account, cts.Token);
            // LaunchAsync returns as soon as the process is alive. Keep the activity task
            // alive until the game exits so "运行中" and 停止游戏 do not disappear.
            if (LumenRuntime.Launch.State.Phase == GamePhase.Running)
                await exited.Task;
        }
        catch (OperationCanceledException)
        {
            ProgressCenter.Finish(taskId, "已取消启动", failed: true, cancelled: true);
        }
        catch (Exception ex)
        {
            AppLog.Error("launch", "启动失败", ex);
            var message = ErrorTranslator.Describe(ex);
            ProgressCenter.Log(taskId, message);
            ProgressCenter.Finish(taskId, message, failed: true);
            // 进程还没起来就失败：同样给中文弹窗 + 一键修复，不再只留一条进度历史。
            try
            {
                var logFile = LumenRuntime.Launch.LastLogFile;
                await CrashDialog.ShowLaunchFailureAsync(root, instance.Name, ex, logFile, async () =>
                {
                    var result = await LaunchRepairService.TryRepairAsync(instance, logFile, null, CancellationToken.None);
                    return new RepairOutcome(result.Ok, result.Summary, result.Detail);
                });
            }
            catch (Exception dialogError)
            {
                AppLog.Error("launch", "启动失败弹窗失败", dialogError);
            }
        }
        finally
        {
            LumenRuntime.Launch.Stage -= Stage;
            LumenRuntime.Launch.Output -= Output;
            LumenRuntime.Launch.StateChanged -= State;
        }
    }
}
