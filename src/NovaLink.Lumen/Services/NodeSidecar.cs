using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Services;

/// <summary>
/// 按需启动的 Node 小服务（只在登录扫码那一小会儿活着）。
///
/// 为什么要有它：QQ 音乐 / 酷狗的扫码要设备指纹、签名和长连接，纯 C# 复刻既脆又长；
/// 社区成熟实现（qq-music-api / kugoumusicapi，均为 MIT）能用，但没必要让一个启动器常驻三个 Node 进程。
/// 所以：点「扫码登录」→ 拉起一个进程 → 拿到二维码 → 登录成功把 Cookie 交给 C# → 立刻卸掉。
/// 之后搜索、播放、歌词仍然走 C# 自己的 provider，不再需要 Node。
/// </summary>
internal sealed class NodeSidecar : IAsyncDisposable
{
    private readonly Process _process;
    private readonly IntPtr _job;
    private readonly HttpClient _client;
    private bool _disposed;

    public int Port { get; }

    public HttpClient Client => _client;

    private NodeSidecar(Process process, IntPtr job, int port)
    {
        _process = process;
        _job = job;
        Port = port;
        // 一个被放弃的请求如果还挂在连接上，后面的请求会一直排队 —— 表现就是「点登录一直没反应」。
        // 多给几条连接 + 让调用方能用取消把废弃请求真的掐断。
        var handler = new SocketsHttpHandler
        {
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        _client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:" + port + "/"),
            // 不能用默认超时：/login/qr/check 是长轮询，会一直挂着等你扫码+手机确认，
            // 这里设 20 秒会把它掐断，表现就是「扫码了没反应」。超时交给每个调用点的 CTS 控制。
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>sidecar 目录：优先随应用发布的那份，开发环境可退回工作区里的调试副本。</summary>
    public static string? RuntimeDirectory()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "sidecar");
        if (File.Exists(Path.Combine(bundled, "serve.js"))) return bundled;

        var fromEnv = Environment.GetEnvironmentVariable("NOVALINK_MUSIC_SIDECAR");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(Path.Combine(fromEnv, "serve.js"))) return fromEnv;

        var dev = @"D:\AI service\_tmp_perf\sidecar";
        return File.Exists(Path.Combine(dev, "serve.js")) ? dev : null;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, NodeSidecar> Shared = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 取一个**常驻**的 sidecar。QQ 的扫码登录靠一条 MQTT 通道收「已扫码」事件并换凭据，
    /// 通道随进程生死，所以不能每次弹窗都起一个新进程 —— 那样扫完必然换凭据失败（实测 `800 QR login failed`）。
    /// 这里按平台复用同一个进程，直到应用退出（Job 对象保证不残留）。
    /// </summary>
    public static async Task<NodeSidecar> AcquireAsync(string provider, CancellationToken ct)
    {
        lock (Gate)
        {
            if (Shared.TryGetValue(provider, out var existing) && existing.IsAlive) return existing;
        }

        var created = await StartAsync(provider, ct);
        lock (Gate)
        {
            if (Shared.TryGetValue(provider, out var raced) && raced.IsAlive)
            {
                _ = created.DisposeAsync();
                return raced;
            }
            Shared[provider] = created;
        }
        return created;
    }

    public bool IsAlive
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch { return false; }
        }
    }

    public static void ShutdownAll()
    {
        List<NodeSidecar> all;
        lock (Gate)
        {
            all = new List<NodeSidecar>(Shared.Values);
            Shared.Clear();
        }
        foreach (var item in all) item.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
    public static async Task<NodeSidecar> StartAsync(string provider, CancellationToken ct)
    {
        var dir = RuntimeDirectory() ?? throw new InvalidOperationException("没有找到 sidecar 目录（sidecar/serve.js）");

        var nodePath = Path.Combine(dir, "node.exe");
        if (!File.Exists(nodePath)) nodePath = "node.exe";

        var port = FreePort();

        var info = new ProcessStartInfo
        {
            FileName = nodePath,
            Arguments = "serve.js " + provider + " " + port,
            WorkingDirectory = dir,
            UseShellExecute = false,
            // 不设这两项的话，node.exe 会弹出自己的黑色控制台窗口（扫码时最明显）。
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };

        var process = Process.Start(info) ?? throw new InvalidOperationException("node 进程启动失败");
        // 失败即一起收尸：主程序退出时把 sidecar 一并带走，避免留下孤儿进程。
        var job = CreateKillOnCloseJob(process);

        try
        {
            var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!process.StandardOutput.EndOfStream)
                    {
                        var line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                        if (line is null) break;
                        if (line.StartsWith("READY ", StringComparison.Ordinal) &&
                            int.TryParse(line.AsSpan(6), out var actual))
                        {
                            ready.TrySetResult(actual);
                            break;
                        }
                    }
                }
                catch { }
            });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            var listeningPort = await ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false);

            var stderr = string.Empty;
            try { stderr = process.StandardError.ReadToEndAsync().Wait(50) ? "" : ""; } catch { }
            _ = stderr;

            return new NodeSidecar(process, job, listeningPort);
        }
        catch (Exception ex)
        {
            var detail = string.Empty;
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                var read = process.StandardError.ReadToEndAsync();
                if (read.Wait(400)) detail = read.Result;
            }
            catch { }
            if (job != IntPtr.Zero) CloseHandle(job);
            var message = "sidecar (" + provider + ") failed to start: " + ex.Message;
            if (detail.Length > 0) message += " | stderr: " + Trim(detail);
            AppLog.Warn("sidecar", message);
            throw new InvalidOperationException(message, ex);
        }
    }

    public async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        using var response = await _client.GetAsync(path, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException("sidecar 返回 " + (int)response.StatusCode + "：" + Trim(text));
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string Trim(string text) => text.Length <= 200 ? text : text[..200] + "…";

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static IntPtr CreateKillOnCloseJob(Process process)
    {
        try
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) return IntPtr.Zero;

            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = 0x2000 // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var pointer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                SetInformationJobObject(job, 9 /* ExtendedLimitInformation */, pointer, (uint)length);
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                // 常见原因：宿主进程本身已在别的 Job 里（沙箱/NSIS 启动器），子进程不允许再被接管。
                // 这种情况下 Job 兜不住，靠 App 退出时的 ShutdownAll + 进程树 Kill 收尸。
                var err = Marshal.GetLastWin32Error();
                AppLog.Warn("sidecar", "AssignProcessToJobObject 失败（err=" + err + "），改用退出时 Kill 兜底");
                return IntPtr.Zero;
            }
            return job;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var response = await _client.PostAsync("shutdown", null, cts.Token).ConfigureAwait(false);
        }
        catch { }

        try
        {
            if (!_process.WaitForExit(2000)) _process.Kill(entireProcessTree: true);
        }
        catch { }

        _client.Dispose();
        if (_job != IntPtr.Zero) CloseHandle(_job); // 句柄一关，Job 里的进程全灭
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
