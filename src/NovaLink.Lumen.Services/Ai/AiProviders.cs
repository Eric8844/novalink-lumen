namespace NovaLink.Lumen.Services.Ai;

/// <summary>一个 AI 服务商的接入预设：只是填好地址和模型名的快捷方式，用户仍可改。</summary>
public sealed record AiProvider(string Id, string Name, string BaseUrl, string Model, string Hint)
{
    public bool IsCustom => Id == "custom";
}

/// <summary>
/// 设置页「AI 辅助」可选的 OpenAI 兼容服务商。
/// 新增服务商只需要在这里加一行；自定义项允许用户填任意兼容接口。
/// </summary>
public static class AiProviders
{
    public const string CustomId = "custom";

    public static IReadOnlyList<AiProvider> All { get; } =
    [
        new("zhipu", "智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", "glm-4-flash-250414",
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
            foreach (var p in All)
                if (string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    return p;
        }
        return All[0];
    }

    /// <summary>旧版 ai.json 没有 provider 字段时，按地址猜一个，避免设置页下拉框显示错的服务商。</summary>
    public static string GuessId(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return All[0].Id;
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
