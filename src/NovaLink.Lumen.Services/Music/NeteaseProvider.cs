using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Services.Music;

/// <summary>
/// 网易云音乐。走它自己网页端的 <c>/weapi</c>（AES-128-CBC 两层 + RSA 加密密钥），
/// 搜索与歌词用仍然可用的 <c>/api</c> 明文接口，扫码登录用 <c>/weapi/login/qrcode</c>。
/// </summary>
public sealed partial class NeteaseProvider : IMusicProvider
{
    private const string Base = "https://music.163.com";
    private const string Referer = "https://music.163.com/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();
    private readonly Action _saveSession;

    public NeteaseProvider(Action saveSession, string? cookie)
    {
        _saveSession = saveSession;
        var handler = new HttpClientHandler
        {
            CookieContainer = _cookies,
            UseCookies = true,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", Referer);
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            foreach (var piece in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var idx = piece.IndexOf('=');
                if (idx <= 0) continue;
                try { _cookies.Add(new Uri(Base), new Cookie(piece[..idx], piece[(idx + 1)..])); }
                catch { }
            }
        }
    }

    public string Key => "netease";

    public string DisplayName => "网易云音乐";

    public bool IsLoggedIn => _cookies.GetCookies(new Uri(Base))["MUSIC_U"] is not null;

    public string? LoginHint => null;

    public string? LastPlayError => null;

    /// <summary>把当前 Cookie 拼成可持久化的字符串。</summary>
    private string? _accountName;
    private string? _avatarUrl;

    public string? AccountName => _accountName;

    public string? AvatarUrl => _avatarUrl;

    public void SetAccount(string? name, string? avatarUrl)
    {
        if (!string.IsNullOrWhiteSpace(name)) _accountName = name;
        if (!string.IsNullOrWhiteSpace(avatarUrl)) _avatarUrl = avatarUrl;
    }
    public void Logout()
    {
        _accountName = null;
        _avatarUrl = null;
        foreach (Cookie c in _cookies.GetCookies(new Uri(Base))) c.Expired = true;
        try { _saveSession(); } catch { }
    }

    public async Task RefreshAccountAsync(CancellationToken ct = default)
    {
        if (!IsLoggedIn || _accountName is not null) return;
        try
        {
            using var doc = await GetJsonAsync("https://music.163.com/api/nuser/account/get", ct);
            if (doc.RootElement.TryGetProperty("profile", out var profile))
            {
                if (profile.TryGetProperty("nickname", out var nick)) _accountName = nick.GetString();
                if (profile.TryGetProperty("avatarUrl", out var avatar)) _avatarUrl = avatar.GetString();
            }
        }
        catch { }
    }
    public string SessionCookie()
    {
        var sb = new StringBuilder();
        foreach (Cookie c in _cookies.GetCookies(new Uri(Base)))
        {
            if (sb.Length > 0) sb.Append("; ");
            sb.Append(c.Name).Append('=').Append(c.Value);
        }
        return sb.ToString();
    }

