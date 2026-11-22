using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NovaLink.Lumen.Services.Music;

/// <summary>
/// 一条在线曲目。Provider 决定字段含义：
/// netease → Id 是数字歌曲 id；qq → Id 是歌曲 mid；kugou → Id 是 hash（Extra 里补 albumid）。
/// </summary>
public sealed record MusicTrack(
    string Provider,
    string Id,
    string Title,
    string Artist,
    string Album = "",
    string? CoverUrl = null,
    string? Extra = null)
{
    public string ArtistOrDefault => string.IsNullOrWhiteSpace(Artist) ? "未知歌手" : Artist;

    public string AlbumOrDefault => string.IsNullOrWhiteSpace(Album) ? "" : Album;

    /// <summary>列表里显示的一行副标题。</summary>
    public string Subtitle => AlbumOrDefault.Length == 0 ? ArtistOrDefault : ArtistOrDefault + " · " + AlbumOrDefault;
}

/// <summary>一个可选的音质档位。Id 用各家协议里的原始值，Name 是界面上的叫法。</summary>
public sealed record MusicQualityOption(string Id, string Name);

/// <summary>某个音源自己的「专属入口」：榜单、私人电台之类。<paramref name="Id"/> 由各平台自己解释。</summary>
public sealed record MusicShortcut(string Id, string Title, string Hint);

/// <summary>一个音乐平台的接入实现。所有实现都不依赖 Node，直接说各家的 HTTP 协议。</summary>
public interface IMusicProvider
{
    /// <summary>稳定标识，用于持久化 Cookie 与界面切换。</summary>
    string Key { get; }

    string DisplayName { get; }

    bool IsLoggedIn { get; }

    /// <summary>这家平台支持的音质档位（从低到高），界面按这个顺序给出选项。</summary>
    IReadOnlyList<MusicQualityOption> QualityOptions { get; }

    /// <summary>默认音质（账号权限不够时会退回这一档）。</summary>
    string DefaultQuality { get; }

    /// <summary>当前选中的音质，改动只影响之后取的直链。</summary>
    string Quality { get; set; }

    /// <summary>登录后才能拿直链的平台（QQ）在未登录时给一句人话。</summary>
    string? LoginHint { get; }

    /// <summary>登录后的昵称；未登录或拿不到时返回 null（界面显示「已登录」）。</summary>
    string? AccountName { get; }

    /// <summary>登录后的头像地址；没有就返回 null，界面退回平台图标。</summary>
    string? AvatarUrl { get; }

    /// <summary>清掉本地登录态（Cookie 与缓存的昵称/头像）。</summary>
    void Logout();

    /// <summary>已登录时补拉昵称与头像，失败就当没有。</summary>
    Task RefreshAccountAsync(CancellationToken ct = default);

    /// <summary>登录页里抓到的昵称/头像，直接写进来（拿不到就传 null）。</summary>
    void SetAccount(string? name, string? avatarUrl);

    Task<IReadOnlyList<MusicTrack>> SearchAsync(string query, int limit, CancellationToken ct = default);

    /// <summary>最近一次解析直链失败的原因（界面直接显示这句），成功时为 null。</summary>
    string? LastPlayError { get; }

    /// <summary>解析播放直链；解析不到返回 null。</summary>
    Task<string?> ResolveStreamUrlAsync(MusicTrack track, CancellationToken ct = default);

    Task<string?> FetchLyricsAsync(MusicTrack track, CancellationToken ct = default);

    /// <summary>是否必须先登录才能用（决定界面上要不要先弹登录）。</summary>
    bool RequiresLogin { get; }

    /// <summary>「推荐」区块：不要登录就尽量给，给不出返回空列表。</summary>
    Task<IReadOnlyList<MusicTrack>> RecommendAsync(int limit, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MusicTrack>>(Array.Empty<MusicTrack>());

    /// <summary>这家平台自己的入口（榜单、私人电台…），界面在「推荐」上方排成一排。</summary>
    IReadOnlyList<MusicShortcut> Shortcuts { get; }

    /// <summary>按 <see cref="Shortcuts"/> 里的 Id 取一批曲子；不支持或取不到就返回空列表。</summary>
    Task<IReadOnlyList<MusicTrack>> LoadShortcutAsync(string shortcutId, int limit, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MusicTrack>>(Array.Empty<MusicTrack>());
}

/// <summary>网易云扫码登录的两步：先取 unikey 出二维码，再轮询结果。</summary>
public sealed record MusicQrLogin(string Key, string Url, byte[]? Image);

/// <summary>二维码轮询结果：800 等待扫码 / 801 已扫待确认 / 802 过期 / 803 成功。</summary>
public sealed record MusicQrStatus(int Code, string Message, bool LoggedIn);
