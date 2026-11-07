using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NovaLink.Lumen.Core;
using NovaLink.Lumen.Services.Http;

namespace NovaLink.Lumen.Services.Ai;

/// <summary>一次崩溃/启动失败分析请求（日志已脱敏）。</summary>
public sealed record AiErrorRequest(
    string Instance,
    string LauncherVersion,
    int? ExitCode,
    string? DiagnosisTitle,
    string? DiagnosisDetail,
    string? Suggestion,
    IReadOnlyList<string> LogTail,
    string? Message = null);

/// <summary>分析结果；失败时 Error 是给用户看的中文原因，不包含 API Key。</summary>
public sealed record AiAnalysisResult(bool Ok, string Text, string? Error)
{
    public static AiAnalysisResult Fail(string error) => new(false, "", error);
}

/// <summary>
/// 调用用户配置的 OpenAI 兼容服务（智谱 GLM、OpenAI、DeepSeek、Kimi、通义等）分析启动器/游戏错误。
/// 只发送脱敏后的诊断与日志尾部，不发送账号、令牌、UUID 或完整日志。
/// </summary>
public sealed class ErrorAiService
{
    private const string LogArea = "ai";
    private readonly HttpService _http;
    private readonly AiSettingsStore _settings;

    public ErrorAiService(HttpService http, AiSettingsStore settings)
    {
        _http = http;
        _settings = settings;
    }

    public bool IsConfigured => _settings.IsConfigured;

    public AiSettings Settings => _settings.Settings;

    public async Task<AiAnalysisResult> AnalyzeAsync(AiErrorRequest request, CancellationToken ct = default)
    {
        if (!_settings.Settings.Enabled)
            return AiAnalysisResult.Fail("AI 分析已关闭：设置 → AI 辅助 → 打开「用 AI 分析错误」。");

        var config = _settings.ResolveRequestConfig();
        var key = config.ApiKey;

        if (config.IsBuiltin && key.Length == 0)
            return AiAnalysisResult.Fail("内置 AI 暂时不可用：可以到 设置 → AI 辅助 → 添加我的模型，用自己的服务商 Key。");
        if (!config.IsBuiltin && !config.IsSaved && key.Length == 0)
            return AiAnalysisResult.Fail("当前模型还没有 API Key：设置 → AI 辅助 填入 Key，或直接切换到「NovaLink 内置 GLM」。");
        if (config.BaseUrl.Length == 0)
            return AiAnalysisResult.Fail("接口地址是空的：设置 → AI 辅助 → 填写服务商提供的接口地址。");
        if (config.Model.Length == 0)
            return AiAnalysisResult.Fail("模型名是空的：设置 → AI 辅助 → 填写服务商文档里的模型名。");

        var model = config.Model;
        var endpoint = NormalizeEndpoint(config.BaseUrl);
        if (string.IsNullOrEmpty(endpoint))
            return AiAnalysisResult.Fail("接口地址是空的：设置 → AI 辅助 → 填写服务商提供的接口地址。");

        var lines = AiLogSanitizer.Tail(request.LogTail, _settings.Settings.MaxLogLines);
        var payload = new ChatRequest
        {
            Model = model,
            Temperature = 0.25,
            MaxTokens = 1100,
            Stream = false,
            Messages =
            [
                new ChatMessage { Role = "system", Content = SystemPrompt },
                new ChatMessage { Role = "user", Content = BuildUserPrompt(request, lines) }
            ]
        };

        try
        {
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpoint);
            // 用户自建模型允许留空 Key（本地无鉴权的 OpenAI 兼容端点），这时不带 Authorization 头。
            if (key.Length > 0)
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            httpRequest.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(75));

            using var response = await _http.Client.SendAsync(httpRequest, HttpCompletionOption.ResponseContentRead, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                var friendly = DescribeHttpError((int)response.StatusCode, text, config.IsBuiltin);
                AppLog.Warn(LogArea, "AI 分析失败：" + friendly + "（HTTP " + (int)response.StatusCode + "）");
                return AiAnalysisResult.Fail(friendly);
            }

            var parsed = JsonSerializer.Deserialize<ChatResponse>(text, JsonOptions);
            var content = parsed?.Choices?.FirstOrDefault()?.Message?.Content?.Trim();
            if (string.IsNullOrWhiteSpace(content))
            {
                AppLog.Warn(LogArea, "AI 返回了空内容");
                return AiAnalysisResult.Fail("AI 没有返回分析内容，请稍后重试。");
            }

