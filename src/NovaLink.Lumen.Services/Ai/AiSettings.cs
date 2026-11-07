using System.Text.Json;
using NovaLink.Lumen.Core;

namespace NovaLink.Lumen.Services.Ai;

/// <summary>
/// AI 错误分析的本地配置，单独存在 &lt;DataRoot&gt;\ai.json：
/// 不写进 lumen.json，避免用户导出/分享配置（或发日志）时把 API Key 一起带出去。
/// </summary>
public sealed class AiSettings
{
    /// <summary>总开关；关闭后崩溃弹窗不出现「AI 分析」按钮。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>当前选择的服务商预设 id（见 AiProviders），只影响设置页回显，实际请求用 BaseUrl/Model。旧版没有该字段，读取时按 BaseUrl 回填。</summary>
    public string Provider { get; set; } = "";

    /// <summary>服务商控制台里的 API Key（Bearer）。也可以用它本地的 NOVALINK_AI_KEY 环境变量覆盖。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>模型名，默认 GLM-4-Flash；换服务商时由设置页填入对应默认值。</summary>
    public string Model { get; set; } = "glm-4-flash-250414";

    /// <summary>OpenAI 兼容接口地址（一般以 /v1 结尾，也可以直接填 .../chat/completions）。</summary>
    public string BaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";

    /// <summary>一次分析最多带上多少行日志尾部。</summary>
    public int MaxLogLines { get; set; } = 120;
}

/// <summary>ai.json 的读写。密钥只落本地文件，绝不写日志。</summary>
public sealed class AiSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _file;
    private readonly object _gate = new();

    public AiSettingsStore(string dataRoot)
    {
        _file = Path.Combine(dataRoot, "ai.json");
        Settings = Load();
    }

    public AiSettings Settings { get; private set; }

    public string FilePath => _file;

    /// <summary>实际使用的 Key：环境变量优先，方便临时换 Key 而不改本地文件。</summary>
    public string ResolveApiKey()
    {
        var env = Environment.GetEnvironmentVariable("NOVALINK_AI_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return (Settings.ApiKey ?? "").Trim();
    }

    public bool IsConfigured => Settings.Enabled && ResolveApiKey().Length > 0;

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                var dir = Path.GetDirectoryName(_file);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, JsonOptions));
                File.Move(tmp, _file, true);
            }
            catch (Exception ex)
            {
                AppLog.Error("ai", "保存 ai.json 失败", ex);
            }
        }
    }

    private AiSettings Load()
    {
        try
        {
            if (!File.Exists(_file)) return Normalize(new AiSettings());
            var text = File.ReadAllText(_file);
            var settings = JsonSerializer.Deserialize<AiSettings>(text, JsonOptions) ?? new AiSettings();
            return Normalize(settings);
        }
        catch (Exception ex)
        {
            AppLog.Error("ai", "读取 ai.json 失败，使用默认配置", ex);
            return Normalize(new AiSettings());
        }
    }

    /// <summary>旧版 ai.json 没有 provider 字段：按地址回填，避免下拉框显示成第一个服务商。</summary>
    private static AiSettings Normalize(AiSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Provider))
            settings.Provider = AiProviders.GuessId(settings.BaseUrl);
        return settings;
    }
}
