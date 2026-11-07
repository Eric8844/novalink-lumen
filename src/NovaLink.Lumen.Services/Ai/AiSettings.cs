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

    /// <summary>智谱开放平台的 API Key（Bearer）。也可以用它本地的 NOVALINK_AI_KEY 环境变量覆盖。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>模型名，默认 GLM-4.7-Flash。</summary>
    public string Model { get; set; } = "glm-4-flash-250414";

    /// <summary>OpenAI 兼容的 v4 接口根地址。</summary>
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
            if (!File.Exists(_file)) return new AiSettings();
            var text = File.ReadAllText(_file);
            return JsonSerializer.Deserialize<AiSettings>(text, JsonOptions) ?? new AiSettings();
        }
        catch (Exception ex)
        {
            AppLog.Error("ai", "读取 ai.json 失败，使用默认配置", ex);
            return new AiSettings();
        }
    }
}
