using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Services.Music;

/// <summary>
/// 酷狗音乐。搜索走 <c>mobilecdn/api/v3/search/song</c>，直链走 <c>trackercdn</c> 的 v2 接口
/// （key = md5(hash + "kgcloud")），歌词用 <c>krcs</c> 找候选再 <c>lyrics.kugou.com/download</c> 下载。
/// 这三步都不需要登录，免费曲目可直接播。
/// </summary>
public sealed class KugouProvider : IMusicProvider
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";

    private readonly HttpClient _http;
    private readonly CookieContainer _cookies = new();

    public KugouProvider(string? sessionCookie = null)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            CookieContainer = _cookies,
            UseCookies = true
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        // 酷狗的 mobilecdn 在部分机器上 HTTPS 证书链不被信任，走 HTTP 更稳。
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        if (!string.IsNullOrWhiteSpace(sessionCookie)) ImportCookie(sessionCookie);
    }

    public string Key => "kugou";

    public string DisplayName => "酷狗音乐";

    public bool IsLoggedIn => !string.IsNullOrEmpty(SessionCookie());

    public string? LoginHint => null;

    public string? LastPlayError => null;

    /// <summary>把浏览器 / 弹窗里拿到的 Cookie 头灌进容器（登录后才有会员直链）。</summary>
    public void ImportCookie(string cookie)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return;
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            try { _cookies.Add(new System.Net.Cookie(part[..eq], part[(eq + 1)..], "/", ".kugou.com")); }
            catch { }
        }
    }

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
        foreach (Cookie c in _cookies.GetCookies(new Uri("https://www.kugou.com"))) c.Expired = true;
    }

    public Task RefreshAccountAsync(CancellationToken ct = default) => Task.CompletedTask;
    public string SessionCookie()
    {
        var parts = new List<string>();
        foreach (System.Net.Cookie cookie in _cookies.GetCookies(new Uri("https://www.kugou.com")))
        {
            if (cookie.Name is "KuGoo" or "token" or "userid") parts.Add(cookie.Name + "=" + cookie.Value);
        }
        return string.Join("; ", parts);
    }

    public async Task<IReadOnlyList<MusicTrack>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        var url = "http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=" +
                  Uri.EscapeDataString(query) + "&page=1&pagesize=" + Math.Clamp(limit, 1, 50);
        var list = new List<MusicTrack>();
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (doc is null) return list;
        if (!doc.RootElement.TryGetProperty("data", out var data)) return list;
        if (!data.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in info.EnumerateArray())
        {
            var hash = Str(item, "hash");
            if (hash.Length == 0) continue;
            var title = Str(item, "songname");
            var singer = Str(item, "singername");
            var album = Str(item, "album_name");
            // 榜单接口里有一部分条目只有 "歌手 - 歌名" 的 filename，名字字段是空的。
            if ((title.Length == 0 || singer.Length == 0) && item.TryGetProperty("filename", out var fnEl))
            {
                var full = fnEl.ToString();
                var sep = full.IndexOf(" - ", StringComparison.Ordinal);
                if (sep > 0)
                {
                    if (singer.Length == 0) singer = full[..sep].Trim();
                    if (title.Length == 0) title = full[(sep + 3)..].Trim();
                }
                else if (title.Length == 0) title = full.Trim();
            }
            if (album.Length == 0) album = Str(item, "remark");
            var albumId = item.TryGetProperty("album_id", out var a) ? a.ToString() : "";
            var duration = item.TryGetProperty("duration", out var d) && d.TryGetInt32(out var secs) ? secs : 0;
            var extra = albumId + "|" + duration;
            list.Add(new MusicTrack(Key, hash, title, singer, album, null, extra));
        }
        return list;
    }

    public IReadOnlyList<MusicQualityOption> QualityOptions { get; } = new[]
    {
        new MusicQualityOption("hq", "高品质 320k"),
        new MusicQualityOption("flac", "无损 FLAC"),
        new MusicQualityOption("sq", "高解析")
    };

    public string DefaultQuality { get; } = "hq";

    public string Quality { get => "hq"; set { } } // 固定 320k（hq），界面不再提供音质选项

    public async Task<string?> ResolveStreamUrlAsync(MusicTrack track, CancellationToken ct = default)
    {
        var key = Md5Hex(track.Id + "kgcloud");
        var url = "http://trackercdn.kugou.com/i/?cmd=4&hash=" + Uri.EscapeDataString(track.Id) +
                  "&key=" + key + "&pid=1&appid=1005&behavior=play&br=" + Quality;
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (doc is null) return null;
        var root = doc.RootElement;
        if (root.TryGetProperty("url", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in arr.EnumerateArray())
            {
                var s = u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        // 付费曲目这里会返回 error 文本，交给上层提示。
        return null;
    }

    public async Task<string?> FetchLyricsAsync(MusicTrack track, CancellationToken ct = default)
    {
        var search = "http://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword=&duration=&hash=" +
                     Uri.EscapeDataString(track.Id);
        string? id = null;
        string? accessKey = null;
        using (var doc = await GetJsonAsync(search, ct).ConfigureAwait(false))
        {
            if (doc is null) return null;
            if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in cands.EnumerateArray())
                {
                    id = Str(c, "id");
                    accessKey = Str(c, "accesskey");
                    if (id.Length > 0 && accessKey.Length > 0) break;
                }
            }
        }
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(accessKey)) return null;

        var download = "http://lyrics.kugou.com/download?ver=1&client=pc&id=" + Uri.EscapeDataString(id) +
                       "&accesskey=" + Uri.EscapeDataString(accessKey) + "&fmt=lrc&charset=utf8";
        using var lyricDoc = await GetJsonAsync(download, ct).ConfigureAwait(false);
        if (lyricDoc is null) return null;
        var content = Str(lyricDoc.RootElement, "content");
        if (content.Length == 0) return null;
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(content));
        }
        catch
        {
            return null;
        }
    }

    public bool RequiresLogin => false;

    public IReadOnlyList<MusicShortcut> Shortcuts { get; } = new[]
    {
        new MusicShortcut("8888", "酷狗热歌榜", "全站最热"),
        new MusicShortcut("6666", "酷狗TOP500", "长期霸榜"),
    };

    /// <summary>「推荐」用酷狗热歌榜（rankid 8888），移动端公开接口。</summary>
    public Task<IReadOnlyList<MusicTrack>> RecommendAsync(int limit, CancellationToken ct = default)
        => LoadRankAsync("8888", limit, ct);

    public Task<IReadOnlyList<MusicTrack>> LoadShortcutAsync(string shortcutId, int limit, CancellationToken ct = default)
        => LoadRankAsync(shortcutId, limit, ct);

    private async Task<IReadOnlyList<MusicTrack>> LoadRankAsync(string rankId, int limit, CancellationToken ct)
    {
        var list = new List<MusicTrack>();
        var url = "http://mobilecdn.kugou.com/api/v3/rank/song?rankid=" + rankId + "&page=1&pagesize=" +
                  Math.Clamp(limit, 1, 30) + "&with_res_tag=0";
        using var doc = await GetJsonAsync(url, ct).ConfigureAwait(false);
        if (doc is null) return list;
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Array) return list;

        foreach (var item in info.EnumerateArray())
        {
            if (list.Count >= limit) break;
            var hash = Str(item, "hash");
            if (string.IsNullOrEmpty(hash)) continue;
            var title = Str(item, "songname");
            var singer = Str(item, "singername");
            var album = Str(item, "album_name");
            // 榜单接口里有一部分条目只有 "歌手 - 歌名" 的 filename，名字字段是空的。
            if ((title.Length == 0 || singer.Length == 0) && item.TryGetProperty("filename", out var fnEl))
            {
                var full = fnEl.ToString();
                var sep = full.IndexOf(" - ", StringComparison.Ordinal);
                if (sep > 0)
                {
                    if (singer.Length == 0) singer = full[..sep].Trim();
                    if (title.Length == 0) title = full[(sep + 3)..].Trim();
                }
                else if (title.Length == 0) title = full.Trim();
            }
            if (album.Length == 0) album = Str(item, "remark");

            var albumId = Str(item, "album_id");
            var cover = string.IsNullOrEmpty(albumId) || albumId == "0"
                ? null
                : "https://imge.kugou.com/stdmusic/240/" + albumId + ".jpg";
            list.Add(new MusicTrack(Key, hash, title, singer, album, cover));
        }
        return list;
    }
    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;
            // 酷狗偶尔返回 GBK 文本，这里先按 UTF-8 读；失败就交给 JSON 解析报错后返回 null。
            return JsonDocument.Parse(text);
        }
        catch
        {
            return null;
        }
    }

    private static string Md5Hex(string text) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));

    private static string Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
