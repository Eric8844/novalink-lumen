namespace NovaLink.Lumen.Services.Servers;

/// <summary>
/// 内置的推荐服务器清单。地址都是这些服务器对外公开的 Java 版直连地址，没有任何「招募 / 群号」之类的编造内容；
/// 在线人数与延迟一律由 <see cref="ServerBrowserService"/> 在运行时实时查询，查不到就显示离线/超时。
/// 清单放在代码里而不是配置里：它只是发现页的引子，用户真正要玩什么由自己收藏。
/// </summary>
public static class RecommendedServers
{
    /// <summary>推荐列表（顺序即界面顺序：先大服，后小众玩法）。</summary>
    public static IReadOnlyList<RecommendedServer> All { get; } = new List<RecommendedServer>
    {
        new("Hypixel", "mc.hypixel.net", 25565, "全球最大的小游戏服：起床战争、空岛战争、密室杀手等几十种玩法。"),
        new("Wynncraft", "play.wynncraft.com", 25565, "把 Minecraft 做成 MMO：任务线、职业、副本与大地图探索。"),
        new("2b2t", "2b2t.org", 25565, "最老的无政府服务器：没有规则、没有领地保护，历史层层叠叠。"),
        new("ManaCube", "play.manacube.com", 25565, "多模式服务器：空岛、监狱、派系、生存都有独立世界。"),
        new("CubeCraft", "play.cubecraft.net", 25565, "小游戏合集：幸运方块、塔防、竞技场，节奏快、上手简单。"),
        new("Purple Prison", "play.purpleprison.net", 25565, "老牌监狱服：挖矿升级、转生、PVP 与帮派系统。"),
        new("Gamster", "mc.gamster.org", 25565, "德国大服：空岛、生存、创造与小游戏分区，稳定性好。"),
        new("TheArchon", "play.thearchon.net", 25565, "监狱、派系与空岛为主的长期运营服，适合喜欢慢节奏成长的玩家。")
    };
}
