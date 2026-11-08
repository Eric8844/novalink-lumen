using System.Text.Json;
using NovaLink.Lumen.Core;

namespace NovaLink.Lumen.Services.Ai;

/// <summary>用户自己添加、保存在本机的模型（名称 / 地址 / 模型名 / Key）。</summary>
public sealed class AiModelProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string ApiKey { get; set; } = "";
}

/// <summary>真正发请求时用的一组参数：内置模型、预设或用户自建模型都可能解析到这里。</summary>
public sealed record AiRequestConfig(
    string ProviderId,
    string DisplayName,
    string BaseUrl,
    string Model,
    string ApiKey,
    bool IsBuiltin,
    bool IsSaved);

/// <summary>
/// AI 错误分析的本地配置，单独存在 &lt;DataRoot&gt;\ai.json：
/// 不写进 lumen.json，避免用户导出/分享配置（或发日志）时把 API Key 一起带出去。
/// 内置模型的 Key 只存在于编译后的程序里，绝不写入这个文件。
/// </summary>
public sealed class AiSettings
{
    /// <summary>总开关；关闭后崩溃弹窗不出现「AI 分析」按钮。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 当前选择：`builtin`（内置 GLM）、预设 id、`saved:&lt;id&gt;`（用户添加的模型）或 `custom`。
    /// 旧版没有该字段，读取时按 BaseUrl 回填。
    /// </summary>
    public string Provider { get; set; } = AiProviders.BuiltinId;

    /// <summary>当前模型自己的 API Key；内置模型不使用、也不会写入这个字段。</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>模型名，默认 GLM-4-Flash；换服务商时由设置页填入对应默认值。</summary>
    public string Model { get; set; } = "glm-4-flash-250414";

    /// <summary>OpenAI 兼容接口地址（一般以 /v1 结尾，也可以直接填 .../chat/completions）。</summary>
    public string BaseUrl { get; set; } = "https://open.bigmodel.cn/api/paas/v4";

    /// <summary>一次分析最多带上多少行日志尾部。</summary>
    public int MaxLogLines { get; set; } = 120;

    /// <summary>用户添加并保存在本机的模型，设置页可以一键切换。</summary>
    public List<AiModelProfile> Profiles { get; set; } = [];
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

    /// <summary>环境变量优先，方便开发/临时换 Key；内置模型仍固定用内置凭据。</summary>
    public string ResolveApiKey()
    {
        var env = Environment.GetEnvironmentVariable("NOVALINK_AI_KEY");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        return (Settings.ApiKey ?? "").Trim();
    }

    /// <summary>把当前选择解析成实际请求参数（内置、预设、自建模型都走这里）。</summary>
    public AiRequestConfig ResolveRequestConfig()
    {
        var providerId = (Settings.Provider ?? "").Trim();
        if (string.Equals(providerId, AiProviders.BuiltinId, StringComparison.OrdinalIgnoreCase))
        {
            var builtin = AiProviders.Builtin;
            return new AiRequestConfig(
                builtin.Id, "NovaLink 内置 GLM", builtin.BaseUrl, builtin.Model,
                BuiltinAiKey.TryResolve() ?? "", true, false);
        }

        if (providerId.StartsWith(AiProviders.SavedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var profile = FindProfile(providerId);
            if (profile is not null)
            {
                return new AiRequestConfig(
                    providerId,
                    string.IsNullOrWhiteSpace(profile.Name) ? "我的模型" : profile.Name.Trim(),
                    (profile.BaseUrl ?? "").Trim(),
                    (profile.Model ?? "").Trim(),
                    (profile.ApiKey ?? "").Trim(),
                    false, true);
            }

            return new AiRequestConfig(providerId, "我的模型（已删除）", "", "", "", false, true);
        }

        var preset = AiProviders.Resolve(providerId);
        var baseUrl = string.IsNullOrWhiteSpace(Settings.BaseUrl) ? preset.BaseUrl : Settings.BaseUrl.Trim();
        var model = string.IsNullOrWhiteSpace(Settings.Model) ? preset.Model : Settings.Model.Trim();
        return new AiRequestConfig(
            preset.Id,
            preset.IsCustom ? "自定义服务" : preset.Name,
            baseUrl.Trim(),
            model.Trim(),
            ResolveApiKey(),
            false, false);
    }

    public bool IsConfigured
    {
        get
        {
            if (!Settings.Enabled) return false;
            var config = ResolveRequestConfig();
            if (config.IsBuiltin) return config.ApiKey.Length > 0;
            if (config.IsSaved) return config.BaseUrl.Length > 0 && config.Model.Length > 0;
            return config.ApiKey.Length > 0;
        }
    }

    public AiModelProfile? FindProfile(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        var id = providerId.Trim();
        if (id.StartsWith(AiProviders.SavedPrefix, StringComparison.OrdinalIgnoreCase))
            id = id[AiProviders.SavedPrefix.Length..];
        return Settings.Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public static string SavedProviderId(string profileId) => AiProviders.SavedPrefix + profileId;

    public void AddProfile(AiModelProfile profile)
    {
        Settings.Profiles.Add(profile);
        Save();
    }

    public void UpdateProfile(AiModelProfile profile)
    {
        var index = Settings.Profiles.FindIndex(p => string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));
        if (index < 0) Settings.Profiles.Add(profile);
        else Settings.Profiles[index] = profile;
        Save();
    }

    public void RemoveProfile(string profileId)
    {
        Settings.Profiles.RemoveAll(p => string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));
        Save();
    }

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

