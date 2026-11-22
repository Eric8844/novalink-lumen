using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovaLink.Lumen.Core;
using NovaLink.Lumen.Services.Music;

namespace NovaLink.Lumen.Services;

/// <summary>
/// QQ 音乐的数据面桥：所有请求都打到常驻的 Node sidecar（<c>@yakult-green-tea/qq-music-api</c>）上。
///
/// 为什么不自己拼 musicu 请求：那套 vkey 需要 QQ 号 <c>uin</c>，微信/QQ音乐 App 扫码拿到的是
/// 影子会话（只有 <c>qm_keyst</c>、没有 <c>uin</c>），实测永远 <c>104009 invalidq</c>。
/// sidecar 里那套（qimei 设备指纹 + MQTT 收码 + 文件级凭据）才是能持续换新的实现，
/// 登录后它给一个不透明 token，之后所有业务接口把它放在 <c>x-qq-session</c> 头里即可。
/// </summary>
public sealed class QqMusicBridge
{
    private readonly AppPaths _paths;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private NodeSidecar? _sidecar;
    private string? _token;
    private string? _nick;
    private string? _avatar;

    public QqMusicBridge(AppPaths paths)
    {
        _paths = paths;
        PrepareSidecarEnvironment();
        LoadToken();
    }

    /// <summary>
    /// 给 sidecar 准备「设备态 + 加密凭据」两个落盘位置。
    /// 不设的话包会退回内存仓库，扫完必然 `800 QR login failed`（实测）；密钥只生成一次。
    /// </summary>
    private void PrepareSidecarEnvironment()
    {
        try
        {
            var dir = Path.Combine(_paths.Root, "music", "qq");
            Directory.CreateDirectory(dir);
            var secretFile = Path.Combine(dir, "session-secret.txt");
            var secret = File.Exists(secretFile) ? File.ReadAllText(secretFile).Trim() : "";
            if (secret.Length < 32)
            {
                secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                File.WriteAllText(secretFile, secret);
            }
            Environment.SetEnvironmentVariable("QQ_AUTH_STATE_PATH", Path.Combine(dir, "qq-device.json"));
            Environment.SetEnvironmentVariable("QQ_AUTH_SESSION_PATH", Path.Combine(dir, "qq-sessions.bin"));
            Environment.SetEnvironmentVariable("QQ_SESSION_SECRET", secret);
            Environment.SetEnvironmentVariable("AUTO_OPEN_EXPLORER", "false");
            Environment.SetEnvironmentVariable("QQ_DISABLE_UPDATE_CHECK", "true");
        }
        catch { }
    }

