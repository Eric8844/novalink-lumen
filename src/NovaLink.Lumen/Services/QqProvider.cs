using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using NovaLink.Lumen.Services.Music;

namespace NovaLink.Lumen.Services;

/// <summary>
/// QQ 音乐的 provider。搜索、直链、歌词、推荐全部走 <see cref="QqMusicBridge"/>（常驻 sidecar），
/// 登录态是 sidecar 发的不透明 token（放 <c>x-qq-session</c> 头），不参与我们自己的 Cookie 逻辑。
/// </summary>
public sealed class QqProvider : IMusicProvider
{
    private readonly QqMusicBridge _bridge;
    private const string FixedQuality = "320"; // 固定 320k MP3（界面不再提供音质选项）

    public QqProvider(QqMusicBridge bridge)
    {
        _bridge = bridge;
    }

    public string Key => "qq";

    public string DisplayName => "QQ 音乐";

    public bool IsLoggedIn => _bridge.HasToken;

    public IReadOnlyList<MusicQualityOption> QualityOptions { get; } = new MusicQualityOption[]
    {
        new("m4a", "标准 96k"),
        new("128", "标准 128k"),
        new("320", "高品质 320k"),
        new("flac", "无损 FLAC"),
        new("ape", "APE"),
    };

    public string DefaultQuality => "320";

    public string Quality
    {
        get => FixedQuality;
        set { }
    }

    public string? LoginHint => "QQ 音乐要登录后才能拿播放直链：点「扫码登录」，用手机 QQ 音乐扫弹窗里的二维码。";

    /// <summary>上一次解析直链失败的真实原因，界面照这个提示（别再说「要登录」）。</summary>
    public string? LastPlayError { get; private set; }

    public string? AccountName => _bridge.Nick;

    public string? AvatarUrl => _bridge.Avatar;

    // 匿名也能搜索/听榜单，只有拿直链要登录 —— 别一上来就把界面挡在登录页后面。
    public bool RequiresLogin => false;

    public void Logout() => _ = _bridge.LogoutAsync();

    public async Task RefreshAccountAsync(CancellationToken ct = default)
    {
        await _bridge.RefreshAccountAsync(ct).ConfigureAwait(false);
    }

    public void SetAccount(string? name, string? avatarUrl)
    {
        // QQ 的昵称头像由 sidecar 的 /login/status 提供，这里不用外部写回。
    }