    /// <summary>
    /// 旧版 ai.json 只有 Provider（或连 Provider 都没有）：把「当前选中的服务商」折叠成一条
    /// 自己的模型，列表里就只剩「内置」和「我添加的模型」两种，不再出现下拉框历史包袱。
    /// 全新安装、没配过地址时直接用内置模型。
    /// </summary>
    private static AiSettings Normalize(AiSettings settings)
    {
        settings.Profiles ??= [];
        settings.Profiles.RemoveAll(p => string.IsNullOrWhiteSpace(p.Id));
        foreach (var p in settings.Profiles)
        {
            p.Name = (p.Name ?? "").Trim();
            p.BaseUrl = (p.BaseUrl ?? "").Trim();
            p.Model = (p.Model ?? "").Trim();
            p.ApiKey = (p.ApiKey ?? "").Trim();
        }

        if (string.IsNullOrWhiteSpace(settings.Provider))
            settings.Provider = AiProviders.GuessId(settings.BaseUrl);

        var providerId = (settings.Provider ?? "").Trim();
        if (providerId.StartsWith(AiProviders.SavedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var savedId = providerId[AiProviders.SavedPrefix.Length..];
            var saved = settings.Profiles.FirstOrDefault(p => string.Equals(p.Id, savedId, StringComparison.OrdinalIgnoreCase));
            if (saved is null) settings.Provider = AiProviders.BuiltinId;
            return settings;
        }

        if (string.Equals(providerId, AiProviders.BuiltinId, StringComparison.OrdinalIgnoreCase))
            return settings;

        // 旧版可能选的是预设或 custom：有地址/模型就收进「我的模型」，否则回到内置。
        var preset = AiProviders.Resolve(providerId);
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? preset.BaseUrl : settings.BaseUrl.Trim();
        var model = string.IsNullOrWhiteSpace(settings.Model) ? preset.Model : settings.Model.Trim();
        if (baseUrl.Length == 0 || model.Length == 0)
        {
            settings.Provider = AiProviders.BuiltinId;
            return settings;
        }

        var profile = settings.Profiles.FirstOrDefault(p =>
            string.Equals(p.BaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.Model, model, StringComparison.OrdinalIgnoreCase));
        if (profile is null)
        {
            profile = new AiModelProfile
            {
                Name = preset.IsCustom ? "我的模型" : preset.Name,
                BaseUrl = baseUrl,
                Model = model,
                ApiKey = (settings.ApiKey ?? "").Trim()
            };
            settings.Profiles.Add(profile);
        }
        else
        {
            if (profile.Name.Length == 0) profile.Name = preset.IsCustom ? "我的模型" : preset.Name;
            if (profile.ApiKey.Length == 0) profile.ApiKey = (settings.ApiKey ?? "").Trim();
        }

        settings.Provider = AiProviders.SavedPrefix + profile.Id;
        settings.BaseUrl = profile.BaseUrl;
        settings.Model = profile.Model;
        settings.ApiKey = profile.ApiKey;
        return settings;
    }
}