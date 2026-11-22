using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NovaLink.Lumen.Core;

namespace NovaLink.Lumen.Services.Music;

/// <summary>
/// 在线音乐的统一入口：三个厂商各一个 <see cref="IMusicProvider"/>，
/// 登录态（Cookie）存在数据目录的 <c>music\session.json</c> 里。
/// </summary>
public sealed class MusicService
{
    /// <summary>每个平台选中的音质（存在 music\session.json 里，重启后沿用）。</summary>
    private readonly Dictionary<string, string> _quality = new();
    private readonly AppPaths _paths;
    private readonly NeteaseProvider _netease;
    private readonly KugouProvider _kugou;
    /// <summary>由上层注册进来的平台（例如走 sidecar 的 QQ 音乐）。</summary>
    private readonly List<IMusicProvider> _extra = new();
    private readonly object _saveLock = new();

    public MusicService(AppPaths paths)
    {
        _paths = paths;
        var (neteaseCookie, kugouCookie) = LoadSession();
        _netease = new NeteaseProvider(SaveSessionQuietly, neteaseCookie);
        _kugou = new KugouProvider(kugouCookie);
    }

    public IReadOnlyList<IMusicProvider> Providers => new IMusicProvider[] { _netease, _kugou }.Concat(_extra).ToList();

    /// <summary>注册一个外部平台（App 层实现，Service 层不认识它）。</summary>
    public void Register(IMusicProvider provider)
    {
        _extra.RemoveAll(x => string.Equals(x.Key, provider.Key, StringComparison.Ordinal));
        _extra.Add(provider);
    }

    public NeteaseProvider Netease => _netease;


    public KugouProvider Kugou => _kugou;

    public IMusicProvider Get(string key)
    {
        if (key == "netease") return _netease;
        if (key == "kugou") return _kugou;
        var extra = _extra.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
        return extra ?? _kugou;
    }

    public string SessionFile
    {
        get
        {
            var dir = Path.Combine(_paths.Root, "music");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "session.json");
        }
    }


    public void SaveSessionQuietly()
    {
        try
        {
            lock (_saveLock)
            {
                var payload = new Dictionary<string, string>
                {
                    ["netease"] = _netease.SessionCookie(),
                    ["kugou"] = _kugou.SessionCookie(),
                };
                foreach (var pair in _quality) payload["quality:" + pair.Key] = pair.Value;
                File.WriteAllText(SessionFile, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            }
        }
        catch
        {
            // 登录态存不下来不该阻断播放。
        }
    }

    private (string? Netease, string? Kugou) LoadSession()
    {
        try
        {
            var file = Path.Combine(_paths.Root, "music", "session.json");
            if (!File.Exists(file)) return (null, null);
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file));
            if (map is null) return (null, null);
            map.TryGetValue("netease", out var n);
            map.TryGetValue("kugou", out var k);
            foreach (var pair in map)
            {
                if (pair.Key.StartsWith("quality:", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    _quality[pair.Key.Substring("quality:".Length)] = pair.Value;
                }
            }
            return (string.IsNullOrWhiteSpace(n) ? null : n, string.IsNullOrWhiteSpace(k) ? null : k);
        }
        catch
        {
            return (null, null);
        }
    }

    /// <summary>取某个平台当前选中的音质（跟着设置走，没有就用自己的默认档）。</summary>
    public string GetQuality(string key)
    {
        var provider = Get(key);
        if (provider is null) return string.Empty;
        if (_quality.TryGetValue(key, out var saved) && !string.IsNullOrWhiteSpace(saved))
        {
            foreach (var option in provider.QualityOptions)
            {
                if (string.Equals(option.Id, saved, StringComparison.Ordinal)) { provider.Quality = saved; return saved; }
            }
        }
        return provider.Quality;
    }

    /// <summary>切换音质并落盘。</summary>
    public void SetQuality(string key, string quality)
    {
        var provider = Get(key);
        if (provider is null) return;
        provider.Quality = quality;
        _quality[key] = quality;
        SaveSessionQuietly();
    }

    public void Logout(string key)
    {
        Get(key)?.Logout();
        SaveSessionQuietly();
        ClearWebSession();
    }

    /// <summary>
    /// 清掉「音乐登录用」那个 WebView2 会话目录。
    /// 只清 Cookie 是不够的：官方登录页的登录态保存在 WebView2 自己的 profile 里，
    /// 不清掉它，下次打开登录弹窗会带着旧 Cookie 直接自动登录，看起来就像「退出登录没生效」。
    /// </summary>
    public void ClearWebSession()
    {
        try
        {
            var folder = System.IO.Path.Combine(_paths.Root, "WebView2-music");
            for (var attempt = 0; attempt < 3 && System.IO.Directory.Exists(folder); attempt++)
            {
                try { System.IO.Directory.Delete(folder, true); }
                catch { System.Threading.Thread.Sleep(300); }
            }
            AppLog.Info("music", "已清理音乐 WebView 会话目录：" + folder + "，存在=" + System.IO.Directory.Exists(folder));
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "清理音乐 WebView 会话失败：" + ex.Message);
        }
    }

    /// <summary>上次播放的在线曲目（重启后据此恢复；是否自动播放由设置决定）。</summary>
    public sealed record LastPlayedTrack(string Provider, string Id, string Title, string Artist, string? CoverUrl, double PositionSeconds);

    private string LastPlayedFile => Path.Combine(_paths.Root, "music", "last-played.json");

    /// <summary>记下正在播的在线曲目（位置由调用方定期更新）。</summary>
    public void SaveLastPlayed(LastPlayedTrack track)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(_paths.Root, "music"));
            File.WriteAllText(LastPlayedFile, JsonSerializer.Serialize(track));
        }
        catch (Exception ex)
        {
            AppLog.Warn("music", "保存上次在线曲目失败：" + ex.Message);
        }
    }

    /// <summary>读回上次的在线曲目；没有就返回 null。</summary>
    public LastPlayedTrack? LoadLastPlayed()
    {
        try
        {
            if (!File.Exists(LastPlayedFile)) return null;
            return JsonSerializer.Deserialize<LastPlayedTrack>(File.ReadAllText(LastPlayedFile));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只判断「有没有上次的在线曲目」，不做 IO 之外的副作用。</summary>
    public LastPlayedTrack? LastPlayedOrNull() => LoadLastPlayed();
}
