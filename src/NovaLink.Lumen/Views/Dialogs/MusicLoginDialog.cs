using Microsoft.UI.Text;
using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NovaLink.Lumen.Services;
using NovaLink.Lumen.Services.Music;
using System;
using System.Text;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage.Streams;

namespace NovaLink.Lumen.Views.Dialogs;

/// <summary>
/// 第三方音乐平台的登录弹窗。
/// 网易云走自家扫码接口（明文接口，实测可用）；酷狗没有稳定的公开扫码接口，
/// 直接把它们的官方登录页装进弹窗里的 WebView2 —— 官方页面本身就有二维码，
/// 登录成功后从 Cookie 管理器把凭据抓回来。这样既不用逆向登录流程，也不会因为改了加密就失效。
/// </summary>
public static class MusicLoginDialog
{
    public static async Task<bool> ShowAsync(MusicService music, string provider)
    {
        var modal = GlassModal.Show(
            provider switch
            {
                "netease" => "扫码登录网易云音乐",
                "kugou" => "登录酷狗音乐",
                _ => "登录"
            },
            "登录态只保存在本机数据目录里，退出登录时删掉即可。",
            // 内嵌官网是给桌面宽度设计的，弹窗得开大一点，不然「登录」会被挤出可视区。
            width: provider == "netease" ? 640 : 940);

        var status = new TextBlock
        {
            Text = "正在准备…",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 10, 0, 0),
            Foreground = ThemeManager.BrushTextSecondary
        };
        var host = new Border
        {
            Height = provider == "netease" ? 320 : 430,
            CornerRadius = new CornerRadius(14),
            Background = ThemeManager.Brush("BrushGlassFaint", ThemeManager.ControlFill),
            BorderBrush = ThemeManager.Brush("BrushBorderSubtle", ThemeManager.ControlBorder),
            BorderThickness = new Thickness(1)
        };
        modal.Body.Children.Add(host);
        modal.Body.Children.Add(status);
        modal.PrimaryText = "刷新";
        modal.SecondaryText = "关闭";

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource? runCts = null;

        void Finish(bool ok)
        {
            if (done.Task.IsCompleted) return;
            done.TrySetResult(ok);
            modal.Close();
        }

        async Task StartRunAsync()
        {
            runCts?.Cancel();
            var cts = new CancellationTokenSource();
            runCts = cts;
            host.Child = null;
            status.Text = "正在准备…";
            try
            {
                if (provider == "netease") await RunNeteaseAsync(music, host, status, Finish, cts.Token);
            else if (provider == "qq") await RunQqAsync(host, status, Finish, cts.Token);
                else if (!await RunNativeQrAsync(music, provider, host, status, Finish, cts.Token))
                    await RunWebLoginAsync(music, provider, host, status, Finish, cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                status.Text = "登录失败：" + ex.Message;
            }
        }

        modal.PrimaryInvoked += () => StartRunAsync();
        modal.Closed += () =>
        {
            runCts?.Cancel();
            if (!done.Task.IsCompleted) done.TrySetResult(false);
        };

        await StartRunAsync();
        return await done.Task;
    }

    private static async Task RunNeteaseAsync(
        MusicService music, Border host, TextBlock status, Action<bool> finish, CancellationToken ct)
    {
        var provider = music.Netease;
        var image = new Image { Width = 248, Height = 248, Stretch = Stretch.Uniform };
        host.Child = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { image }
        };

        var login = await provider.CreateQrAsync(ct);
        if (login?.Image is { Length: > 0 })
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(login.Image.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            image.Source = bitmap;
        }
        if (login is null || string.IsNullOrEmpty(login.Key))
        {
            status.Text = "二维码获取失败，点上面的「刷新」重试。";
            return;
        }

