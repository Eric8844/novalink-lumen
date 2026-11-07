namespace NovaLink.Lumen.Core.Models;

/// <summary>
/// 用户收藏的一台服务器。发现页「寻找服务器」用它保存 IP、端口和本地招募/备注信息；
/// 数据只写进 lumen.json，不会上传到任何服务端。
/// </summary>
public sealed class ServerBookmark
{
    /// <summary>稳定 id（地址:端口的小写形式），用于去重与删除。</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 25565;
    /// <summary>招募信息 / 备注：玩法、开服时间、交流群等，由用户自己写。</summary>
    public string Recruit { get; set; } = "";
    /// <summary>本地标签：附近发现、推荐、自建……</summary>
    public string Group { get; set; } = "";
    public long AddedAt { get; set; }
}
