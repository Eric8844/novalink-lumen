using System.Text;
using System.Text.RegularExpressions;

namespace NovaLink.Lumen.Services.Ai;

/// <summary>
/// 把要发给模型的日志先脱敏：令牌、会话、UUID、系统用户名一律替换成占位符。
/// 宁可少给模型一点上下文，也不把账号凭据传到第三方。
/// </summary>
public static partial class AiLogSanitizer
{
    [GeneratedRegex(@"(?i)(--accessToken\s+)(\S+)")]
    private static partial Regex AccessTokenArg();

    [GeneratedRegex(@"(?i)(--clientid\s+|-{1,2}uuid\s+|--xuid\s+)(\S+)")]
    private static partial Regex IdentityArg();

    // 用 \x22 表示引号，避免在 C# 逐字字符串里写转义引号。
    [GeneratedRegex(@"(?i)(\x22?(?:access[ _-]?token|refresh[ _-]?token|session[ _-]?token|client[ _-]?token|id[ _-]?token|authorization|bearer|api[ _-]?key|x-api-key|client[ _-]?secret|session)\x22?\s*[:=]\s*\x22?)([^\s\x22,;]+)")]
    private static partial Regex SecretPair();

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9._\-]{12,}")]
    private static partial Regex BearerToken();

    [GeneratedRegex(@"([A-Za-z]:\\Users\\)([^\\\r\n]+)(\\)")]
    private static partial Regex WindowsUserPath();

    [GeneratedRegex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex Uuid();

    public static string Sanitize(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;

        var value = AccessTokenArg().Replace(line, "$1<已隐藏>");
        value = IdentityArg().Replace(value, "$1<已隐藏>");
        value = BearerToken().Replace(value, "$1<已隐藏>");
        value = SecretPair().Replace(value, "$1<已隐藏>");
        value = WindowsUserPath().Replace(value, "$1<用户>$3");
        // UUID 可能是离线账号的标识，不属于排障必需信息。
        value = Uuid().Replace(value, "<uuid>");
        return value;
    }

    /// <summary>取日志尾部若干行并脱敏，同时限制单行长度与总量，避免把整个日志发出去。</summary>
    public static IReadOnlyList<string> Tail(IReadOnlyList<string> lines, int maxLines, int maxChars = 12000)
    {
        if (lines.Count == 0) return [];

        var take = Math.Clamp(maxLines, 10, 400);
        var start = Math.Max(0, lines.Count - take);
        var result = new List<string>(take);
        var used = 0;
        for (var i = start; i < lines.Count; i++)
        {
            var line = Sanitize(lines[i]);
            if (line.Length > 600) line = line[..600] + "…";
            if (used + line.Length + 2 > maxChars)
            {
                result.Add("…（更早的日志已省略）");
                break;
            }
            result.Add(line);
            used += line.Length + 2;
        }
        return result;
    }

    public static string Join(IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            sb.AppendLine(line);
        }
        return sb.ToString().TrimEnd();
    }
}