    public async Task<IReadOnlyList<MusicTrack>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        var url = Base + "/api/search/get?s=" + Uri.EscapeDataString(query) +
                  "&type=1&limit=" + Math.Clamp(limit, 1, 50) + "&offset=0";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        var list = new List<MusicTrack>();
        if (doc is null) return list;
        if (!doc.RootElement.TryGetProperty("result", out var result)) return list;
        if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return list;
        foreach (var song in songs.EnumerateArray())
        {
            var id = song.TryGetProperty("id", out var idEl) ? idEl.ToString() : null;
            if (string.IsNullOrEmpty(id)) continue;
            var title = Str(song, "name");
            var artist = "";
            if (song.TryGetProperty("artists", out var artists) && artists.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in artists.EnumerateArray())
                {
                    var n = Str(a, "name");
                    if (n.Length > 0) names.Add(n);
                }
                artist = string.Join(" / ", names);
            }
            var album = "";
            string? cover = null;
            if (song.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
            {
                album = Str(albumEl, "name");
                var pic = albumEl.TryGetProperty("picId", out var picEl) ? picEl.ToString() : "";
                if (!string.IsNullOrEmpty(pic) && pic != "0")
                {
                    cover = "https://p3.music.126.net/" + PicIdToPath(pic) + "/" + pic + ".jpg?param=96y96";
                }
            }
            list.Add(new MusicTrack(Key, id, title, artist, album, cover));
        }
        return list;
    }

    public IReadOnlyList<MusicQualityOption> QualityOptions { get; } = new[]
    {
        new MusicQualityOption("standard", "标准 128k"),
        new MusicQualityOption("higher", "较高 192k"),
        new MusicQualityOption("exhigh", "极高 320k"),
        new MusicQualityOption("lossless", "无损"),
        new MusicQualityOption("hires", "Hi-Res")
    };

    public string DefaultQuality { get; } = "exhigh";

    public string Quality { get => "exhigh"; set { } } // 固定 320k（界面不再提供音质选项）

    public async Task<string?> ResolveStreamUrlAsync(MusicTrack track, CancellationToken ct = default)
    {
        // 1) 带登录态时走 weapi 的播放地址接口，能拿到标准/较高音质。
        if (IsLoggedIn)
        {
            var payload = JsonSerializer.Serialize(new
            {
                ids = "[" + track.Id + "]",
                level = Quality,
                encodeType = "aac",
                csrf_token = "",
            });
            using var doc = await PostWeapiAsync("/weapi/song/enhance/player/url/v1", payload, ct).ConfigureAwait(false);
            var url = ReadFirstUrl(doc);
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }

        // 2) 未登录或没拿到时，试外链重定向；跳 404 说明这首歌要会员/版权受限。
        var outer = await ResolveOuterAsync(track.Id, ct).ConfigureAwait(false);
        return outer;
    }

    public async Task<string?> FetchLyricsAsync(MusicTrack track, CancellationToken ct = default)
    {
        var url = Base + "/api/song/lyric?id=" + Uri.EscapeDataString(track.Id) + "&lv=1&kv=1&tv=-1";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("lrc", out var lrc)) return null;
        var text = Str(lrc, "lyric");
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // ---- 扫码登录 ----

    public async Task<MusicQrLogin?> CreateQrAsync(CancellationToken ct = default)
    {
        // 扫码这套用明文 /api 就够了（实测 200 直接给 unikey），不必绕 weapi 的加密；
        // 加密那条路一旦密钥或公钥变了会静默失败，排查起来很费劲。
        using var doc = await GetJsonAsync("https://music.163.com/api/login/qrcode/unikey?type=1", ct)
            .ConfigureAwait(false);
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("unikey", out var keyEl)) return null;
        var key = keyEl.ToString();
        if (string.IsNullOrEmpty(key)) return null;

        var loginUrl = "https://music.163.com/login?codekey=" + Uri.EscapeDataString(key);
        var png = await TryDownloadQrAsync(loginUrl, ct).ConfigureAwait(false);
        return new MusicQrLogin(key, loginUrl, png);
    }

    public async Task<MusicQrStatus> PollQrAsync(string key, CancellationToken ct = default)
    {
        using var doc = await GetJsonAsync(
                "https://music.163.com/api/login/qrcode/client/login?key=" + Uri.EscapeDataString(key) + "&type=1", ct)
            .ConfigureAwait(false);
        var code = 800;
        if (doc is not null && doc.RootElement.TryGetProperty("code", out var codeEl) &&
            codeEl.TryGetInt32(out var parsed))
        {
            code = parsed;
        }
        // 实测码值：800 已过期、801 等待扫码、802 已扫码待确认、803 登录成功。
        var message = code switch
        {
            800 => "二维码已过期，点「重新获取二维码」",
            801 => "等待扫码",
            802 => "已扫码，请在手机上确认",
            803 => "登录成功",
            _ => "登录状态未知（" + code + "）"
        };
        if (code == 803) _saveSession();
        return new MusicQrStatus(code, message, code == 803);
    }

    /// <summary>搜索、榜单、免费曲目都能匿名用，登录只是为了会员曲与更高音质。</summary>
    public bool RequiresLogin => false;

    public IReadOnlyList<MusicShortcut> Shortcuts { get; } = new[]
    {
        new MusicShortcut("3778678", "热歌榜", "全站播放最多"),
        new MusicShortcut("3779629", "新歌榜", "刚发布的新歌"),
        new MusicShortcut("19723756", "飙升榜", "这两天涨得最猛"),
    };

    /// <summary>「推荐」用网易云热歌榜（榜单 id 3778678），公开接口即可读。</summary>
    public Task<IReadOnlyList<MusicTrack>> RecommendAsync(int limit, CancellationToken ct = default)
        => LoadPlaylistAsync("3778678", limit, ct);

    public Task<IReadOnlyList<MusicTrack>> LoadShortcutAsync(string shortcutId, int limit, CancellationToken ct = default)
        => LoadPlaylistAsync(shortcutId, limit, ct);

    private async Task<IReadOnlyList<MusicTrack>> LoadPlaylistAsync(string playlistId, int limit, CancellationToken ct)
    {
        var list = new List<MusicTrack>();
        using var doc = await GetJsonAsync("https://music.163.com/api/playlist/detail?id=" + playlistId, ct)
            .ConfigureAwait(false);
        if (doc is null) return list;
        if (!doc.RootElement.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("tracks", out var tracks) ||
            tracks.ValueKind != JsonValueKind.Array) return list;

        foreach (var song in tracks.EnumerateArray())
        {
            if (list.Count >= limit) break;
            var id = song.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
            if (string.IsNullOrEmpty(id)) continue;
            var title = Str(song, "name");
            var artist = "";
            if (song.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>();
                foreach (var a in artistsEl.EnumerateArray())
                {
                    var n = Str(a, "name");
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
                artist = string.Join(" / ", names);
            }
            var album = "";
            string? cover = null;
            if (song.TryGetProperty("album", out var albumEl) && albumEl.ValueKind == JsonValueKind.Object)
            {
                album = Str(albumEl, "name");
                var pic = albumEl.TryGetProperty("picId", out var picEl) ? picEl.ToString() : "";
                if (!string.IsNullOrEmpty(pic) && pic != "0")
                {
                    cover = "https://p3.music.126.net/" + PicIdToPath(pic) + "/" + pic + ".jpg?param=96y96";
                }
            }
            list.Add(new MusicTrack(Key, id, title, artist, album, cover));
        }
        return list;
    }
    // ---- 底层 ----

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    private async Task<JsonDocument?> PostWeapiAsync(string path, string jsonParams, CancellationToken ct)
    {
        try
        {
            var (p, k) = WeapiCrypto.Encrypt(jsonParams);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["params"] = p,
                ["encSecKey"] = k,
            });
            using var resp = await _http.PostAsync(Base + path + "?csrf_token=", form, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(text) ? null : JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> ResolveOuterAsync(string id, CancellationToken ct)
    {
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            using var resp = await client
                .GetAsync(Base + "/song/media/outer/url?id=" + Uri.EscapeDataString(id) + ".mp3", ct)
                .ConfigureAwait(false);
            var location = resp.Headers.Location?.ToString();
            if (location is null) return null;
            if (location.Contains("404", StringComparison.Ordinal)) return null;
            if (location.StartsWith("//", StringComparison.Ordinal)) location = "https:" + location;
            return location.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? location : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<byte[]?> TryDownloadQrAsync(string loginUrl, CancellationToken ct)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            var qr = "https://api.qrserver.com/v1/create-qr-code/?size=260x260&margin=6&data=" +
                     Uri.EscapeDataString(loginUrl);
            return await client.GetByteArrayAsync(qr, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadFirstUrl(JsonDocument? doc)
    {
        if (doc is null) return null;
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in data.EnumerateArray())
        {
            if (item.TryGetProperty("url", out var urlEl))
            {
                var url = urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(url)) return url;
            }
        }
        return null;
    }

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>网易云封面把图片 id 换算成两级目录，例如 109951163 → 109951163 的 md5 路径规则。</summary>
    private static string PicIdToPath(string picId)
    {
        var bytes = MD5.HashData(Encoding.UTF8.GetBytes("n" + picId));
        var hex = Convert.ToHexStringLower(bytes);
        return hex[..2] + "/" + hex.Substring(2, 2);
    }
}

/// <summary>weapi 的两层 AES + RSA。算法与网页端一致，密钥每请求随机生成。</summary>
internal static class WeapiCrypto
{
    private const string Nonce = "0CoJUm6Qyw8W8jud";
    private const string Iv = "0102030405060708";
    private const string Exponent = "010001";
    private const string Modulus =
        "00e0b509f6259df8642dbc35662901477df22677ec152b5ff68ace615bb7b725152b3ab17a876aea8a5aa76d2e417629ec" +
        "4ee341f56135fccf695280104e0312ecbda92557c93870114af6c9d05c4f7f0c3685b7a46bee255932575cce10b424d813cf" +
        "e4875d3e82047b97ddef52741d546b8e289dc6935b3ece0462db0a22b8e7";

    public static (string Params, string Key) Encrypt(string json)
    {
        var secret = RandomKey(16);
        var once = AesEncrypt(json, Nonce);
        var twice = AesEncrypt(once, secret);
        return (twice, RsaEncrypt(secret));
    }

    private static string RandomKey(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var sb = new StringBuilder(length);
        foreach (var b in bytes) sb.Append(chars[b % chars.Length]);
        return sb.ToString();
    }

    private static string AesEncrypt(string text, string key)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(key);
        aes.IV = Encoding.UTF8.GetBytes(Iv);
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor();
        var data = Encoding.UTF8.GetBytes(text);
        var cipher = encryptor.TransformFinalBlock(data, 0, data.Length);
        return Convert.ToBase64String(cipher);
    }

    private static string RsaEncrypt(string secret)
    {
        // 网页端把 key 倒过来当大整数做 modpow，再补零到 256 位十六进制。
        var raw = Encoding.UTF8.GetBytes(secret);
        Array.Reverse(raw);
        var m = new BigInteger(raw, isUnsigned: true, isBigEndian: true);
        var e = new BigInteger(Convert.FromHexString(Exponent), isUnsigned: true, isBigEndian: true);
        var n = new BigInteger(Convert.FromHexString(Modulus), isUnsigned: true, isBigEndian: true);
        var c = BigInteger.ModPow(m, e, n);
        return c.ToString("x", CultureInfo.InvariantCulture).PadLeft(256, '0');
}
}