            AppLog.Info(LogArea, "AI 分析完成：" + config.DisplayName + " · 模型 " + model + "，日志 " + lines.Count + " 行，回答 " + content.Length + " 字");
            return new AiAnalysisResult(true, content, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return AiAnalysisResult.Fail("AI 分析超时（75 秒）。可能是网络太慢或模型排队，稍后再试。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            AppLog.Warn(LogArea, "AI 分析网络错误：" + ex.Message);
            return AiAnalysisResult.Fail("连接不上 AI 服务，请检查网络、代理，或确认接口地址填写正确。");
        }
        catch (Exception ex)
        {
            AppLog.Error(LogArea, "AI 分析异常", ex);
            return AiAnalysisResult.Fail(ErrorTranslator.Describe(ex));
        }
    }

    /// <summary>用户可能只填到 /v1，也可能直接粘完整 /chat/completions；两种都接受。</summary>
    private static string? NormalizeEndpoint(string raw)
    {
        var url = (raw ?? "").Trim().TrimEnd('/');
        if (url.Length == 0) return null;
        if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return url;
        return url + "/chat/completions";
    }

    private static string DescribeHttpError(int status, string body, bool builtin)
    {
        string? code = null;
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error))
            {
                if (error.TryGetProperty("code", out var c)) code = c.ToString();
                if (error.TryGetProperty("message", out var m)) message = m.GetString();
            }
        }
        catch
        {
            // 非 JSON 错误体：按状态码给通用文案。
        }

        if (status == 401 || status == 403 || code is "1000" or "1001" or "1002" or "1003")
        {
            return builtin
                ? "内置 AI 的凭据暂时不可用，请稍后再试，或到 设置 → AI 辅助 → 添加我的模型 使用自己的服务商。"
                : "API Key 无效或没有权限，请在 设置 → AI 辅助 里重新填写。";
        }
        if (code == "1113")
            return "账户余额不足或没有可用额度：请到服务商控制台充值，或换一个有免费额度的模型后再试。";
        if (status == 429 || code == "1305")
            return "请求太频繁或访问量过大（" + (message ?? "请稍后再试") + "），过一会儿再点一次。";
        if (status == 400 || code == "1211")
            return "模型名或请求参数不对：" + (message ?? "请检查「模型」名称是否与服务商文档一致。");
        if (status >= 500)
            return "AI 服务端暂时出错（HTTP " + status + "），稍后再试。";
        return "AI 请求失败（HTTP " + status + "）：" + (message ?? "未知错误");
    }

    private static string BuildUserPrompt(AiErrorRequest request, IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder();
        sb.AppendLine("实例：" + request.Instance);
        sb.AppendLine("启动器版本：" + request.LauncherVersion);
        if (request.ExitCode is { } exit) sb.AppendLine("退出码：" + exit);
        if (!string.IsNullOrWhiteSpace(request.Message)) sb.AppendLine("错误信息：" + request.Message);
        if (!string.IsNullOrWhiteSpace(request.DiagnosisTitle)) sb.AppendLine("启动器诊断：" + request.DiagnosisTitle);
        if (!string.IsNullOrWhiteSpace(request.DiagnosisDetail)) sb.AppendLine("诊断说明：" + request.DiagnosisDetail);
        if (!string.IsNullOrWhiteSpace(request.Suggestion)) sb.AppendLine("启动器给出的建议：" + request.Suggestion);
        sb.AppendLine();
        sb.AppendLine("日志尾部（已隐去令牌/用户名/UUID）：");
        sb.AppendLine(lines.Count == 0 ? "（没有可用日志）" : AiLogSanitizer.Join(lines));
        return sb.ToString();
    }

    private const string SystemPrompt =
        "你是 Minecraft Java 版启动器 NovaLink Lumen 的排障助手。用户刚遇到一次游戏崩溃或启动失败，" +
        "下面会给你启动器诊断和一段已脱敏的日志尾部。\n" +
        "要求：\n" +
        "1. 只根据给出的信息判断，不要编造日志里没有的内容；信息不足时明确说「需要更多信息」并说明要看哪一段。\n" +
        "2. 用简体中文回答，控制在 6-10 行，先给最可能的原因（1-2 条，按可能性排序）。\n" +
        "3. 再给「立刻可以试」的 1-3 个步骤，步骤要具体（例如把 Java 换成 21、把内存降到 8192 MB、删除某个模组/光影）。\n" +
        "4. 如果日志里出现了具体的类名、模组名、文件名、Java 版本，要原样引用，方便用户搜索。\n" +
        "5. 不要输出无关的免责声明，不要推荐下载来源不明的文件。";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed class ChatRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("messages")] public List<ChatMessage> Messages { get; set; } = [];
        [JsonPropertyName("temperature")] public double Temperature { get; set; }
        [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; }
        [JsonPropertyName("stream")] public bool Stream { get; set; }
    }

    private sealed class ChatMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; } = "";
        [JsonPropertyName("content")] public string Content { get; set; } = "";
    }

    private sealed class ChatResponse
    {
        [JsonPropertyName("choices")] public List<Choice>? Choices { get; set; }
    }

    private sealed class Choice
    {
        [JsonPropertyName("message")] public ChatMessage? Message { get; set; }
    }
}