    private string StateDir
    {
        get
        {
            var dir = Path.Combine(_paths.Root, "music", "qq");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private string TokenFile => Path.Combine(_paths.Root, "music", "qq-session.txt");

    public string? Token => _token;

    public string? Nick => _nick;

    public string? Avatar => _avatar;

    public bool HasToken => !string.IsNullOrWhiteSpace(_token);

    private void LoadToken()
    {
        try
        {
            if (!File.Exists(TokenFile)) return;
            var text = File.ReadAllText(TokenFile).Trim();
            if (text.Length > 0) _token = text;
        }
        catch { }
    }

    private void SaveToken()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_token)) return;
            File.WriteAllText(TokenFile, _token);
        }
        catch { }
    }

    public void ClearToken()
    {
        _token = null;
        _nick = null;
        _avatar = null;
        try { if (File.Exists(TokenFile)) File.Delete(TokenFile); } catch { }
    }

    /// <summary>拿到常驻 sidecar（首次会拉起 node，之后复用）。卡死时自动重启。</summary>
    internal async Task<NodeSidecar> EnsureAsync(CancellationToken ct = default)
    {
        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_sidecar is { IsAlive: true })
            {
                if (await IsResponsiveAsync(_sidecar, ct).ConfigureAwait(false)) return _sidecar;
                // 进程还活着但已经不理人（事件循环卡住 / 长轮询把会话锁死）：整块重启。
                AppLog.Warn("music", "QQ 登录服务没有响应，自动重启 sidecar");
                _sidecar = null;
            }
            await Task.Run(() => NodeSidecar.ShutdownAll(), CancellationToken.None).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
            var sidecar = await NodeSidecar.AcquireAsync("qq", ct).ConfigureAwait(false);
            _sidecar = sidecar;
            return sidecar;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>轻量探活：2 秒内没答复就算卡住。</summary>
    private static async Task<bool> IsResponsiveAsync(NodeSidecar sidecar, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var request = new HttpRequestMessage(HttpMethod.Get, "/login/channels");
            using var response = await sidecar.Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
    /// <summary>带会话头的 GET；未登录也能调（搜索/榜单这类接口匿名可用）。</summary>
    /// <summary>启动器启动时就把 sidecar 拉起来（后台预热），点「登录」时不用再等它启动。</summary>
    public async Task WarmupAsync()
    {
        try
        {
            await EnsureAsync(CancellationToken.None).ConfigureAwait(false);
            AppLog.Info("music", "QQ sidecar 预热完成（常驻后台）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "QQ sidecar 预热失败：" + ex.Message);
        }
    }


    public async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var sidecar = await EnsureAsync(ct).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (!string.IsNullOrWhiteSpace(_token))
            {
                // 服务端只认裸 token；扫码拿到的是「qqmusic_session=<token>」这种 Cookie 形式，必须剥掉前缀。
                var token = _token!;
                var eq = token.IndexOf('=');
                if (token.StartsWith("qqmusic_session=", StringComparison.Ordinal) && eq > 0) token = token.Substring(eq + 1);
                request.Headers.TryAddWithoutValidation("x-qq-session", token);
            }
            using var response = await sidecar.Client.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>上一次取二维码失败时服务端给的说明（空表示是连不上服务，而不是服务拒绝）。</summary>
    public string? LastQrError { get; private set; }

    /// <summary>扫码登录第一步：取 key 与二维码图。</summary>
    public async Task<MusicQrLogin?> CreateQrAsync(string channel, CancellationToken ct = default)
    {
        LastQrError = null;
        var keyJson = await GetJsonAsync("/login/qr/key?channel=" + Uri.EscapeDataString(channel), ct).ConfigureAwait(false);
        var key = ReadString(keyJson, "data", "unikey");
        if (string.IsNullOrEmpty(key))
        {
            // 服务端答了但没给 key（常见：QR login is temporarily backed off / 429 限流）。
            LastQrError = ReadString(keyJson, "message") ?? ReadString(keyJson, "error") ?? ReadString(keyJson, "errorKey");
            if (keyJson is null) LastQrError = null;   // 压根没连上：让调用方去重启服务
            return null;
        }

        var qrJson = await GetJsonAsync("/login/qr/create?key=" + Uri.EscapeDataString(key), ct).ConfigureAwait(false);
        var img = ReadString(qrJson, "data", "qrimg");
        if (string.IsNullOrEmpty(img))
        {
            LastQrError = ReadString(qrJson, "message") ?? "服务没有返回二维码图";
            return null;
        }
        var comma = img.IndexOf("base64,", StringComparison.Ordinal);
        if (comma >= 0) img = img[(comma + 7)..];
        byte[]? bytes = null;
        try { bytes = Convert.FromBase64String(img); } catch { }
        return new MusicQrLogin(key, "https://y.qq.com/", bytes);
    }


    /// <summary>扫码登录第二步：轮询结果。803 时把 token 记下来。</summary>
    public async Task<MusicQrStatus> PollQrAsync(string key, CancellationToken ct = default)
    {
        var sidecar = await EnsureAsync(ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/login/qr/check?key=" + Uri.EscapeDataString(key));
        if (!string.IsNullOrWhiteSpace(_token))
        {
            var token = _token!;
            var eq = token.IndexOf('=');
            if (token.StartsWith("qqmusic_session=", StringComparison.Ordinal) && eq > 0) token = token.Substring(eq + 1);
            request.Headers.TryAddWithoutValidation("x-qq-session", token);
        }
        using var response = await sidecar.Client.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var code = 0;
        var message = string.Empty;
        string? cookie = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text);
            var root = doc.RootElement;
            if (root.TryGetProperty("code", out var codeEl) && codeEl.TryGetInt32(out var value)) code = value;
            if (root.TryGetProperty("message", out var msgEl)) message = msgEl.GetString() ?? "";
            if (root.TryGetProperty("cookie", out var cookieEl)) cookie = cookieEl.GetString();
        }
        catch { }
        // 有的版本只在 Set-Cookie 里给会话，body 里没有，这里补一手。
        if (string.IsNullOrWhiteSpace(cookie) &&
            response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            foreach (var item in setCookies)
            {
                var at = item.IndexOf("qqmusic_session=", StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                var part = item[at..];
                var semi = part.IndexOf(';');
                cookie = semi > 0 ? part[..semi] : part;
                break;
            }
        }
        AppLog.Info("music", "扫码轮询 qq code=" + code + " msg=" + message + " cookieLen=" + (cookie?.Length ?? 0));
        if (code == 803 && !string.IsNullOrWhiteSpace(cookie))
        {
            _token = cookie;
            SaveToken();
        }
        return new MusicQrStatus(code, message, code == 803);
    }

    /// <summary>拉一次账号信息（昵称/头像）。</summary>
    public async Task<bool> RefreshAccountAsync(CancellationToken ct = default)
    {
        if (!HasToken) return false;
        var json = await GetJsonAsync("/login/status", ct).ConfigureAwait(false);
        if (json is null) return false;
        _nick = ReadString(json, "data", "profile", "info", "nick");
        _avatar = ReadString(json, "data", "profile", "info", "logo");
        return !string.IsNullOrWhiteSpace(_nick);
    }

    public async Task LogoutAsync()
    {
        try { await GetJsonAsync("/logout", CancellationToken.None).ConfigureAwait(false); } catch { }
        ClearToken();
    }

    internal static string? ReadString(JsonDocument? doc, params string[] path)
    {
        var el = Navigate(doc, path);
        if (el is null) return null;
        var value = el.Value;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            _ => null,
        };
    }

    internal static int? ReadInt(JsonDocument? doc, params string[] path)
    {
        var el = Navigate(doc, path);
        if (el is null) return null;
        var value = el.Value;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt32(out var n) ? n : null,
            JsonValueKind.String => int.TryParse(value.GetString(), out var m) ? m : null,
            _ => null,
        };
    }

    internal static JsonElement? Navigate(JsonDocument? doc, params string[] path)
    {
        if (doc is null) return null;
        var current = doc.RootElement;
        foreach (var name in path)
        {
            if (current.ValueKind != JsonValueKind.Object) return null;
            if (!current.TryGetProperty(name, out var next)) return null;
            current = next;
        }
        return current;
    }
}