        status.Text = "用网易云音乐 App 扫上面二维码，扫完在手机上点确认。";
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(2000, ct);
            var qr = await provider.PollQrAsync(login.Key, ct);
            if (qr is null) continue;
            status.Text = qr.Message;
            if (qr.LoggedIn)
            {
                music.SaveSessionQuietly();
                status.Text = "登录成功。";
                await Task.Delay(400, ct);
                finish(true);
                return;
            }
            if (qr.Code == 800)
            {
                status.Text = "二维码过期了，点上面的「刷新」重新生成。";
                return;
            }
        }
    }

    /// <summary>
    /// QQ 音乐：走常驻 sidecar（qimei 设备指纹 + MQTT 收码 + 文件级凭据），用 QQ 音乐 App 扫码（channel=qqmusic）。
    /// 三条渠道里权限最好的一条：手机 QQ 扫码拿到的是影子会话（没有 uin，直链永远 104003），
    /// QQ 音乐 App 扫码拿到的是真账号凭据（同批曲子连 FLAC 都能拿）。
    /// </summary>
    /// <summary>
    /// 包一层超时：sidecar 偶尔会「请求发出去了但一直不回」（QQ 侧排队 / MQTT 握手卡住），
    /// 没有超时的话弹窗会永远停在「正在向 QQ 音乐要二维码…」，用户只能关掉重开。
    private static async Task<T?> WithTimeoutAsync<T>(Func<CancellationToken, Task<T?>> factory, CancellationToken ct, TimeSpan timeout, string what)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await factory(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 超时必须把底层请求也掐掉，否则废弃的请求会一直占着连接，后面的全排队。
            throw new TimeoutException(what + "超过 " + (int)timeout.TotalSeconds + " 秒没有响应");
        }
    }

    /// </summary>

    /// <summary>要二维码：先按 12 秒超时试一次；超时就把 sidecar 收尸（线程池里做）再重试一次。</summary>
    private static async Task<MusicQrLogin?> CreateQrWithRecoveryAsync(
        QqMusicBridge bridge, TextBlock status, CancellationToken ct, int attempt = 0)
    {
        if (attempt == 0)
        {
            // 先花 1.5 秒探一下服务：预热好的 sidecar 会秒回 /login/channels。
            // 探不通就别让用户干等 4 秒要码，直接收尸重启（比等超时快一半）。
            try
            {
                var alive = await WithTimeoutAsync(t => bridge.GetJsonAsync("/login/channels", t), ct, TimeSpan.FromSeconds(1.5), "探测登录服务");
                if (alive is null) throw new TimeoutException("登录服务没有应答");
            }
            catch (TimeoutException)
            {
                AppLog.Warn("music", "QQ 扫码：sidecar 探测超时，先重启服务");
                status.Text = "QQ 音乐登录服务没响应，正在重启服务…";
                await Task.Run(() => NovaLink.Lumen.Services.NodeSidecar.ShutdownAll(), ct);
                await Task.Delay(500, ct);
            }
        }
        try
        {
            // 正常情况下 sidecar 是预热好的，要码 200~600 ms 就回来；超过 4 秒就是它卡了，早点重启比让用户干等强。
            var seconds = attempt == 0 ? 4 : 6;
            return await WithTimeoutAsync(t => bridge.CreateQrAsync("qqmusic", t), ct, TimeSpan.FromSeconds(seconds), "向 QQ 音乐要二维码");
        }
        catch (TimeoutException ex)
        {
            if (attempt >= 1) throw;
            AppLog.Warn("music", "QQ 扫码：" + ex.Message + "，重启 sidecar 后重试");
            status.Text = "QQ 音乐登录服务没响应，正在重启服务…";
            await Task.Run(() => NovaLink.Lumen.Services.NodeSidecar.ShutdownAll(), ct);
            await Task.Delay(800, ct);
            return await CreateQrWithRecoveryAsync(bridge, status, ct, attempt + 1);
        }
    }

    private static async Task RunQqAsync(Border host, TextBlock status, Action<bool> finish, CancellationToken ct)
    {
        var bridge = NovaLink.Lumen.LumenRuntime.MusicBridge;
        var image = new Image { Width = 240, Height = 240, Stretch = Stretch.Uniform };
        host.Child = new StackPanel
        {
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { image }
        };

        status.Text = "正在向 QQ 音乐要二维码…";
        var login = await CreateQrWithRecoveryAsync(bridge, status, ct);

        if (login is null || string.IsNullOrEmpty(login.Key))
        {
            var reason = bridge.LastQrError;
            if (!string.IsNullOrEmpty(reason))
            {
                // 服务端答了但拒绝给码（多半是 QR login is temporarily backed off）。
                // 这种时候千万别重启服务 —— 重启只会让限流重新计时，界面还会卡住。
                status.Text = "QQ 音乐暂时不给二维码：" + reason + "。等十几秒再点「刷新」。";
                return;
            }
            // 完全没连上服务：把可能残留的旧进程收掉再重试一次（收尸放到线程池，别卡 UI）。
            await Task.Run(() => NovaLink.Lumen.Services.NodeSidecar.ShutdownAll(), ct);
            await Task.Delay(600, ct);
            login = await CreateQrWithRecoveryAsync(bridge, status, ct);
        }
        if (login?.Image is { Length: > 0 })
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(login.Image.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            image.Source = bitmap;
        }
        if (login is null || string.IsNullOrEmpty(login.Key))
        {
            status.Text = "二维码获取失败（登录服务没起来），点上面的「刷新」重试。";
            return;
        }


        status.Text = "用手机 QQ 音乐扫上面的二维码，扫完在 App 里点确认。";
        var round = 0;
        var stuck = 0;

        while (!ct.IsCancellationRequested && round < 3)
        {
            await Task.Delay(1500, ct);
            MusicQrStatus qr;
            try
            {
                // 手机点了确认之后，服务端要做「换凭据」：这一步可能十几秒，所以扫码后再用长超时；
                // 之前统一 4 秒会把换凭据过程掐断，表现就是「扫码了没反应」。
                // /login/qr/check 是长轮询：它会一直挂着等你扫码，扫码后再等手机确认。
                // 之前用 20 秒超时把它反复取消，服务端就永远收不到「已扫码」，表现就是扫码没反应。
                var wait = TimeSpan.FromSeconds(120);
                qr = await WithTimeoutAsync(t => bridge.PollQrAsync(login.Key, t), ct, wait, "查询扫码结果")
                     ?? new MusicQrStatus(0, "timeout", false);
            }
            catch (TimeoutException ex)
            {
                stuck++;
                AppLog.Warn("music", "QQ 扫码：查询结果超时（" + stuck + "/2）：" + ex.Message);
                if (stuck < 2) continue;
                // 连着两次都挂住，说明这个 sidecar 已经卡死了（上次取消的请求把它拖住了）：
                // 直接收尸重启，并换一张新码，别让用户对着一个死连接等。
                stuck = 0;
                status.Text = "登录服务卡住了，正在重启并换新码…";
                await Task.Run(() => NovaLink.Lumen.Services.NodeSidecar.ShutdownAll(), ct);
                await Task.Delay(700, ct);
                login = await CreateQrWithRecoveryAsync(bridge, status, ct);
                if (login?.Image is { Length: > 0 })
                {
                    using var restartStream = new InMemoryRandomAccessStream();
                    await restartStream.WriteAsync(login.Image.AsBuffer());
                    restartStream.Seek(0);
                    var restartBitmap = new BitmapImage();
                    await restartBitmap.SetSourceAsync(restartStream);
                    image.Source = restartBitmap;
                }
                status.Text = "服务重启好了，扫这张新码（约 40 秒有效）。";
                continue;
            }
            if (qr.Code == 803)
            {
                // 登录已经成功（token 已落盘），刷新账号只是「锦上添花」：
                // 万一 /login/status 卡住，也不能把弹窗卡死在这儿 —— 给 8 秒、失败照样关窗。
                try
                {
                    using var accountCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    accountCts.CancelAfter(TimeSpan.FromSeconds(8));
                    await bridge.RefreshAccountAsync(accountCts.Token);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("music", "QQ 登录成功，但刷新账号信息失败：" + ex.Message);
                }
                status.Text = "登录成功。";
                await Task.Delay(300, ct);
                finish(true);
                return;
            }
            if (qr.Code == 800)
            {
                round++;
                if (round >= 3)
                {
                    status.Text = "二维码连续过期，点上面的「刷新」重新生成。";
                    return;
                }
                status.Text = "这个码过期了，正在换新码…";
                login = await CreateQrWithRecoveryAsync(bridge, status, ct);
                if (login?.Image is { Length: > 0 })
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(login.Image.AsBuffer());
                    stream.Seek(0);
                    var bitmap = new BitmapImage();
                    await bitmap.SetSourceAsync(stream);
                    image.Source = bitmap;
                }
                status.Text = "换好新码了，扫这张（约 40 秒有效）。";
                continue;
            }
            // 802 = 已扫码；803 才是成功。超时固定 20 秒，避免把「换凭据」过程掐断。
            status.Text = qr.Code switch
            {
                802 => "已扫码，请在手机上点「确认登录」…",
                801 => "等待扫码…",
                _ => string.IsNullOrWhiteSpace(qr.Message) ? "等待扫码…" : qr.Message,
            };
        }
    }

    /// <summary>
    /// 用随包分发的 Node sidecar 直接拿平台自己的二维码（和客户端里看到的那张一样）。
    /// 失败（没部署 sidecar / 进程起不来）返回 false，调用方退回内嵌官方网页。
    /// </summary>
    private static async Task<bool> RunNativeQrAsync(
        MusicService music, string provider, Border host, TextBlock status, Action<bool> finish, CancellationToken ct)
    {
        NovaLink.Lumen.Services.AppLog.Info("music", "原生码开始 provider=" + provider);
        NodeSidecar? sidecar = null;
        try
        {
            status.Text = "正在准备二维码…";
            sidecar = await NodeSidecar.AcquireAsync(provider, ct);
            NovaLink.Lumen.Services.AppLog.Info("music", "sidecar 就绪 port=" + sidecar.Port);

            var image = new Image { Width = 240, Height = 240, Stretch = Stretch.Uniform };
            host.Child = new StackPanel
            {
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { image }
            };

            // 平台自己的码过期很快（实测 40 秒上下就会 800），所以过期后自动换新码，
            // 而不是让用户自己点刷新；最多连换 3 次，仍然扫不上就把「刷新」留给用户。
            for (var round = 0; round < 3 && !ct.IsCancellationRequested; round++)
            {
                var keyJson = await sidecar.GetJsonAsync("qr/key", ct);
                var key = keyJson.TryGetProperty("key", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                var imageData = keyJson.TryGetProperty("qrimg", out var img) ? img.GetString() : null;
                if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(imageData))
                {
                    status.Text = "二维码没拿到，点「刷新」重试。";
                    return true;
                }

                await SetBase64ImageAsync(image, imageData);
                status.Text = "用酷狗音乐 App 扫上面的二维码，扫完在手机上确认。" + "（约 40 秒有效，过期自动换新码）";

                var expired = false;
                var startedAt = Environment.TickCount64;
                while (!ct.IsCancellationRequested && !expired)
                {
                    // 前 12 秒 1 秒问一次（手机刚扫完就能亮「已扫码」），之后放慢到 2 秒。
                    var fast = Environment.TickCount64 - startedAt < 12_000;
                    await Task.Delay(fast ? 1000 : 2000, ct);

                    var (code, message, cookie) = await CheckQrAsync(sidecar, provider, key, ct);
                    NovaLink.Lumen.Services.AppLog.Info("music",
                        "扫码轮询 " + provider + " code=" + code + " msg=" + (message ?? "") + " cookieLen=" + (cookie?.Length ?? 0));
                    if (cookie is { Length: > 0 })
                    {
                        music.Kugou.ImportCookie(cookie);
                        music.SaveSessionQuietly();
                        status.Text = "登录成功，凭据已保存。";
                        await Task.Delay(400, ct);
                        finish(true);
                        return true;
                    }
                    if (code == 802)
                    {
                        status.Text = "已扫码，等你在手机上点确认…";
                        startedAt = Environment.TickCount64; // 已经扫上了，给足确认时间
                    }
                    else if (code is 800 or 0 or 65 or 67)
                    {
                        expired = true;
                    }
                }

                if (expired)
                {
                    status.Text = "这个码过期了，正在换新码…（换好后马上扫，约 40 秒有效）";
                    NovaLink.Lumen.Services.AppLog.Info("music", "扫码过期，自动换新码 provider=" + provider + " round=" + round);
                }
            }

            status.Text = "换了 3 次码都没扫上，点「刷新」再试一次。";
            return true;            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("music", "sidecar 登录失败，回退内嵌网页：" + ex.Message);
            return false; // 交给内嵌网页兜底
        }
        finally
        {
            // 注意：这里**不**Dispose —— sidecar 是常驻的，QQ 的 MQTT 通道要一直活着等扫码结果。
        }
    }

    private static async Task<(int Code, string? Message, string? Cookie)> CheckQrAsync(
        NodeSidecar sidecar, string provider, string key, CancellationToken ct)
    {
        // 两家 sidecar 的 check 路由已经统一成 /qr/check；成功码在 QQ 是 803、酷狗是 4，这里归一到 803。
        var json = await sidecar.GetJsonAsync("qr/check?key=" + Uri.EscapeDataString(key), ct);
        var code = json.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
        var cookie = json.TryGetProperty("cookie", out var ck) ? ck.GetString() : null;
        var message = json.TryGetProperty("message", out var ms) ? ms.GetString() : null;
        if (code == 4) code = 803;
        if (code == 2) code = 802;
        return (code, message, string.IsNullOrEmpty(cookie) ? null : cookie);
    }

    private static async Task SetBase64ImageAsync(Image target, string data)
    {
        var comma = data.IndexOf(',');
        var base64 = data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0 ? data[(comma + 1)..] : data;
        var bytes = Convert.FromBase64String(base64);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        target.Source = bitmap;
    }

    /// <summary>
    /// 酷狗：在弹窗里内嵌官方登录页，用页面自己的二维码；登录成功后自动抓 Cookie 并关窗。
    /// </summary>
    private static async Task<bool> RunWebLoginAsync(
        MusicService music, string provider, Border host, TextBlock status, Action<bool> finish, CancellationToken ct)
    {
        try
        {
            var folder = WebViewFolder();
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", folder);

            var web = new WebView2 { DefaultBackgroundColor = Microsoft.UI.Colors.Transparent };
            host.Child = web;
            await web.EnsureCoreWebView2Async();
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += async (_, _) =>
            {
                try { await core.ExecuteScriptAsync("document.documentElement.style.zoom='0.72';"); } catch { }
            };

            core.Navigate("https://www.kugou.com/login/");
            status.Text = "用手机扫弹窗里的酷狗二维码，扫完在网页里完成登录。";

            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1200, ct);
                var cookies = await core.CookieManager.GetCookiesAsync("https://www.kugou.com");
                if (!HasAny(cookies, "KuGoo", "token")) continue;
                music.Kugou.ImportCookie(BuildCookieHeader(cookies));
                music.SaveSessionQuietly();
                status.Text = "登录成功，凭据已保存。";
                await Task.Delay(400, ct);
                finish(true);
                return true;
            }
            return true;
        }
        catch (OperationCanceledException) { return true; }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Warn("music", "内嵌登录页失败：" + ex.Message);
            status.Text = "登录页加载失败：" + ex.Message;
            return true;
        }
    }

    /// <summary>
    /// 登录成功后顺着页面顶部那块用户区把昵称和头像读出来（QQ 音乐没有公开的用户信息接口，
    /// 页面自己渲染的东西就是最省事、最不容易失效的来源）。读不到就保持 null，界面退化成「已登录」。
    /// </summary>
    private static async Task ReadAccountFromPageAsync(
        Microsoft.Web.WebView2.Core.CoreWebView2 core, IMusicProvider provider, CancellationToken ct)
    {
        try
        {
            await Task.Delay(1800, ct);
            var script =
                "(()=>{const q=s=>document.querySelector(s);" +
                "const a=q('.mod_top_login img,.js_user_avatar img,.top_login__avatar img,.mod_header_avatar img');" +
                "const n=q('.mod_top_login .name,.js_user_name,.top_login__name,.mod_header_name');" +
                "return JSON.stringify({avatar:a?a.src:'',name:n?n.textContent.trim():''});})()";
            var raw = await core.ExecuteScriptAsync(script);
            var json = System.Text.Json.JsonDocument.Parse(raw.Trim('"').Replace("\\\"", "\""));
            var name = json.RootElement.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
            var avatar = json.RootElement.TryGetProperty("avatar", out var aEl) ? aEl.GetString() : null;
            provider.SetAccount(name, string.IsNullOrWhiteSpace(avatar) ? null : avatar);
            NovaLink.Lumen.Services.AppLog.Info("music", "登录页账号信息 name=" + (name ?? "") + " avatar=" + (avatar ?? ""));
        }
        catch (Exception ex)
        {
            NovaLink.Lumen.Services.AppLog.Info("music", "登录页账号信息读取失败：" + ex.Message);
        }
    }

    private static string BuildCookieHeader(IReadOnlyList<Microsoft.Web.WebView2.Core.CoreWebView2Cookie> cookies)
    {
        var parts = new List<string>();
        foreach (var cookie in cookies) parts.Add(cookie.Name + "=" + cookie.Value);
        return string.Join("; ", parts);
    }

    private static string WebViewFolder()
    {
        // 音乐登录用独立的 WebView2 profile，退出登录时整目录删掉就能彻底断掉「自动登录」。
        return Path.Combine(LumenRuntime.Paths.Root, "WebView2-music");
    }
    private static bool HasAny(IReadOnlyList<CoreWebView2Cookie> cookies, params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var cookie in cookies)
            {
                if (string.Equals(cookie.Name, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

}
