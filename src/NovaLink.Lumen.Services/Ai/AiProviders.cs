namespace NovaLink.Lumen.Services.Ai;

/// <summary>一个 AI 服务商的接入预设：只是填好地址和模型名的快捷方式，用户仍可改。</summary>
/// <param name="Builtin">内置模型：Key 由启动器自带，不在界面显示，也不写进 ai.json。</param>
public sealed record AiProvider(string Id, string Name, string BaseUrl, string Model, string Hint, bool Builtin = false)
{
    public bool IsCustom => Id == AiProviders.CustomId;

    public bool IsBuiltin => Builtin;

    /// <summary>是否需要用户自己填 Key。内置模型不需要；用户自建模型允许留空（本地无鉴权端点）。</summary>
    public bool NeedsUserKey => !Builtin;
}

/// <summary>
/// 设置页「AI 辅助」可选的服务商。
/// 第一项是 NovaLink 内置 GLM：开箱即用，Key 不在界面出现、不写进 ai.json；
/// 其余是常见服务的快捷预设；`saved:` 开头的是用户自己添加并保存在本机的模型。
/// </summary>
public static class AiProviders
{
    public const string CustomId = "custom";
    public const string BuiltinId = "builtin";
    public const string SavedPrefix = "saved:";

    public static AiProvider Builtin { get; } = new(
        BuiltinId,
        "NovaLink 内置 GLM（推荐，无需 Key）",
        "https://open.bigmodel.cn/api/paas/v4",
        "glm-4-flash-250414",
        "开箱即用：Key 由 NovaLink 提供，不会显示，也不会写进 ai.json。",
        Builtin: true);

    public static IReadOnlyList<AiProvider> All { get; } =
    [
        Builtin,
        new("zhipu", "智谱 GLM（用自己的 Key）", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash-250414",
            "GLM-4-Flash 目前免费、响应快，适合崩溃排障。"),
        new("openai", "OpenAI", "https://api.openai.com/v1", "gpt-4o-mini",
            "使用 OpenAI 平台的 Key，按量计费。"),
        new("deepseek", "DeepSeek", "https://api.deepseek.com/v1", "deepseek-chat",
            "DeepSeek 开放平台的 Key，按量计费。"),
        new("moonshot", "月之暗面 Kimi", "https://api.moonshot.cn/v1", "moonshot-v1-8k",
            "Moonshot 开放平台的 Key。"),
        new("dashscope", "阿里云百炼（通义）", "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus",
            "百炼的 OpenAI 兼容地址，Key 在阿里云控制台创建。"),
        new("siliconflow", "硅基流动 SiliconFlow", "https://api.siliconflow.cn/v1", "Qwen/Qwen2.5-7B-Instruct",
            "硅基流动的 OpenAI 兼容地址，部分模型有免费额度。"),
        new(CustomId, "自定义 / 其他 OpenAI 兼容服务", "", "",
            "填入服务商文档里的接口地址（通常以 /v1 结尾）与模型名；Key 要与该服务商对应。")
    ];

    public static AiProvider Resolve(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            var value = id.Trim();
            if (value.StartsWith(SavedPrefix, StringComparison.OrdinalIgnoreCase))
                return new AiProvider(value, "我的模型", "", "", "这个模型保存在本机，切换后会带上它的地址、模型与 Key。");
            foreach (var p in All)
                if (string.Equals(p.Id, value, StringComparison.OrdinalIgnoreCase))
                    return p;
        }
        return Builtin;
    }

    /// <summary>旧版 ai.json 没有 Provider 字段时按地址猜；没有地址（全新安装）直接用内置模型。</summary>
    public static string GuessId(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return BuiltinId;
        var url = baseUrl.Trim();
        if (url.Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase)) return "zhipu";
        if (url.Contains("api.openai.com", StringComparison.OrdinalIgnoreCase)) return "openai";
        if (url.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase)) return "deepseek";
        if (url.Contains("moonshot.cn", StringComparison.OrdinalIgnoreCase)) return "moonshot";
        if (url.Contains("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase)) return "dashscope";
        if (url.Contains("siliconflow.cn", StringComparison.OrdinalIgnoreCase)) return "siliconflow";
        return CustomId;
    }
}
