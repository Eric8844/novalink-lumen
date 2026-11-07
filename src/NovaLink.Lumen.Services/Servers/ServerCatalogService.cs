using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace NovaLink.Lumen.Services.Servers;

/// <summary>
/// 公开服务器目录里的一台服务器。字段全部来自目录列表页，不做任何加工：
/// 在线人数是目录缓存的数字，真实延迟与 MOTD 由 <see cref="ServerBrowserService"/> 另行实测。
/// </summary>
public sealed record CatalogServer(
    string Id,
    string Name,
    string Address,
    int Players,
    int MaxPlayers,
    bool Online,
    string? IconUrl,
    string? BannerUrl);

/// <summary>目录的一页。Error 非空表示这一页没取到（网络或解析失败），此时 Items 可能为空。</summary>
public sealed record CatalogPage(IReadOnlyList<CatalogServer> Items, bool HasMore, string? Error);

/// <summary>目录类型 chip 的数据：Label 是中文名，Slug 是目录站点的分类路径（空 = 全部）。</summary>
public sealed record CatalogType(string Label, string Slug);

/// <summary>目录支持的类型分类。顺序即界面 chip 的顺序。</summary>
public static class ServerCatalogTypes
{
    /// <summary>界面上直接显示的类型（「全部」排第一）。</summary>
    public static IReadOnlyList<CatalogType> Primary { get; } = new List<CatalogType>
    {
        new("全部", ""),
        new("生存", "survival"),
        new("空岛", "skyblock"),
        new("起床战争", "bedwars"),
        new("PvP", "pvp"),
        new("创造", "creative"),
        new("模组", "modded")
    };

    /// <summary>点「更多类型」之后展开的分类。</summary>
    public static IReadOnlyList<CatalogType> More { get; } = new List<CatalogType>
    {
        new("经济", "economy"),
        new("派系", "factions"),
        new("监狱", "prison"),
        new("小游戏", "parkour"),
        new("角色扮演", "roleplay"),
        new("RPG", "rpg"),
        new("宝可梦", "pixelmon"),
        new("Cobblemon", "cobblemon"),
        new("生电/原版", "smp"),
        new("无政府", "anarchy"),
        new("互通服", "cross-play"),
        new("白名单", "whitelist"),
        new("新服", "new"),
        new("老服", "old")
    };
}

/// <summary>
/// 公开服务器目录（minecraftservers.org）的读取器。
/// <para>
/// 这个站点只提供 HTML，没有 API、也不需要 key，所以这里用正则从列表页里切卡片，
/// 不引入任何 HTML 解析依赖。所有失败都转成一句中文错误放进 <see cref="CatalogPage.Error"/>，
/// 绝不把异常抛给界面线程——界面拿到空页 + 错误文案后显示「重试」即可。
/// </para>
/// <para>
/// 路由（2026-11 实测）：全部第 1 页 <c>/</c>、第 N 页 <c>/index/N</c>；
/// 分类 <c>/type/{slug}/{page}</c>；搜索第一页是 <c>POST /search</c>，后续页 <c>/search/{term}/{page}</c>。
/// 每页 20 条，块以 <c>data-id="..." class="server-listing"</c> 开头。
/// </para>
/// </summary>
public static class ServerCatalogService
{
    /// <summary>目录站点根地址。</summary>
    public const string SiteUrl = "https://minecraftservers.org";

    /// <summary>请求目录时使用的 User-Agent（站点会拒绝空 UA）。</summary>
    public const string UserAgent = "NovaLink Lumen/1.5.1";

    /// <summary>实测每页 20 条；用来判断「还有没有下一页」的兜底条件。</summary>
    private const int PageSize = 20;

    /// <summary>单个卡片块的扫描上限：桌面 + 移动两份结构约 4~6KB，留足余量。</summary>
    private const int MaxBlockChars = 24000;

    private static readonly HttpClient Http = CreateHttp();

    private static readonly Regex ListingStart =
        new("data-id=\"(\\d+)\"", RegexOptions.Compiled);

