using System.Globalization;

namespace NovaLink.Lumen.Services.Servers;

/// <summary>
/// 服务器的连接地址：默认端口 25565，支持 <c>host</c>、<c>host:port</c> 与 <c>[IPv6]:port</c> 三种写法。
/// 地址是纯字符串，没有任何外部依赖，方便在页面与收藏里传递。
/// </summary>
public sealed record ServerAddress(string Host, int Port)
{
    /// <summary>Java 版默认端口。</summary>
    public const int DefaultPort = 25565;

    /// <summary>去重与收藏用的稳定键（host:port 的小写形式）。</summary>
    public string Key => Host.ToLowerInvariant() + ":" + Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>展示用地址。</summary>
    public string Display => Host + ":" + Port.ToString(CultureInfo.InvariantCulture);

    public override string ToString() => Display;

    /// <summary>
    /// 解析用户输入：允许带 <c>mc://</c> 之类的协议前缀、结尾斜杠；解析失败时返回 false 而不是抛异常。
    /// </summary>
    public static bool TryParse(string? text, out ServerAddress address)
    {
        address = new ServerAddress("", DefaultPort);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var value = text.Trim();
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) value = value[(scheme + 3)..];
        value = value.Trim().TrimEnd('/');
        if (value.Length == 0) return false;

        var host = value;
        var port = DefaultPort;

        if (value.StartsWith('['))
        {
            // [IPv6]:port
            var close = value.IndexOf(']');
            if (close <= 1) return false;
            host = value[1..close];
            var rest = value[(close + 1)..];
            if (rest.StartsWith(':') && !TryParsePort(rest[1..], out port)) return false;
        }
        else
        {
            // 只有一个冒号才当作 host:port；裸 IPv6（多个冒号）整串当主机名，走默认端口。
            var colon = value.LastIndexOf(':');
            if (colon > 0 && value.IndexOf(':') == colon)
            {
                if (!TryParsePort(value[(colon + 1)..], out port)) return false;
                host = value[..colon];
            }
        }

        host = host.Trim();
        if (host.Length == 0 || host.Length > 253) return false;
        address = new ServerAddress(host, port);
        return true;
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = DefaultPort;
        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out port)
            && port > 0 && port <= 65535;
    }
}

/// <summary>一次状态查询的结果分类。离线/超时是正常现象（服务器维护、网络不通），不是异常。</summary>
public enum ServerPingState
{
    /// <summary>拿到了完整的 status 响应。</summary>
    Online = 0,

    /// <summary>建立连接或读取响应超时。</summary>
    Timeout = 1,

    /// <summary>连接被拒绝 / 域名解析失败 / 对端不是 Minecraft 服务。</summary>
    Offline = 2,

    /// <summary>协议响应能连上但内容无法解析。</summary>
    Error = 3
}

/// <summary>
/// 一次服务器状态查询的结果。<see cref="State"/> 为 <see cref="ServerPingState.Online"/> 时其余字段才有意义；
/// 失败时 <see cref="Error"/> 里是给日志看的原因，界面上只显示「离线 / 超时」。
/// </summary>
public sealed record ServerStatus(
    ServerAddress Address,
    ServerPingState State,
    string Version = "",
    string Motd = "",
    int Online = 0,
    int Max = 0,
    int? LatencyMs = null,
    IReadOnlyList<string>? Players = null,
    string? Error = null)
{
    /// <summary>是否成功拿到状态。</summary>
    public bool IsOnline => State == ServerPingState.Online;

    /// <summary>界面上的中文状态词。</summary>
    public string StateText => State switch
    {
        ServerPingState.Online => "在线",
        ServerPingState.Timeout => "超时",
        ServerPingState.Offline => "离线",
        _ => "无法连接"
    };

    /// <summary>在线人数文本；离线时显示破折号，避免让人误以为 0 人在线。</summary>
    public string PlayersText => IsOnline ? Online + " / " + Max : "—";

    /// <summary>延迟文本。</summary>
    public string LatencyText => LatencyMs is int ms ? ms + " ms" : "—";
}

/// <summary>局域网里发现的一台 Minecraft 世界（来自 UDP 4445 的 [MOTD] 广播）。</summary>
public sealed record LanServer(ServerAddress Address, string Motd, ServerStatus? Status = null);

/// <summary>内置推荐列表里的一台服务器：地址写死在本地，人数与延迟每次现查。</summary>
public sealed record RecommendedServer(string Name, string Host, int Port, string Tagline, string Region = "国际")
{
    public ServerAddress Address => new(Host, Port);
}

/// <summary>服务器查询相关的固定文案，界面与日志共用，避免各处写飞。</summary>
public static class ServerTexts
{
    public const string Offline = "离线";
    public const string Timeout = "超时";
    public const string Unknown = "无法连接";
}