    public async Task<IReadOnlyList<MusicTrack>> SearchAsync(string query, int limit, CancellationToken ct = default)
    {
        var url = "/search?keyword=" + Uri.EscapeDataString(query) + "&type=song&page=1&limit=" + limit;
        using var doc = await _bridge.GetJsonAsync(url, ct).ConfigureAwait(false);
        var items = QqMusicBridge.Navigate(doc, "items");
        if (items is null || items.Value.ValueKind != JsonValueKind.Array)
        {
            // 上游限流时这里会拿到 code=502 / errorKey=search.rejected，别让界面说「没搜到」。
            var code = QqMusicBridge.ReadInt(doc, "code");
            var key = QqMusicBridge.ReadString(doc, "errorKey");
            var message = QqMusicBridge.ReadString(doc, "message");
            throw new InvalidOperationException(key == "search.rejected" || code == 502
                ? "QQ 音乐把这次搜索挡下来了（它的反爬限流），等十几秒再搜，或换个关键词。"
                : "QQ 音乐返回了意外结果" + (code is null ? "" : "（code " + code + "）") + (message is null ? "" : "：" + message) + "。");
        }

        var list = new List<MusicTrack>();
        foreach (var item in items.Value.EnumerateArray())
        {
            var mid = Read(item, "mid");
            var title = Read(item, "title") ?? Read(item, "name");
            if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(title)) continue;
            var artist = Read(item, "singer");
            var album = Read(item, "album");
            list.Add(new MusicTrack(Key, mid!, title!, artist ?? "", album ?? "", Read(item, "cover")));
        }
        return list;
    }

    public async Task<string?> ResolveStreamUrlAsync(MusicTrack track, CancellationToken ct = default)
    {
        LastPlayError = null;
        if (!IsLoggedIn)
        {
            LastPlayError = LoginHint;
            return null;
        }
        var url = "/getMusicPlay/" + Uri.EscapeDataString(track.Id) + "?quality=" + Uri.EscapeDataString(Quality);
        using var doc = await _bridge.GetJsonAsync(url, ct).ConfigureAwait(false);
        var play = QqMusicBridge.Navigate(doc, "data", "playUrl");
        if (play is null || play.Value.ValueKind != JsonValueKind.Object)
        {
            // 失败时服务端不一定给 playUrl，往往只给代码/文案，把它翻出来给人看。
            var code = QqMusicBridge.ReadInt(doc, "code") ?? QqMusicBridge.ReadInt(doc, "data", "code");
            var message = QqMusicBridge.ReadString(doc, "message") ?? QqMusicBridge.ReadString(doc, "error");
            LastPlayError = code is 401 or 403
                ? "QQ 音乐的登录态失效了：退出登录后重新扫一次码。"
                : "QQ 音乐没给这首歌的播放地址" + (message is null ? "" : "（" + message + "）") +
                  "，多半是会员或版权限制，换一首试试。";
            return null;
        }
        foreach (var entry in play.Value.EnumerateObject())
        {
            var value = Read(entry.Value, "url");
            if (!string.IsNullOrWhiteSpace(value)) return value;
            // 取不到直链时，服务端会在同一个对象里带上限制原因，照它翻译成人话。
            var key = ReadNested(entry.Value, "restriction", "key") ?? Read(entry.Value, "error");
            var code = ReadCode(entry.Value);
            LastPlayError = code switch
            {
                104003 => "这首歌要会员（或该账号没有版权），QQ 音乐不给直链。换一首，或到 App 里确认能播再回来试。",
                104004 => "这首歌在你所在地区没有版权，换一首试试。",
                _ => key switch
                {
                    "url_unavailable" => "QQ 音乐没有给这首歌的直链（一般是会员/版权限制）。",
                    null => "QQ 音乐没有给这首歌的直链。",
                    _ => "QQ 音乐拒绝了这次请求：" + key + "。",
                },
            };
            return null;
        }
        LastPlayError ??= "QQ 音乐没有给这首歌的直链（一般是会员/版权限制）。";
        return null;
    }

    public async Task<string?> FetchLyricsAsync(MusicTrack track, CancellationToken ct = default)
    {
        var url = "/getLyric/" + Uri.EscapeDataString(track.Id);
        using var doc = await _bridge.GetJsonAsync(url, ct).ConfigureAwait(false);
        return QqMusicBridge.ReadString(doc, "data", "lyric")
               ?? QqMusicBridge.ReadString(doc, "lyric");
    }

    public IReadOnlyList<MusicShortcut> Shortcuts { get; } = new[]
    {
        new MusicShortcut("radio", "个性电台", "按你的口味随机放"),
        new MusicShortcut("toplist", "热歌推荐", "站点当前最热"),
    };

    public async Task<IReadOnlyList<MusicTrack>> LoadShortcutAsync(string shortcutId, int limit, CancellationToken ct = default)
    {
        if (shortcutId == "radio")
        {
            var radio = await ReadRadioAsync(limit, ct).ConfigureAwait(false);
            if (radio.Count > 0) return radio;
        }
        return await RecommendToplistsAsync(limit, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MusicTrack>> RecommendAsync(int limit, CancellationToken ct = default)
    {
        // 优先用「猜你喜欢 / 私人电台」，未登录或接口不通时退回热歌榜。
        var list = await ReadRadioAsync(limit, ct).ConfigureAwait(false);
        if (list.Count > 0) return list;
        return await RecommendToplistsAsync(limit, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<MusicTrack>> RecommendToplistsAsync(int limit, CancellationToken ct)
    {
        using var doc = await _bridge.GetJsonAsync("/recommend/toplists", ct).ConfigureAwait(false);
        var items = QqMusicBridge.Navigate(doc, "data", "items");
        if (items is null || items.Value.ValueKind != JsonValueKind.Array) return Array.Empty<MusicTrack>();

        var result = new List<MusicTrack>();
        foreach (var item in items.Value.EnumerateArray())
        {
            var mid = Read(item, "mid");
            var title = Read(item, "title") ?? Read(item, "name");
            if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(title)) continue;
            result.Add(new MusicTrack(Key, mid!, title!, Read(item, "singer") ?? "", Read(item, "album") ?? ""));
            if (result.Count >= limit) break;
        }
        return result;
    }

    /// <summary>QQ 音乐的「刷歌」= 私人电台/推荐流，返回一批可直接播放的曲子。</summary>
    private async Task<IReadOnlyList<MusicTrack>> ReadRadioAsync(int limit, CancellationToken ct)
    {
        using var doc = await _bridge.GetJsonAsync("/radio/recommendation-tracks?limit=" + limit, ct).ConfigureAwait(false);
        var items = QqMusicBridge.Navigate(doc, "data", "tracks")
                    ?? QqMusicBridge.Navigate(doc, "data", "items");
        if (items is null || items.Value.ValueKind != JsonValueKind.Array) return Array.Empty<MusicTrack>();

        var list = new List<MusicTrack>();
        foreach (var item in items.Value.EnumerateArray())
        {
            var mid = Read(item, "mid") ?? Read(item, "songmid");
            var title = Read(item, "title") ?? Read(item, "name") ?? Read(item, "songname");
            if (string.IsNullOrWhiteSpace(mid) || string.IsNullOrWhiteSpace(title)) continue;
            list.Add(new MusicTrack(Key, mid!, title!, Read(item, "singer") ?? Read(item, "singername") ?? "", Read(item, "album") ?? ""));
        }
        return list;
    }

    private static string? Read(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.Array => string.Join(" / ", value.EnumerateArray()
                .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()
                    : x.ValueKind == JsonValueKind.Object && x.TryGetProperty("name", out var n) ? n.GetString()
                    : null)
                .Where(x => !string.IsNullOrWhiteSpace(x))),
            JsonValueKind.Object => value.TryGetProperty("name", out var inner) ? inner.GetString() : null,
            _ => null,
        };
    }

    private static string? ReadNested(JsonElement element, string outer, string inner)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty(outer, out var node) || node.ValueKind != JsonValueKind.Object) return null;
        if (!node.TryGetProperty(inner, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    // QQ 的失败原因藏在 data.playUrl[mid].restriction.codes.result（104003 = 会员/版权限制）。
    private static int? ReadCode(JsonElement play)
    {
        if (play.ValueKind != JsonValueKind.Object) return null;
        if (!play.TryGetProperty("restriction", out var restriction) || restriction.ValueKind != JsonValueKind.Object) return null;
        if (!restriction.TryGetProperty("codes", out var codes) || codes.ValueKind != JsonValueKind.Object) return null;
        if (!codes.TryGetProperty("result", out var result)) return null;
        return result.ValueKind == JsonValueKind.Number && result.TryGetInt32(out var value) ? value : null;
    }
}