    private static readonly Regex NamePattern =
        new("<div class=\"col-md-48 name\">\\s*<a[^>]*>(?<v>.*?)</a>",
            RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex NameFallback =
        new("<a href=\"/server/(?<id>\\d+)\"[^>]*>(?<v>.*?)</a>",
            RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex UrlPattern =
        new("<div class=\"(?:mobile )?url\">(?<v>[^<]*)</div>", RegexOptions.Compiled);

    private static readonly Regex PlayersPattern =
        new("<div class=\"value\">\\s*(?<a>\\d+)\\s*/\\s*(?<b>\\d+)\\s*</div>", RegexOptions.Compiled);

    private static readonly Regex StatusPattern =
        new("<div class=\"value (?<s>online|offline)\">", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BannerPattern =
        new("src=\"(?<v>/banners/[^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TagPattern = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex SpacePattern = new("\\s+", RegexOptions.Compiled);
    private static readonly Regex NextPagePattern = new(">next</a>", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 读取一页目录。<paramref name="query"/> 非空时走搜索（忽略类型），
    /// 否则按 <paramref name="typeSlug"/> 分类（空 = 全部）。
    /// </summary>
    public static async Task<CatalogPage> BrowseAsync(
        string? query,
        string? typeSlug,
        int page,
        CancellationToken ct = default)
    {
        var term = Normalize(query);
        var type = Normalize(typeSlug);
        var pageNumber = Math.Max(1, page);

        try
        {
            var html = term is null
                ? await FetchCatalogAsync(type, pageNumber, ct).ConfigureAwait(false)
                : await FetchSearchAsync(term, pageNumber, ct).ConfigureAwait(false);

            var items = Parse(html);
            if (items.Count == 0)
                return new CatalogPage(items, false, null);

            var hasMore = NextPagePattern.IsMatch(html) || items.Count >= PageSize;
            return new CatalogPage(items, hasMore, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 页面已经离开，安静地返回空页，不要弹错误。
            return new CatalogPage(Array.Empty<CatalogServer>(), false, null);
        }
        catch (TaskCanceledException)
        {
            return new CatalogPage(Array.Empty<CatalogServer>(), false, "读取服务器目录超时了，请稍后点「重试」再试一次。");
        }
        catch (HttpRequestException ex)
        {
            AppLog.Warn("servers", "服务器目录请求失败：" + ex.Message);
            return new CatalogPage(Array.Empty<CatalogServer>(), false,
                "连不上服务器目录。这个站点在国外，网络不通或很慢时会这样——稍后重试，或先用「同一局域网」扫描。");
        }
        catch (Exception ex)
        {
            AppLog.Warn("servers", "服务器目录解析失败：" + ex.Message);
            return new CatalogPage(Array.Empty<CatalogServer>(), false,
                "服务器目录这次没能读出来，请稍后点「重试」。");
        }
    }

    // ------------------------------------------------------------- 请求

    private static async Task<string> FetchCatalogAsync(string? type, int page, CancellationToken ct)
    {
        var url = type is null
            ? (page <= 1 ? SiteUrl + "/" : SiteUrl + "/index/" + page.ToString(CultureInfo.InvariantCulture))
            : SiteUrl + "/type/" + Uri.EscapeDataString(type) + "/" + page.ToString(CultureInfo.InvariantCulture);
        return await GetStringAsync(url, ct).ConfigureAwait(false);
    }

    private static async Task<string> FetchSearchAsync(string term, int page, CancellationToken ct)
    {
        if (page <= 1)
        {
            using var content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("term", term)
            });
            using var response = await Http.PostAsync(SiteUrl + "/search", content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        var url = SiteUrl + "/search/" + Uri.EscapeDataString(term) + "/" + page.ToString(CultureInfo.InvariantCulture);
        return await GetStringAsync(url, ct).ConfigureAwait(false);
    }

    private static async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private static HttpClient CreateHttp()
    {
        // 单例 HttpClient：目录站支持 HTTP/2，连接复用能让翻页快很多。
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        try
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml");
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8");
        }
        catch
        {
            // 请求头写坏不该让整个目录不可用；默认头缺失时站点仍会返回页面。
        }
        return client;
    }

    // ------------------------------------------------------------- 解析

    private static IReadOnlyList<CatalogServer> Parse(string html)
    {
        var result = new List<CatalogServer>();
        if (string.IsNullOrEmpty(html)) return result;

        var starts = ListingStart.Matches(html);
        if (starts.Count == 0) return result;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var id = start.Groups[1].Value;
            var blockStart = start.Index;
            var blockEnd = i + 1 < starts.Count
                ? starts[i + 1].Index
                : Math.Min(html.Length, blockStart + MaxBlockChars);
            if (blockEnd <= blockStart) continue;
            if (!seen.Add(id)) continue;

            var block = html.Substring(blockStart, blockEnd - blockStart);

            var name = Clean(First(block, NamePattern));
            if (string.IsNullOrWhiteSpace(name)) name = Clean(First(block, NameFallback));
            var address = Clean(First(block, UrlPattern));
            if (string.IsNullOrWhiteSpace(address)) continue;

            var players = 0;
            var maxPlayers = 0;
            var playersMatch = PlayersPattern.Match(block);
            if (playersMatch.Success)
            {
                int.TryParse(playersMatch.Groups["a"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out players);
                int.TryParse(playersMatch.Groups["b"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out maxPlayers);
            }

            var statusMatch = StatusPattern.Match(block);
            var online = statusMatch.Success &&
                         string.Equals(statusMatch.Groups["s"].Value, "online", StringComparison.OrdinalIgnoreCase);

            var banner = First(block, BannerPattern);

            result.Add(new CatalogServer(
                id,
                string.IsNullOrWhiteSpace(name) ? address : name,
                address,
                players,
                maxPlayers,
                online,
                "https://status.minecraftservers.org/icon/" + id + ".png",
                string.IsNullOrWhiteSpace(banner) ? null : SiteUrl + banner));
        }

        return result;
    }

    private static string First(string block, Regex pattern)
    {
        var match = pattern.Match(block);
        return match.Success ? match.Groups["v"].Value : "";
    }

    private static string Clean(string value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = TagPattern.Replace(value, " ");
        text = WebUtility.HtmlDecode(text);
        return SpacePattern.Replace(text, " ").Trim();
    }

    private static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= 64 ? trimmed : trimmed[..64];
    }
}
